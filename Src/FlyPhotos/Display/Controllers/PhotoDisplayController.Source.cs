#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.Sources;

namespace FlyPhotos.Display.Controllers;

/// <summary>
/// Source-driven list updates and sibling collection switching for <see cref="PhotoDisplayController"/>.
/// Live changes arrive on the thread pool, wait for <see cref="_listingReady"/>, and apply on the UI thread
/// inside <c>_listChangeGate</c>.
/// </summary>
internal partial class PhotoDisplayController
{
    // Completed by PublishListing (UI thread). Live source changes and sibling switches wait for it so none
    // applies to the single-photo startup list before the real listing is published.
    private readonly TaskCompletionSource _listingReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // HQ loading waits until sibling switching pauses this long so skipping folders only decodes HQ where the user stops.
    private const int FolderSwitchQuietMs = 500;

    // True while a sibling switch is waiting for the gate or running; extra key repeats are dropped.
    private bool _siblingSwitchPending;

    // Thread-pool thread: waits for initial listing publish, then hands the change to the UI thread.
    private async void Source_Changed(SourceChange change)
    {
        try
        {
            await _listingReady.Task;
            PostToUi(() => _ = ApplySourceChangeAsync(change));
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    // UI thread. Resolves a source change and applies it inside _listChangeGate.
    private async Task ApplySourceChangeAsync(SourceChange change)
    {
        await _listChangeGate.WaitAsync();
        try
        {
            if (_cts.IsCancellationRequested) return;
            var keepName = Path.GetFileName(_photoList.GetPhoto(_nav.Key)?.FilePath);
            if (await _source.ResolveChangeAsync(change, keepName) is { } batch)
                await ApplyListChangeAsync(batch, goToFirst: false);
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
        finally
        {
            _listChangeGate.Release();
        }
    }

    /// <summary>
    /// UI thread. Opens the previous/next sibling collection that has images and shows its first photo.
    /// Returns the opened collection's display name, or null when unsupported, unavailable, at an edge, or busy.
    /// </summary>
    public async Task<string?> TryOpenSiblingFolderAsync(NavDirection direction)
    {
        UserNavigated?.Invoke();
        if (!_source.CanSwitchSibling || !_listingReady.Task.IsCompleted || _siblingSwitchPending)
            return null;
        _siblingSwitchPending = true;
        try
        {
            await _listChangeGate.WaitAsync();
            try
            {
                if (_cts.IsCancellationRequested) return null;
                if (await _source.SwitchSiblingAsync(direction) is not { } switched)
                {
                    if (!_cts.IsCancellationRequested) _thumbNailController.BounceAtEdge(direction);
                    return null;
                }
                _cache.HoldHqFor(FolderSwitchQuietMs);
                await ApplyListChangeAsync(switched.Batch, goToFirst: true);
                return switched.DisplayName;
            }
            finally
            {
                _listChangeGate.Release();
            }
        }
        finally
        {
            _siblingSwitchPending = false;
        }
    }
}
