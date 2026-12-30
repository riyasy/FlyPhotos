#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Display.Sources;
using FlyPhotos.Display.State;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using NLog;

namespace FlyPhotos.Display.Controllers;

/// <summary>
/// The viewer's orchestrator: owns the photo list, where the viewer is (<see cref="NavState"/>) and what is on
/// screen, and drives the <see cref="PrefetchCache"/> that loads around it.
/// <para>
/// <b>Flow.</b> A key press moves <c>_nav</c> and shows the best image the photo already has (HQ, else preview, else
/// the placeholder) at once, then re-centres the cache. When the cache stores a better image for the photo on screen
/// (<see cref="PrefetchCache.Loaded"/>), <see cref="SyncDisplayAsync"/> shows it. A key press never waits for a decode:
/// "every key press shows something at once".
/// </para>
/// <para>
/// <b>Threads.</b>
/// <list type="bullet">
///   <item><b>UI thread</b>: every public method runs here, and it alone changes the list, <c>_nav</c> and what is on
///     screen. List changes (delete, rename, source changes) take turns through <c>_listChangeGate</c>.</item>
///   <item><b>Startup thread</b>: lists the folder or Explorer view once (<see cref="DoStartupActivities"/>), then
///     hands the listing to the UI thread.</item>
///   <item><b>Prefetch thread</b>: the cache's own; it loads and unloads images and reports through
///     <see cref="OnLoaded"/>.</item>
/// </list>
/// Neither background thread touches the screen: they post to the UI thread (<see cref="PostToUi"/>). The thumbnail
/// strip and the prefetch cache read the list and <c>_nav</c> lock-free from their own threads; both are immutable
/// snapshots published by reference, so a reader always sees a consistent pair.
/// </para>
/// <para>
/// <b>Leases.</b> Images are leased (<see cref="DisplayItem"/>): the item handed to the canvas carries its own lease,
/// so the cache can unload a photo at any time without freeing what is on screen.
/// </para>
/// <para>Live source updates and sibling switching are in PhotoDisplayController.Source.cs.</para>
/// </summary>
internal partial class PhotoDisplayController
{
    /// <summary>The "left/total &lt; Cache &gt; right/total" status. Fired on the prefetch thread.</summary>
    public event Action<string>? CacheStatusChanged;
    /// <summary>The filename bar's text (position, name, size) changed. UI thread.</summary>
    public event Action<FileDisplayDetails>? FileNameOrDetailsChanged;
    /// <summary>The first photo is on screen and the full listing is published. UI thread.</summary>
    public event Action? FirstPhotoLoaded;
    /// <summary>Another photo is about to go up, however it was reached (a step, a delete, a folder change). UI thread.</summary>
    public event Action? PhotoChanging;
    /// <summary>The photo on screen reached its full-quality image (or the error screen in its place). UI thread.</summary>
    public event Action? HqShown;
    /// <summary>The user moved to another photo: a key, a button, the wheel, a thumbnail, a folder switch. UI thread.</summary>
    public event Action? UserNavigated;

    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    // Cancelled by Dispose: the window is closing. Checked before anything that would touch the canvas, and stops the
    // startup thread's wait for the first photo.
    private readonly CancellationTokenSource _cts = new();
    // Completed once the first photo is on screen (or failed). The startup thread waits for it before building the
    // full listing, so the opened photo gets the whole machine first.
    private readonly TaskCompletionSource<bool> _firstPhotoLoadedTcs = new();

    // UI thread: navigation presses since the last Brake. Above BurstThreshold the user is holding a key down (a
    // burst): HQ loading is held so the cores go to previews, and delete/rename are refused.
    private int _keyPressCounter;
    // Presses allowed before it counts as a burst: 1, so a single press loads HQ and the second press in a row holds it.
    private const int BurstThreshold = 1;

    // The photo collection: Photo objects + the ordered key snapshot (lock-free reads on any thread). Changed only on
    // the UI thread once the listing is published.
    private readonly PhotoList _photoList = new();

    // Owns all background loading (previews, HQ, disk-cache writes) on its own thread. The controller drives it with
    // MoveWindow / HoldHq / Forget and listens to Loaded.
    private readonly PrefetchCache _cache;

    // False while the list holds only the opened photo (the listing is still running): the filename bar shows no
    // position yet, and delete/rename wait. Set once, on the UI thread, by PublishListing.
    private volatile bool _initialFileListingCompleted = false;

    private readonly ICanvasController _canvasController;     // the main canvas: shows one item at a time
    private readonly IThumbnailController _thumbNailController; // the strip: reads the list and _nav itself
    private readonly IPhotoDecoder _decoder;                  // decodes, disk cache, shared indicator items
    private readonly SynchronizationContext _ui;              // the UI thread, for PostToUi
    private readonly IPhotoSource _source;                    // owns initial listing, live changes, ordering, siblings

    // Where the viewer is (key snapshot + position), one reference so the thumbnail strip never sees a position
    // from another list. Written on the UI thread only; read by the strip on its render thread.
    private volatile NavState _nav = NavState.None;

    // UI thread: what the canvas was last asked to show (key, level, and item reference without holding a lease).
    // SyncDisplayAsync compares against this so upgrades never step down and duplicate installs are skipped.
    private readonly record struct DisplayedState(int Key, DisplayLevel Level, DisplayItem? Item);
    private DisplayedState _displayed = new(-1, DisplayLevel.PlaceHolder, null);

    // UI thread: the page the slideshow's last page step started from, so a page that failed to load isn't retried.
    private MultiPagePosition? _pageStepFrom;

    // UI thread: the page on screen, or null while the canvas still shows another photo's.
    private MultiPagePosition? CurrentPage =>
        _canvasController.CurrentPage is { } page && page.PhotoKey == _nav.Key ? page : null;

    /// <summary>Collection-level capabilities of the active photo source.</summary>
    public PhotoSourceCapabilities SourceCapabilities => _source.Capabilities;

    // --- Initialization ---

    /// <summary>
    /// Starts with the opened photo alone in the list and starts the startup thread that lists the rest; the window
    /// then calls <see cref="LoadFirstPhoto"/>.
    /// </summary>
    /// <param name="canvasController">The main canvas.</param>
    /// <param name="thumbNailController">The thumbnail strip.</param>
    /// <param name="decoder">Where images come from (<see cref="PhotoDecoder"/> in the app).</param>
    /// <param name="ui">
    /// The UI thread, which owns navigation and the list. The controller's methods run on it, and work from other
    /// threads is posted to it.
    /// </param>
    /// <param name="firstPhotoPath">The file Fly was opened with.</param>
    /// <param name="source">Supplies the photo list, live updates, rename ordering, and sibling switching.</param>
    /// <param name="prefetch">How the prefetch cache runs; the default runs it on its own thread.</param>
    public PhotoDisplayController(ICanvasController canvasController, IThumbnailController thumbNailController,
        IPhotoDecoder decoder, SynchronizationContext ui, string firstPhotoPath, IPhotoSource source,
        PrefetchOptions? prefetch = null)
    {
        _canvasController = canvasController;
        _thumbNailController = thumbNailController;
        _decoder = decoder;
        _ui = ui;
        _source = source;
        _source.Changed += Source_Changed;

        _cache = new PrefetchCache(_photoList.GetPhoto, decoder, prefetch);
        _cache.Loaded += OnLoaded;
        _cache.CacheStatusChanged += status => CacheStatusChanged?.Invoke(status);

        _thumbNailController.SetPhotoSource(_photoList.GetPhoto, () => _nav);

        // The opened photo alone, until the listing replaces it with the whole folder/Explorer view around it.
        _photoList.Initialize(new[] { firstPhotoPath });
        _nav = new NavState(_photoList.Keys, 0);

        var thread = new Thread(() => DoStartupActivities(firstPhotoPath, _cts.Token)) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); // This is needed for COM interaction.
        thread.Start();
    }

    // Any thread. Runs action on the UI thread, later (never inline, even when called on the UI thread).
    private void PostToUi(Action action) => _ui.Post(static a => ((Action)a!)(), action);

    /// <summary>
    /// UI thread, once. Shows the opened photo (preview, then HQ) before anything else loads; on failure shows the
    /// error screen. Either way the startup thread is then let go to publish the full listing.
    /// </summary>
    public async Task LoadFirstPhoto()
    {
        var firstPhoto = _photoList[_nav.Key];
        try
        {
            await LoadAndShowFirstPhoto(firstPhoto);
        }
        catch (Exception ex)
        {
            // Show the error screen rather than nothing, and let the listing go on so the user can move away.
            Logger.Error(ex, $"Loading the first photo failed: {firstPhoto.FilePath}");
            if (firstPhoto.Slots.Hq == null) firstPhoto.Slots.TryAttachHq(_decoder.HqFailed());
            await SyncDisplayAsync();
        }
        finally
        {
            _firstPhotoLoadedTcs.TrySetResult(true);
        }
    }

    // UI thread. The first photo's own fast path: a cheap preview on screen first (unless the HQ came straight away),
    // then the HQ, which may be a tiled large image. The prefetch cache is not running yet, so the controller loads
    // and stores these itself. Waits for the open-zoom animation so the listing doesn't disturb it.
    private async Task LoadAndShowFirstPhoto(Photo firstPhoto)
    {
        bool continueLoadingHq = await _decoder.LoadFirstPreview(firstPhoto);
        if (_cts.IsCancellationRequested) return; // closed meanwhile

        bool hasFirstImage = firstPhoto.Slots.Preview != null || firstPhoto.Slots.Hq != null;
        // The open-zoom animation begins on the first real image SetSource below. Arm the completion wait
        // right before that SetSource so the W2D subscribe is enqueued (FIFO) ahead of it.
        Task openZoomAnimation = hasFirstImage && AppConfig.Settings.OpenExitZoom
            ? _canvasController.WaitForPanZoomAnimationAsync(Constants.PanZoomAnimationDurationNormal * 2)
            : Task.CompletedTask;

        HqDisplayItem? loadedHq = null;
        if (continueLoadingHq)
        {
            await SyncDisplayAsync();
            if (await _decoder.LoadHq(firstPhoto, allowLarge: true, _cts.Token) is { } hq)
            {
                firstPhoto.Slots.TryAttachHq(hq);
                loadedHq = hq;
            }
        }

        if (!hasFirstImage && AppConfig.Settings.OpenExitZoom)
            openZoomAnimation = _canvasController.WaitForPanZoomAnimationAsync(Constants.PanZoomAnimationDurationNormal * 2);

        await SyncDisplayAsync();

        // Backfill after the HQ is on screen so the strip gets a thumbnail without delaying first paint.
        if (loadedHq is TiledHqDisplayItem && firstPhoto.Slots.IsErrorScreen(DisplayLevel.Preview)
            && await _decoder.CreatePreviewFromHqAsync(loadedHq) is { } backfill)
        {
            firstPhoto.Slots.TryAttachPreview(backfill);
        }

        // Wait for the actual animation to finish rather than a fixed delay; already-complete is a no-op.
        await openZoomAnimation;
    }

    // Startup thread. Warms the disk cache, lists the source on STA, waits for the first photo to be on screen,
    // builds the photos, and hands the listing to the UI thread (PublishListing).
    private void DoStartupActivities(string selectedFilePath, CancellationToken token)
    {
        // Open the disk cache before the (possibly slow) listing, so the first photo's cache lookup doesn't pay
        // the ~50 ms SQLite start-up. Its own try: a failure here mustn't stop the rest of the start-up.
        try { _decoder.WarmUp(); }
        catch (Exception ex) { Logger.Error(ex); }

        // Every way through ends in PublishListing, which starts navigation and loading: a listing that fails
        // leaves the opened photo alone in the list, never a viewer stuck before it.
        SourceListing listing;
        try
        {
            listing = _source.ListInitial(selectedFilePath);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Listing failed; showing the opened photo alone");
            listing = new SourceListing(new[] { selectedFilePath }, 0);
        }

        // The opened photo gets the whole machine until it is on screen.
        try
        {
            _firstPhotoLoadedTcs.Task.Wait(token);
            token.ThrowIfCancellationRequested(); // Wait ignores the token once the photo has loaded
        }
        catch (Exception) { _source.Dispose(); return; } // closing: release the source after ListInitial finishes

        // The opened photo keeps its key (and what it has loaded) at its place in the listing. The photos are
        // made here, off the UI thread; the UI thread publishes them, since it alone moves the viewer.
        IReadOnlyList<int> keys;
        int position;
        string? listedPath;
        try
        {
            position = listing.SelectedPosition;
            // The listing may have matched by name alone, so another file's path must not reach delete or rename.
            listedPath = listing.Files[position];
            if (!StorageOps.IsSameFile(selectedFilePath, listedPath)) listedPath = null;
            keys = _photoList.PrepareListing(listing.Files, position, _nav.Key);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Building the listing failed; showing the opened photo alone");
            keys = _photoList.Keys; // still the startup list: the opened photo alone
            position = 0;
            listedPath = null;
        }
        PostToUi(() => PublishListing(keys, position, listedPath));
    }

    // UI thread. Swaps the startup list for the full listing; navigation, delete and rename start working here, and so
    // does background loading. listedPath is how the listing spells the opened photo's path; null keeps its own.
    private void PublishListing(IReadOnlyList<int> keys, int position, string? listedPath)
    {
        if (_cts.IsCancellationRequested) return;
        // Align the kept photo's path with the listing (e.g. UNC vs. mapped drive, or exact on-disk casing) so
        // watcher renames and deletes match it.
        if (listedPath != null && _photoList.GetPhoto(_nav.Key) is { } kept
            && !string.Equals(kept.FilePath, listedPath, StringComparison.Ordinal))
        {
            var oldPath = kept.FilePath;
            kept.Rename(listedPath);
            _canvasController.OnPhotoRenamed(oldPath, listedPath);
        }
        _photoList.Publish(keys);
        _nav = new NavState(keys, position);
        _initialFileListingCompleted = true;
        _thumbNailController.RequestThumbnailRedraw();
        UpdateFileNameAndDetails();
        FirstPhotoLoaded?.Invoke();

        if (_source.Capabilities.HasFlag(PhotoSourceCapabilities.BackgroundCaching))
            _cache.Start(_nav);
        _listingReady.TrySetResult(); // queued source changes may now apply
    }

    // --- Cache events & display sync ---

    // 1 while a SyncDisplayAsync is queued on the UI thread, so a run of loads queues one check, not one per load.
    // Set on the prefetch thread (OnLoaded), cleared on the UI thread just before syncing.
    private int _syncQueued;

    // Prefetch thread: an image was stored for a key. The strip redraws that slot; whether the screen changes is
    // decided on the UI thread, which alone knows what is on screen. Never compared with the cache's own centre:
    // the cache may not have seen the latest navigation yet.
    private void OnLoaded(int key)
    {
        _thumbNailController.RedrawThumbNailsIfNeeded(key);
        if (Interlocked.Exchange(ref _syncQueued, 1) == 0)
            PostToUi(() =>
            {
                // A full fence: with a plain write, the read after it could still run first and miss an update.
                Interlocked.Exchange(ref _syncQueued, 0);
                _ = SyncDisplayAsync();
            });
    }

    // UI thread. Shows the photo on screen at the best level it has, and re-centres the cache on it — posted first,
    // so prefetching never waits for a slow install (an animation's first frames).
    private Task DisplayCurrent()
    {
        if (_photoList.GetPhoto(_nav.Key) is null) return Task.CompletedTask;
        // Not for the photo already up, e.g. Home on the first one: no HqShown would follow.
        if (_nav.Key != _displayed.Key) PhotoChanging?.Invoke();
        _cache.MoveWindow(_nav);
        return SyncDisplayAsync();
    }

    // UI thread. Shows the best image the current photo has. For the photo already up, only a better or reloaded one;
    // compared after leasing, because the cache may unload an image at any moment.
    private async Task SyncDisplayAsync()
    {
        if (_cts.IsCancellationRequested) return; // shutting down: the canvas may be gone
        int key = _nav.Key;
        if (_photoList.GetPhoto(key) is not { } photo) return;

        var level = DisplayLevel.Hq;
        var item = LeaseAtOrBelow(photo, ref level);
        if (key == _displayed.Key && IsNoUpgrade(level, item))
        {
            item.Release();
            return;
        }

        _displayed = new DisplayedState(key, level, item);
        try
        {
            await _canvasController.SetSource(key, photo, item, level);
        }
        catch (Exception ex) when (level > DisplayLevel.PlaceHolder)
        {
            // Keep _displayed.Item so OnLoaded skips the broken item; navigating back retries.
            Logger.Error(ex, $"Showing {photo.FilePath} at {level} failed");
            await _canvasController.SetSource(key, photo, _decoder.LoadingIndicator, DisplayLevel.PlaceHolder);
        }
        UpdateFileNameAndDetails();
        // Also after a failed install, or a slideshow would wait for nothing; not if the viewer has moved on.
        if (level == DisplayLevel.Hq && key == _nav.Key) HqShown?.Invoke();
    }

    private bool IsNoUpgrade(DisplayLevel level, DisplayItem? item) =>
        level < _displayed.Level || level == DisplayLevel.PlaceHolder
        || (level == _displayed.Level && ReferenceEquals(item, _displayed.Item));

    // UI thread. Leases the photo's item at level, or the highest one below it that is still alive, and lowers level
    // to match. The placeholder needs no lease, so this always returns something to show.
    private DisplayItem LeaseAtOrBelow(Photo photo, ref DisplayLevel level)
    {
        for (; level > DisplayLevel.PlaceHolder; level--)
            if (photo.Slots.Get(level) is { } item && item.TryAcquire())
                return item;
        return _decoder.LoadingIndicator; // shared, never freed: needs no lease
    }

    // --- Navigation ---
    // Positions are read from _nav and applied to _nav's own key list: one snapshot, never a position from one list
    // used on another.

    /// <summary>
    /// One step to the next/previous photo (a key press, or a repeat while held). The second press before a
    /// <see cref="Brake"/> starts a burst, which holds HQ loading. Bounces the strip at either end.
    /// </summary>
    public async Task Fly(NavDirection direction)
    {
        UserNavigated?.Invoke();
        var (keys, currentPosition) = _nav;
        if (keys.Count <= 1) return;
        // A list that can't be navigated must never open a burst: HQ stays held until a Brake().
        if (++_keyPressCounter == BurstThreshold + 1) _cache.HoldHq();
        if (currentPosition < 0) return;
        int newPosition = currentPosition + (direction == NavDirection.Next ? 1 : -1);
        if (newPosition < 0 || newPosition >= keys.Count)
        {
            _thumbNailController.BounceAtEdge(direction);
            return;
        }
        await FlyTo(keys, newPosition);
    }

    /// <summary>Jumps to the first photo (bounces if already there).</summary>
    public async Task FlyToFirst()
    {
        UserNavigated?.Invoke();
        var (keys, currentPosition) = _nav;
        if (keys.Count <= 1) return;
        if (currentPosition == 0) _thumbNailController.BounceAtEdge(NavDirection.Prev);
        await FlyTo(keys, 0);
    }

    /// <summary>Jumps to the last photo (bounces if already there).</summary>
    public async Task FlyToLast()
    {
        UserNavigated?.Invoke();
        var (keys, currentPosition) = _nav;
        if (keys.Count <= 1) return;
        if (currentPosition == keys.Count - 1) _thumbNailController.BounceAtEdge(NavDirection.Next);
        await FlyTo(keys, keys.Count - 1);
    }

    /// <summary>Moves <paramref name="shiftBy"/> photos (negative: back), clamped to the list (a thumbnail click).</summary>
    public async Task FlyBy(int shiftBy)
    {
        UserNavigated?.Invoke();
        var (keys, currentPosition) = _nav;
        if (keys.Count <= 1 || currentPosition < 0) return;
        int newPosition = (int)Math.Clamp((long)currentPosition + shiftBy, 0, keys.Count - 1);
        await FlyTo(keys, newPosition);
    }

    // UI thread. Moves the viewer to toPosition in keys (the snapshot the caller read the position from) and shows it.
    private async Task FlyTo(IReadOnlyList<int> keys, int toPosition)
    {
        if (!_photoList.Contains(keys[toPosition])) return;
        _nav = new NavState(keys, toPosition);
        await DisplayCurrent();
    }

    /// <summary>A page step by hand (keys, buttons, wheel): next or previous page of a multi-page photo.</summary>
    public void ChangePage(NavDirection direction)
    {
        UserNavigated?.Invoke();
        _canvasController.ChangePage(direction);
    }

    // --- Slideshow ---

    /// <summary>
    /// One slideshow step, crossfaded: the next page of a multi-page photo when every page is shown, else the next
    /// photo, back to the first when looping. False when there was nowhere to go.
    /// </summary>
    public async Task<bool> SlideshowNext()
    {
        var (keys, position) = _nav;
        if (keys.Count <= 1 || position < 0) return false;
        if (AppConfig.Settings.SlideshowAllPages && CurrentPage is { } page && page.Index < page.Count - 1
            && page != _pageStepFrom) // still on the page the last step left: it failed to load, move on
        {
            _pageStepFrom = page;
            _canvasController.CrossfadeNext();
            _canvasController.ChangePage(NavDirection.Next);
            return true;
        }
        _pageStepFrom = null;
        int to = position + 1 < keys.Count ? position + 1 : AppConfig.Settings.SlideshowLoop ? 0 : -1;
        if (to < 0) return false;
        _canvasController.CrossfadeNext();
        await FlyTo(keys, to);
        return true;
    }

    /// <summary>
    /// The navigation key was let go (or the window lost focus): ends a burst, so HQ loading resumes, and shows the
    /// HQ at once if the photo on screen already has it.
    /// </summary>
    public Task Brake()
    {
        if (IsBurst()) _cache.ResumeHq();
        _keyPressCounter = 0;
        // Cold start: LoadFirstPhoto owns the initial install and open-zoom timing.
        if (_displayed.Key < 0) return Task.CompletedTask;
        return SyncDisplayAsync();
    }

    // --- File info ---

    /// <summary>
    /// Raises <see cref="FileNameOrDetailsChanged"/> for the photo on screen: "[position/total]" once the listing is
    /// published, the file name, and its pixel size (the page's, for a multi-page photo) when that is shown.
    /// </summary>
    public void UpdateFileNameAndDetails()
    {
        try
        {
            var initialFileListingCompleted = _initialFileListingCompleted;
            var currentKey = _nav.Key;
            var photo = _photoList.GetPhoto(currentKey);

            if (photo == null) return;

            string? positionText = null;
            var fileName = Path.GetFileName(photo.FilePath);
            string? dimensionText = null;

            if (initialFileListingCompleted)
            {
                var currentPosition = _nav.Position;
                if (currentPosition < 0) return;
                var totalFileCount = _photoList.Keys.Count;
                positionText = $"[{currentPosition + 1}/{totalFileCount}]";
            }

            var showDimension = AppConfig.Settings.ShowImageDimensions &&
                                _displayed.Level != DisplayLevel.PlaceHolder &&
                                !photo.IsVector &&
                                !photo.Slots.IsErrorScreen(_displayed.Level);

            if (showDimension)
            {
                // A multi-page photo reports the page on screen, not the whole file - ICO frames each
                // have their own size, so the file's "actual size" would be wrong on every page but the first.
                if (CurrentPage is { } page)
                {
                    dimensionText = $"({page.Width} x {page.Height} - {page.Index + 1}/{page.Count})";
                }
                else
                {
                    var (w, h) = photo.Slots.GetActualSize();
                    dimensionText = $"({w} x {h})";
                }
            }

            FileNameOrDetailsChanged?.Invoke(new FileDisplayDetails(positionText, fileName, dimensionText));
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    // --- RAW decode settings changed ---

    // UI thread, after a RAW or colour setting change: the affected photos' HQs are decoded again with it.
    public void InvalidateHq(Func<Photo, bool> affected) => _cache.InvalidateHq(affected);

    // UI thread: a cache window size changed; the cache re-plans now rather than at the next navigation.
    public void CacheSizeChanged() => _cache.Replan();

    // --- Deletion ---

    /// <summary>
    /// Whether delete may run now: the source allows modification, the listing is published, no burst is on,
    /// and the HQ is on screen. On false the caller tells the user to wait.
    /// </summary>
    public bool CanDeleteCurrentPhoto() => CanModifyCurrentPhoto();

    private bool CanModifyCurrentPhoto() =>
        _source.Capabilities.HasFlag(PhotoSourceCapabilities.AllowModify)
        && _initialFileListingCompleted && !IsBurst() && _displayed.Level == DisplayLevel.Hq;

    /// <summary>
    /// Deletes the photo on screen (if <paramref name="expectedKey"/> still matches) and moves to a neighbour.
    /// <see cref="DeleteResult.IsLastPhoto"/> tells the window to close when it was the only photo.
    /// </summary>
    /// <param name="expectedKey"><see cref="CurrentPhotoKey"/> from when the user asked, before any confirmation.</param>
    public async Task<DeleteResult> DeleteCurrentPhoto(int expectedKey)
    {
        // Serialized with source list changes, which also move the current photo.
        await _listChangeGate.WaitAsync();
        try
        {
            return await DeleteCurrentPhotoCore(expectedKey);
        }
        finally
        {
            _listChangeGate.Release();
        }
    }

    // UI thread, inside _listChangeGate. Deletes the file if it is still the photo on screen, then removes it.
    private async Task<DeleteResult> DeleteCurrentPhotoCore(int expectedKey)
    {
        // Closing, or another change (folder switch, watcher batch, navigation) moved the viewer before delete's turn.
        if (_cts.IsCancellationRequested || _nav.Key != expectedKey)
            return new DeleteResult(false, false, aborted: true);

        // --- Step 1: Guard Clauses and State Capture ---
        var keyToDelete = _nav.Key;
        int currentPosition = _nav.Position;
        // Safety check: the current photo must have a position in the list.
        if (currentPosition < 0)
        {
            Logger.Error($"Inconsistent state: Could not find key {keyToDelete} in the photo list during deletion.");
            return new DeleteResult(false, false, "App - Inconsistent State");
        }

        if (_photoList.GetPhoto(keyToDelete) is not { } photo)
        {
            Logger.Error($"DeleteFileFromDiskAsync failed: Key {keyToDelete} not found in the collection.");
            return new DeleteResult(false, false, "App - Inconsistent State");
        }

        var deletedPath = photo.FilePath;
        var delResult = await DeleteFile(deletedPath);
        if (!delResult.DeleteSuccess) return delResult;
        if (_cts.IsCancellationRequested) return new DeleteResult(true, false); // closed meanwhile

        // The last photo is gone: the window closes the app.
        // TODO - Cleanup properly. If we call dispose now, the zoom out animation during
        // app close will crash as the draw call will try to display disposed canvas bitmaps.
        if (_photoList.Keys.Count <= 1) return new DeleteResult(true, true);

        // Same path as a live source removal: the next photo is shown, else the previous one.
        await ApplyListChangeAsync(ListChangeBatch.Remove(deletedPath), goToFirst: false);
        return new DeleteResult(true, false);
    }

    /// <summary>Deletes a file from disk (to the Recycle Bin). Tests swap it, so they don't fill the Recycle Bin.</summary>
    internal Func<string, Task<DeleteResult>> DeleteFile { get; set; } = StorageOps.DeleteFileFromDisk;

    /// <summary>Renames a file on disk. Tests may swap it to test serialization without touching disk.</summary>
    internal Func<string, string, Task<RenameResult>> RenameFile { get; set; } = StorageOps.RenameFileOnDisk;

    // --- List changes ---

    // Serializes everything that mutates the list on the UI thread: delete, rename, watcher batches, folder switches.
    // They all await (a disk operation, a folder listing), so without it a second change could start inside the first.
    private readonly SemaphoreSlim _listChangeGate = new(1, 1);

    /// <summary>
    /// UI thread, inside <see cref="_listChangeGate"/>. Applies one change to the list (see
    /// <see cref="PhotoList.ApplyChanges"/>) and keeps the viewer on the same file: its position is recomputed, and if
    /// it was removed the nearest surviving neighbour in the old order is shown — the next one, else the previous one.
    /// <paramref name="goToFirst"/> (a folder switch) shows the first photo instead.
    /// </summary>
    private async Task ApplyListChangeAsync(ListChangeBatch batch, bool goToFirst)
    {
        var oldKeys = _photoList.Keys;
        int oldPosition = _nav.Position;
        int currentKey = _nav.Key;
        var currentPath = _photoList.GetPhoto(currentKey)?.FilePath;

        // Renamed photos keep their key; only the canvas's remembered views are kept by path.
        var removed = _photoList.ApplyChanges(batch, currentKey,
            onRenamed: _canvasController.OnPhotoRenamed);
        var keys = _photoList.Keys;
        if (ReferenceEquals(keys, oldKeys))
        {
            // Renamed in place: only the displayed name changed.
            if (_photoList.GetPhoto(currentKey)?.FilePath != currentPath) UpdateFileNameAndDetails();
            return;
        }

        // Detach removed photos from the cache and the dictionary BEFORE navigating: the window move below
        // releases whatever loaded photo falls outside the new window, and removed photos are released by
        // Retire instead (once, not twice).
        _cache.Forget(removed.ConvertAll(r => r.Key));
        _photoList.Forget(removed);
        try
        {
            // Removed photos are already forgotten, so "still in the list" is exactly "survived".
            int newPosition = goToFirst ? 0 : ListChange.PositionAfter(oldKeys, oldPosition, keys, currentKey,
                _photoList.Contains,
                isReplacement: key => currentPath != null &&
                                      string.Equals(_photoList.GetPhoto(key)?.FilePath, currentPath, StringComparison.OrdinalIgnoreCase));
            if (keys[newPosition] == currentKey)
            {
                // Same photo, new position: nothing to re-show, but the cache, the strip and the counter must follow.
                _nav = new NavState(keys, newPosition);
                _cache.MoveWindow(_nav);
                _thumbNailController.RequestThumbnailRedraw();
                UpdateFileNameAndDetails();
            }
            else
            {
                await FlyTo(keys, newPosition);
            }
        }
        finally
        {
            // The canvas holds its own lease on whatever it still draws, and a load still running for a removed photo
            // releases what it brings, so retiring at once is safe. Done whatever happened above: they are gone.
            foreach (var (_, photo) in removed) photo.Slots.Retire();
        }
    }

    // --- Rename ---

    /// <summary>Whether rename may run now; the same rules as <see cref="CanDeleteCurrentPhoto"/>.</summary>
    public bool CanRenameCurrentPhoto() => CanModifyCurrentPhoto();

    /// <summary>
    /// Renames the photo on screen to <paramref name="newFileName"/> in the same folder. The viewer stays on it: in
    /// place in Explorer mode, at its new sorted position in Folder mode.
    /// </summary>
    public async Task<RenameResult> RenameCurrentPhoto(string newFileName)
    {
        // Picked before waiting on the gate so navigation or a folder switch meanwhile cannot rename another photo.
        var currentKey = _nav.Key;
        if (_photoList.GetPhoto(currentKey) is not { } photo)
        {
            Logger.Error($"RenameCurrentPhoto failed: Key {currentKey} not found in the collection.");
            return new RenameResult(false, "App - Inconsistent State");
        }

        await _listChangeGate.WaitAsync();
        try
        {
            if (_cts.IsCancellationRequested) return new RenameResult(false, aborted: true);
            var oldPath = photo.FilePath;
            var newPath = Path.Combine(Path.GetDirectoryName(oldPath) ?? "", newFileName);
            var result = await RenameFile(oldPath, newPath);
            if (result.Success && !_cts.IsCancellationRequested)
                await ApplyListChangeAsync(_source.OnItemRenamed(oldPath, newPath), goToFirst: false);
            return result;
        }
        finally
        {
            _listChangeGate.Release();
        }
    }

    // --- Clipboard ---

    /// <summary>Copies the photo on screen (the file, and the image at the level shown) to the clipboard.</summary>
    public Task CopyFileToClipboardAsync()
    {
        if (_photoList.GetPhoto(_nav.Key) is not { } photo)
            return Task.CompletedTask;
        // The page on screen, if this photo is a multi-page one (a PDF copies that page).
        return PhotoClipboard.CopyToClipboardAsync(photo, _displayed.Level, CurrentPage?.Index ?? 0);
    }

    // --- Queries ---

    // UI thread. A navigation key is being held (more presses than the threshold since the last Brake).
    private bool IsBurst() => _keyPressCounter > BurstThreshold;

    /// <summary>Only one photo in the list (also true until the listing is published).</summary>
    public bool IsSinglePhoto() => _photoList.Count <= 1;

    /// <summary>The photo on screen has its full-quality image: <see cref="HqShown"/> has fired, or is about to.</summary>
    public bool IsHqUp => _displayed.Key == _nav.Key && _displayed.Level == DisplayLevel.Hq;

    /// <summary>The path of the photo on screen.</summary>
    public string GetFullPathCurrentFile() => _photoList[_nav.Key].FilePath;

    /// <summary>Stable key of the photo on screen (never reused; survives renames of the same photo).</summary>
    public int CurrentPhotoKey => _nav.Key;

    /// <summary>Whether the on-screen photo is a RAW file. Lock-free read; safe to call cross-thread.</summary>
    public bool CurrentPhotoIsRaw =>
        _photoList.GetPhoto(_nav.Key) is { IsRaw: true };

    // --- For tests: the state the invariants are checked against (DisplayHarness). UI thread. ---

    /// <summary>The prefetch cache (tests step it by hand).</summary>
    internal PrefetchCache Cache => _cache;
    /// <summary>The photo list.</summary>
    internal PhotoList Photos => _photoList;
    /// <summary>Where the viewer is.</summary>
    internal NavState Nav => _nav;
    /// <summary>The level the canvas was last asked to show.</summary>
    internal DisplayLevel ShownLevel => _displayed.Level;
    /// <summary>Whether the full listing has replaced the startup list.</summary>
    internal bool ListingPublished => _initialFileListingCompleted;

    /// <summary>Applies a list change the way Folder mode and delete do, inside the list-change gate.</summary>
    internal async Task ChangeListAsync(ListChangeBatch batch, bool goToFirst = false)
    {
        await _listChangeGate.WaitAsync();
        try { await ApplyListChangeAsync(batch, goToFirst); }
        finally { _listChangeGate.Release(); }
    }

    // --- Cleanup ---

    /// <summary>
    /// UI thread. Stops loading and releases every image the photos hold; the canvas keeps its own lease on the one
    /// it still draws (the close animation), and decodes still running release theirs when they return.
    /// </summary>
    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        _firstPhotoLoadedTcs.TrySetCanceled();
        _source.Changed -= Source_Changed;
        _source.Dispose();
        _cache.Dispose(); // first: once its thread has stopped, nothing else stores into the slots retired below
        foreach (int key in _photoList.Keys) _photoList.GetPhoto(key)?.Slots.Retire();
        Logger.Info("PhotoDisplayController disposed.");
    }
}
