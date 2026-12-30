using System.Collections.Concurrent;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.Canvas;
using FlyPhotos.Display.Controllers;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Display.State;
using Microsoft.Graphics.Canvas;
using NLog;
using NLog.Config;
using NLog.Targets;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace FlyPhotos.Tests.Display.Harness;

/// <summary>A headless software Win2D device: real bitmaps, no window, no GPU needed.</summary>
internal static class TestGpu
{
    public static readonly CanvasDevice Device = new(forceSoftwareRenderer: true);
    public static CanvasBitmap Bitmap() => CanvasBitmap.CreateFromColors(Device, new Color[4], 2, 2);
    public static CanvasBitmap Bitmap(int width, int height) =>
        CanvasBitmap.CreateFromColors(Device, new Color[width * height], width, height);

    public static Color[] Pixels(ICanvasImage image, int width, int height)
    {
        using var target = new CanvasRenderTarget(Device, width, height, 96);
        using (var ds = target.CreateDrawingSession()) ds.DrawImage(image);
        return target.GetPixelColors(0, 0, width, height);
    }

    /// <summary>An 8x1 image as letters: '.' transparent, 'g' green, 'b' blue, 'D' anything else.</summary>
    public static string Row(ICanvasImage image) => string.Concat(Pixels(image, 8, 1).Select(c =>
        c.A == 0 ? '.' : c.G > c.R && c.G > c.B ? 'g' : c.B > c.R ? 'b' : 'D'));
}

/// <summary>Thrown by a scripted decode, so the log check can tell it from a real bug.</summary>
internal sealed class ScriptedFailure() : Exception("scripted decode failure");

/// <summary>What a decode does when it is asked for.</summary>
internal enum Reply
{
    /// <summary>A fresh image, at once.</summary>
    Item,
    /// <summary>Nothing (light preview: needs the heavy lane; HQ: deferred; first preview: not found).</summary>
    Nothing,
    /// <summary>The decoder throws.</summary>
    Throw,
    /// <summary>The decoder reports the failure itself: the error item.</summary>
    Error,
    /// <summary>Preview: too large to resize, deferred to HQ.</summary>
    Deferred,
    /// <summary>HQ: a tiled large image.</summary>
    Tiled,
    /// <summary>Waits until the test completes it (<see cref="Decode"/>).</summary>
    Pending,
    /// <summary>A fresh image a few milliseconds later, from the thread pool (stress runs).</summary>
    Async,
    /// <summary>Never returns.</summary>
    Hang,
}

internal enum DecodeKind { FirstPreview, PreviewLight, PreviewHeavy, Hq, DiskWrite }

/// <summary>One decode the pipeline asked for. Pending ones are completed by the test.</summary>
internal sealed class Decode(FakeDecoder owner, Photo photo, DecodeKind kind, bool allowLarge, CancellationToken ct)
{
    public Photo Photo { get; } = photo;
    public DecodeKind Kind { get; } = kind;
    public bool AllowLarge { get; } = allowLarge;
    public CancellationToken Ct { get; } = ct;
    public string Path { get; } = photo.FilePath;
    // Continuations run inline on the completing thread: the cache's job posts its result before Complete returns.
    internal readonly TaskCompletionSource<object?> Tcs = new();
    private int _done;
    public bool IsDone => Volatile.Read(ref _done) != 0;

    public void Complete(Reply reply)
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return;
        owner.Finished(this);
        // ConfigureAwait(false) continuations only run inline on a thread without a SynchronizationContext: step out
        // of the hand-pumped UI's, so the cache's job hands its result back before this returns.
        using var _ = OutsideUi();
        try
        {
            switch (reply)
            {
                case Reply.Throw: Tcs.SetException(new ScriptedFailure()); return;
                case Reply.Nothing:
                    Tcs.SetResult(Kind switch
                    {
                        DecodeKind.FirstPreview => false,
                        DecodeKind.PreviewLight or DecodeKind.PreviewHeavy => PreviewOutcome.NeedsHeavy(),
                        _ => null,
                    });
                    return;
                case Reply.Deferred:
                    // First preview: an oversized file with nothing quick goes on to its HQ with no preview.
                    Tcs.SetResult(Kind == DecodeKind.FirstPreview ? true : PreviewOutcome.DeferredToHq(owner.DeferredSize));
                    return;
                case Reply.Error:
                    Tcs.SetResult(Kind switch
                    {
                        DecodeKind.Hq => owner.HqFailed(),
                        DecodeKind.PreviewLight or DecodeKind.PreviewHeavy => PreviewOutcome.Loaded(owner.PreviewFailed()),
                        _ => null,
                    });
                    return;
                default: Tcs.SetResult(owner.MakeResult(this, reply)); return;
            }
        }
        catch (Exception ex) when (ex is not ScriptedFailure)
        {
            Tcs.TrySetException(ex);
        }
    }

    public void Succeed() => Complete(Reply.Item);
    public void Cancelled()
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return;
        owner.Finished(this);
        using var _ = OutsideUi();
        Tcs.SetException(new OperationCanceledException(Ct));
    }

    private static Restore OutsideUi()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        return new Restore(previous);
    }

    private readonly struct Restore(SynchronizationContext? previous) : IDisposable
    {
        public void Dispose() => SynchronizationContext.SetSynchronizationContext(previous);
    }

    public override string ToString() => $"{Kind} {System.IO.Path.GetFileName(Path)}";
}

/// <summary>A photo's size by its metadata, its preview bitmap's size and its HQ bitmap's size.</summary>
internal sealed record ImageSizes(double MetaW, double MetaH, int PrevW, int PrevH, int HqW, int HqH);

/// <summary>
/// A scripted <see cref="IPhotoDecoder"/>. <see cref="Script"/> picks each decode's <see cref="Reply"/>; pending ones
/// wait in <see cref="Pending"/> for the test. Every item it makes is kept in <see cref="Created"/>, so a test can
/// check that each one is either held or freed, and it records how many decodes of each lane ran at once.
/// </summary>
internal sealed class FakeDecoder : IPhotoDecoder
{
    public Func<Decode, Reply> Script { get; set; } = _ => Reply.Item;
    /// <summary>The sizes every preview and HQ is made at; null for 2×2 images with no metadata.</summary>
    public ImageSizes? Sizes { get; set; }
    /// <summary>Where light previews come from; <see cref="Origin.Disk"/> ones are then written to the disk cache.</summary>
    public Origin PreviewOrigin { get; set; } = Origin.Disk;
    /// <summary>Size reported when a preview replies with <see cref="Reply.Deferred"/>.</summary>
    public ImageSize DeferredSize { get; set; } = new(45_000, 30_000);
    /// <summary>GPU bitmap size limit reported by <see cref="IsOversized"/>.</summary>
    public int MaxBitmapSize { get; set; } = 16_384;
    /// <summary>When true, <see cref="CreatePreviewFromHqAsync"/> returns a tracked preview item.</summary>
    public bool EnableHqBackfill { get; set; } = true;
    /// <summary>When true, <see cref="CreatePreviewFromHqAsync"/> holds backfills pending until <see cref="CompleteBackfills"/>.</summary>
    public bool HoldBackfills { get; set; }

    public readonly ConcurrentQueue<DisplayItem> Created = new();
    public readonly ConcurrentQueue<Decode> All = new();
    private readonly List<Decode> _pending = [];
    private readonly List<TaskCompletionSource> _pendingBackfills = [];
    private readonly Lock _lock = new();
    private readonly Random _asyncDelay = new(7);

    private readonly CanvasBitmap _errorBitmap = TestGpu.Bitmap();
    public DisplayItem LoadingIndicator { get; }
    public int WarmUps;
    public readonly ConcurrentQueue<string> DiskWrites = new();

    // In flight now, and the most at once: previews (both lanes), heavy, HQ, disk writes.
    private int _previews, _heavy, _hq, _writes;
    public int MaxPreviews, MaxHeavy, MaxHq, MaxWrites;
    public int InFlight => Volatile.Read(ref _previews) + Volatile.Read(ref _hq) + Volatile.Read(ref _writes);

    public FakeDecoder() => LoadingIndicator = new PreviewDisplayItem(_errorBitmap, Origin.ErrorScreen);

    public HqDisplayItem HqFailed() => new StaticHqDisplayItem(_errorBitmap, Origin.ErrorScreen);
    public PreviewDisplayItem PreviewFailed() => new(_errorBitmap, Origin.ErrorScreen);
    /// <summary>Opening the disk cache throws (set before the controller is made: the startup thread calls it).</summary>
    public bool WarmUpFails;

    public void WarmUp()
    {
        Interlocked.Increment(ref WarmUps);
        if (WarmUpFails) throw new ScriptedFailure();
    }

    public IReadOnlyList<Decode> Pending { get { lock (_lock) return [.. _pending]; } }
    public IReadOnlyList<Decode> PendingOf(DecodeKind kind) => [.. Pending.Where(d => d.Kind == kind)];
    public int PendingBackfills { get { lock (_lock) return _pendingBackfills.Count; } }

    /// <summary>Completes every held backfill task.</summary>
    public void CompleteBackfills()
    {
        List<TaskCompletionSource> batch;
        lock (_lock) { batch = [.. _pendingBackfills]; _pendingBackfills.Clear(); }
        foreach (var tcs in batch) tcs.TrySetResult();
    }

    /// <summary>Completes every pending decode with <paramref name="reply"/>.</summary>
    public void CompleteAll(Reply reply = Reply.Item)
    {
        foreach (var d in Pending) d.Complete(reply);
        CompleteBackfills();
    }

    public async Task<bool> LoadFirstPreview(Photo photo)
    {
        var result = await Begin(photo, DecodeKind.FirstPreview, false, default).ConfigureAwait(false);
        return result is true;
    }

    public async Task<HqDisplayItem?> LoadHq(Photo photo, bool allowLarge, CancellationToken ct) =>
        (HqDisplayItem?)await Begin(photo, DecodeKind.Hq, allowLarge, ct).ConfigureAwait(false);

    public async Task<PreviewOutcome> LoadPreview(Photo photo, PreviewCost maxCost,
        PreviewHint hint, CancellationToken ct)
    {
        var kind = maxCost == PreviewCost.Heavy ? DecodeKind.PreviewHeavy : DecodeKind.PreviewLight;
        var result = await Begin(photo, kind, false, ct).ConfigureAwait(false);
        return result switch
        {
            PreviewOutcome outcome => outcome,
            PreviewDisplayItem item => PreviewOutcome.Loaded(item),
            _ => PreviewOutcome.NeedsHeavy()
        };
    }

    public bool IsOversized(ImageSize size) => size.IsOversized(MaxBitmapSize);

    public async Task<PreviewDisplayItem?> CreatePreviewFromHqAsync(HqDisplayItem hq)
    {
        if (!EnableHqBackfill || hq.IsErrorOrUndefined() || !hq.TryAcquire()) return null;
        try
        {
            if (HoldBackfills)
            {
                var tcs = new TaskCompletionSource();
                lock (_lock) _pendingBackfills.Add(tcs);
                await tcs.Task.ConfigureAwait(false);
            }
            var meta = hq is TiledHqDisplayItem tiled
                ? new ImageMetadata(tiled.Pyramid.FullWidth, tiled.Pyramid.FullHeight)
                : new ImageMetadata(DeferredSize.Width, DeferredSize.Height);
            var item = new PreviewDisplayItem(TestGpu.Bitmap(), Origin.Disk, meta);
            Created.Enqueue(item);
            return item;
        }
        finally
        {
            hq.Release();
        }
    }

    public async Task PutPreviewInDiskCache(string path, PreviewDisplayItem preview, double width, double height)
    {
        // The real one writes under its own lease.
        if (!preview.TryAcquire()) return;
        try
        {
            await Begin(path, DecodeKind.DiskWrite).ConfigureAwait(false);
            DiskWrites.Enqueue(path);
        }
        finally { preview.Release(); }
    }

    private Task<object?> Begin(string path, DecodeKind kind) => Begin(new Photo(path), kind, false, default);

    private Task<object?> Begin(Photo photo, DecodeKind kind, bool allowLarge, CancellationToken ct)
    {
        var d = new Decode(this, photo, kind, allowLarge, ct);
        All.Enqueue(d);
        Started(d);
        var reply = Script(d);
        switch (reply)
        {
            case Reply.Pending:
                lock (_lock) _pending.Add(d);
                // Like the real large-image decode: cancelling it ends it with OperationCanceledException.
                if (kind == DecodeKind.Hq && allowLarge && ct.CanBeCanceled) ct.Register(d.Cancelled);
                break;
            case Reply.Hang:
                break;
            case Reply.Async:
                int delay;
                lock (_asyncDelay) delay = _asyncDelay.Next(0, 4);
                _ = Task.Run(async () => { await Task.Delay(delay); d.Succeed(); });
                break;
            default:
                d.Complete(reply);
                break;
        }
        return d.Tcs.Task;
    }

    internal object? MakeResult(Decode d, Reply reply)
    {
        switch (d.Kind)
        {
            case DecodeKind.FirstPreview:
                var first = Track(Preview(PreviewOrigin), d);
                d.Photo.Slots.TryAttachPreview(first);
                return true;
            case DecodeKind.PreviewLight or DecodeKind.PreviewHeavy:
                var origin = d.Kind == DecodeKind.PreviewHeavy ? Origin.Disk : PreviewOrigin;
                return Track(Preview(origin), d);
            case DecodeKind.Hq when reply == Reply.Tiled:
                var pyramid = TilePyramid.Build(new TileLevel(4, 4), DirectXPixelFormat.B8G8R8A8UIntNormalized);
                return Track(new TiledHqDisplayItem(TestGpu.Bitmap(), Origin.Disk, pyramid), d);
            case DecodeKind.Hq:
                var hq = Sizes is { } s ? TestGpu.Bitmap(s.HqW, s.HqH) : TestGpu.Bitmap();
                return Track(new StaticHqDisplayItem(hq, Origin.Disk), d);
            default:
                return null;
        }
    }

    private PreviewDisplayItem Preview(Origin origin) => Sizes is { } s
        ? new PreviewDisplayItem(TestGpu.Bitmap(s.PrevW, s.PrevH), origin, new ImageMetadata(s.MetaW, s.MetaH))
        : new PreviewDisplayItem(TestGpu.Bitmap(), origin);

    private T Track<T>(T item, Decode d) where T : DisplayItem
    {
        Created.Enqueue(item);
        MadeBy[item] = d;
        return item;
    }

    /// <summary>Which decode made each item, for failure messages.</summary>
    public readonly ConcurrentDictionary<DisplayItem, Decode> MadeBy = new(ReferenceEqualityComparer.Instance);

    public string Describe(DisplayItem item) =>
        $"{item.GetType().Name} from {(MadeBy.TryGetValue(item, out var d) ? d.ToString() : "?")}";

    private void Started(Decode d)
    {
        switch (d.Kind)
        {
            case DecodeKind.PreviewLight: Max(ref MaxPreviews, Interlocked.Increment(ref _previews)); break;
            case DecodeKind.PreviewHeavy:
                Max(ref MaxPreviews, Interlocked.Increment(ref _previews));
                Max(ref MaxHeavy, Interlocked.Increment(ref _heavy));
                break;
            case DecodeKind.Hq: Max(ref MaxHq, Interlocked.Increment(ref _hq)); break;
            case DecodeKind.DiskWrite: Max(ref MaxWrites, Interlocked.Increment(ref _writes)); break;
        }
    }

    internal void Finished(Decode d)
    {
        lock (_lock) _pending.Remove(d);
        switch (d.Kind)
        {
            case DecodeKind.PreviewLight: Interlocked.Decrement(ref _previews); break;
            case DecodeKind.PreviewHeavy: Interlocked.Decrement(ref _previews); Interlocked.Decrement(ref _heavy); break;
            case DecodeKind.Hq: Interlocked.Decrement(ref _hq); break;
            case DecodeKind.DiskWrite: Interlocked.Decrement(ref _writes); break;
        }
    }

    private static void Max(ref int max, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref max)) && Interlocked.CompareExchange(ref max, value, seen) != seen) { }
    }
}

/// <summary>
/// The canvas, as the controller sees it: takes over the lease of each item it is given and releases the one it
/// replaces, like the real canvas. Records every install, and flags a freed or missing item.
/// </summary>
internal sealed class FakeCanvas : ICanvasController
{
    public sealed record Install(int PhotoKey, Photo Photo, DisplayItem Item, DisplayLevel Level);

    public readonly List<Install> History = [];
    public readonly List<string> Violations = [];
    public DisplayItem? Held { get; private set; }
    public int HeldKey { get; private set; } = -1;
    public Photo? HeldPhoto { get; private set; }
    public DisplayLevel HeldLevel { get; private set; }
    /// <summary>Installs that throw (the canvas could not draw the item); it releases the lease first.</summary>
    public Func<DisplayItem, bool>? Fails { get; set; }
    public int Failures;
    public readonly List<(string Old, string New)> Renames = [];

    /// <summary>The steps and installs, in order: "fade", "page Next", or the installed file's name.</summary>
    public readonly List<string> Steps = [];
    public void CrossfadeNext() => Steps.Add("fade");
    public void ChangePage(NavDirection direction) => Steps.Add($"page {direction}");

    public Task SetSource(int photoKey, Photo photo, DisplayItem? item, DisplayLevel level)
    {
        Steps.Add(Path.GetFileName(photo.FilePath));
        if (item == null)
        {
            Violations.Add($"no item for {photo.FilePath} at {level}");
            return Task.CompletedTask;
        }
        if (item.IsFreed) Violations.Add($"freed item handed over for {photo.FilePath} at {level}");
        _ = photo.Slots.GetActualSize(); // the real canvas lays the photo out from it
        if (Fails?.Invoke(item) == true)
        {
            Failures++;
            item.Release();
            throw new InvalidOperationException("scripted canvas failure");
        }
        var old = Held;
        (Held, HeldKey, HeldPhoto, HeldLevel) = (item, photoKey, photo, level);
        History.Add(new Install(photoKey, photo, item, level));
        if (View != null) ShowInView(photoKey, photo, item, level);
        old?.Release();
        return Installing;
    }

    /// <summary>What an install returns: done at once by default, or still running (an animation's first frames).</summary>
    public Task Installing { get; set; } = Task.CompletedTask;

    /// <summary>
    /// When set, every install also reaches this view as the canvas engine hands it over, and a better image of the
    /// photo on screen that changes its size on screen is a violation.
    /// </summary>
    public ViewController? View { get; set; }
    private (int Key, DisplayLevel Level) _inView = (-1, DisplayLevel.PlaceHolder);

    private void ShowInView(int photoKey, Photo photo, DisplayItem item, DisplayLevel level)
    {
        var before = OnScreen(View!);
        var upgrade = photoKey == _inView.Key && level > _inView.Level
            && _inView.Level > DisplayLevel.PlaceHolder && !View!.IsAnimating;
        View!.Install(photoKey, photo, photo.FilePath, ViewRules.LayoutSize(photo, item), item.Rotation, level,
            ViewRules.OpensAtFit(photo, item));
        var after = OnScreen(View);
        if (upgrade && Math.Abs(after / before - 1) > 2e-3)
            Violations.Add($"{photo.FilePath} jumped from {before:F1} to {after:F1} px on screen at its {level}");
        _inView = (photoKey, level);
    }

    /// <summary>The larger side of the image on screen, in screen pixels.</summary>
    public static double OnScreen(ViewController view)
    {
        var (w, h) = ViewRules.OnScreenSize(view.View.ImageSize, view.View.Rotation);
        return Math.Max(w, h) * view.View.Scale;
    }

    /// <summary>The pan/zoom animation a wait returns for (the open zoom); done at once by default.</summary>
    public Task Animation { get; set; } = Task.CompletedTask;
    public Task WaitForPanZoomAnimationAsync(int timeoutMs) => Animation;
    /// <summary>The page on screen of a multi-page photo; null for any other.</summary>
    public MultiPagePosition? CurrentPage { get; set; }
    public void OnPhotoRenamed(string oldPath, string newPath)
    {
        Renames.Add((oldPath, newPath));
        View?.Rename(oldPath, newPath);
    }

    public void Dispose()
    {
        Held?.Release();
        Held = null;
    }
}

/// <summary>The thumbnail strip: records what the controller asks of it, and reads the list as the strip does.</summary>
internal sealed class FakeStrip : IThumbnailController
{
    public Func<int, Photo?>? GetPhoto;
    public Func<NavState>? GetNav;
    public readonly List<NavDirection> Bounces = [];
    public int RedrawRequests;
    public int SlotRedraws;

    public void RequestThumbnailRedraw() => RedrawRequests++;
    public void RedrawThumbNailsIfNeeded(int key) => Interlocked.Increment(ref SlotRedraws);
    public void SetPhotoSource(Func<int, Photo?> getPhoto, Func<NavState> getNav) => (GetPhoto, GetNav) = (getPhoto, getNav);
    public void BounceAtEdge(NavDirection direction) => Bounces.Add(direction);
    public void Dispose() { }
}

/// <summary>
/// The UI thread, pumped by hand on the test's own thread: posted work runs only in <see cref="RunPending"/>, so a
/// test decides exactly when the controller's queued work (listing publish, upgrades, await continuations) happens.
/// </summary>
internal sealed class ManualUi : SynchronizationContext, IDisposable
{
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly SynchronizationContext? _previous = Current;

    public ManualUi() => SetSynchronizationContext(this);

    public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));
    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();
    public override SynchronizationContext CreateCopy() => this;

    /// <summary>How much posted work waits to run.</summary>
    public int Queued => _queue.Count;

    /// <summary>Runs everything queued, including what that queues. Returns how much ran.</summary>
    public int RunPending()
    {
        int ran = 0;
        while (_queue.TryDequeue(out var work))
        {
            work.Callback(work.State);
            ran++;
        }
        return ran;
    }

    public void Dispose() => SetSynchronizationContext(_previous);
}

/// <summary>A clock (and its one-shot timers) that moves only when told.</summary>
internal sealed class ManualClock : TimeProvider
{
    private long _ticks = TimeSpan.TicksPerHour;
    private readonly List<Timer> _timers = [];
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan by)
    {
        var now = Interlocked.Add(ref _ticks, by.Ticks);
        Timer[] due;
        lock (_timers) due = [.. _timers.Where(t => t.Due <= now)];
        foreach (var t in due) t.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state, GetTimestamp() + dueTime.Ticks);
        lock (_timers) _timers.Add(timer);
        return timer;
    }

    private sealed class Timer(ManualClock clock, TimerCallback callback, object? state, long due) : ITimer
    {
        public long Due { get; } = due;
        public void Fire()
        {
            Dispose(); // one-shot
            callback(state);
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() { lock (clock._timers) clock._timers.Remove(this); }
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Captures the app's NLog errors while alive, so a test can fail on any it did not script.</summary>
internal sealed class LogCapture : IDisposable
{
    public readonly ConcurrentQueue<(string Message, Exception? Exception)> Errors = new();
    private readonly LoggingConfiguration? _previous = LogManager.Configuration;

    public LogCapture()
    {
        var config = new LoggingConfiguration();
        var target = new MethodCallTarget("capture", (e, _) => Errors.Enqueue((e.FormattedMessage, e.Exception)));
        config.AddRule(LogLevel.Error, LogLevel.Fatal, target);
        LogManager.Configuration = config;
    }

    /// <summary>Errors not caused by a scripted decode failure.</summary>
    public IReadOnlyList<string> Unexpected => [.. Errors
        .Where(e => e.Exception is not (ScriptedFailure or OperationCanceledException))
        .Where(e => !(e.Exception is InvalidOperationException { Message: "scripted canvas failure" }))
        .Select(e => $"{e.Message} {e.Exception}")];

    public void Dispose() => LogManager.Configuration = _previous;
}
