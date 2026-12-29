#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.State;
using FlyPhotos.Services;
using NLog;

namespace FlyPhotos.Display.Sources;

/// <summary>Watcher batch raised by a <see cref="WatchedFolderSource"/>.</summary>
internal sealed record WatcherSourceChange(FolderWatcher Watcher, FolderChanges Changes) : SourceChange;

/// <summary>
/// A source kept live by a <see cref="FolderWatcher"/> on one folder at a time: owns the watcher from start to
/// <see cref="Dispose"/>, which may run on the UI thread while the startup thread is still listing.
/// </summary>
internal abstract class WatchedFolderSource : IPhotoSource
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private volatile FolderWatcher? _watcher;
    private volatile bool _disposed;

    public PhotoSourceCapabilities Capabilities =>
        PhotoSourceCapabilities.MultiItem | PhotoSourceCapabilities.BackgroundCaching | PhotoSourceCapabilities.AllowModify;

    public virtual bool CanSwitchSibling => false;

    public event Action<SourceChange>? Changed;

    /// <summary>The adopted watcher; null when the folder can't be watched, or after <see cref="Dispose"/>.</summary>
    protected internal FolderWatcher? Watcher => _watcher;

    public abstract SourceListing ListInitial(string selectedPath);

    public abstract Task<ListChangeBatch?> ResolveChangeAsync(SourceChange change, string? keepName);

    public abstract ListChangeBatch OnItemRenamed(string oldPath, string newPath);

    public virtual Task<SiblingSwitch?> SwitchSiblingAsync(NavDirection direction) =>
        Task.FromResult<SiblingSwitch?>(null);

    /// <summary>Whether a batch from <paramref name="watcher"/> is for the folder shown now, not one since left.</summary>
    protected bool IsCurrent(FolderWatcher watcher) => ReferenceEquals(watcher, _watcher);

    /// <summary>Starts watching <paramref name="folder"/>; null (logged) when the location can't be watched.</summary>
    protected FolderWatcher? StartWatcher(string folder, bool probeAdditions = true)
    {
        try
        {
            var watcher = new FolderWatcher(folder, FileDiscovery.IsSupported, probeAdditions: probeAdditions);
            watcher.Changed += (sender, changes) => Changed?.Invoke(new WatcherSourceChange((FolderWatcher)sender!, changes));
            return watcher;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, $"Cannot watch folder {folder}");
            return null;
        }
    }

    /// <summary>
    /// Makes <paramref name="watcher"/> the current one and stops the one before it. False, with
    /// <paramref name="watcher"/> stopped too, when the source was disposed meanwhile.
    /// </summary>
    protected bool Adopt(FolderWatcher? watcher)
    {
        Interlocked.Exchange(ref _watcher, watcher)?.Dispose();
        if (!_disposed) return true;
        Interlocked.Exchange(ref _watcher, null)?.Dispose();
        return false;
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Exchange(ref _watcher, null)?.Dispose();
    }
}
