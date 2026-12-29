#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.State;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using NLog;

namespace FlyPhotos.Display.Sources;

/// <summary>
/// Folder-mode photo source: one folder sorted by Fly (<see cref="FolderSortComparer"/>), kept live by a
/// <see cref="FolderWatcher"/>, and swapped for a sibling folder on request.
/// </summary>
internal sealed class FolderSource : WatchedFolderSource
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private FolderSortComparer _order = new(AppConfig.Settings.FolderSortBy, AppConfig.Settings.FolderSortDescending);

    // Siblings are found from the watched folder.
    public override bool CanSwitchSibling => Watcher != null;

    public override SourceListing ListInitial(string selectedPath)
    {
        // Start watching before listing so files created during enumeration are never missed.
        if (Path.GetDirectoryName(selectedPath) is not { } folder || !Adopt(StartWatcher(folder)))
            return new SourceListing(new[] { selectedPath }, 0);

        long start = Stopwatch.GetTimestamp();
        var listed = FolderListing.ListFolder(folder, CodecDiscovery.SupportedExtensions, _order,
            Path.GetFileName(selectedPath));
        Logger.Trace($"Listed {listed.Length} files from folder in " +
                     $"{Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms");

        var (placed, pos) = FileDiscovery.PlaceSelectedFile(selectedPath, listed);
        return new SourceListing(placed, pos);
    }

    public override async Task<ListChangeBatch?> ResolveChangeAsync(SourceChange change, string? keepName)
    {
        if (change is not WatcherSourceChange f || !IsCurrent(f.Watcher)) return null;

        if (f.Changes.Rescan)
        {
            var fresh = _order.NewEmpty();
            var listed = await Task.Run(() =>
                FolderListing.TryListFolder(f.Watcher.Folder, CodecDiscovery.SupportedExtensions, fresh, keepName));
            if (listed == null || !IsCurrent(f.Watcher)) return null;
            _order = fresh;
            var onDisk = new HashSet<string>(listed, StringComparer.OrdinalIgnoreCase);
            return new ListChangeBatch(path => !onDisk.Contains(path), null, listed, _order);
        }

        var addedPaths = new HashSet<string>(f.Changes.Added.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var a in f.Changes.Added) addedPaths.Add(a.Path);

        var removed = new HashSet<string>(f.Changes.Removed, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? renamed = null;
        // Rename before Record so a backup-rename save (a -> a_backup, then write a) moves a's old sort value
        // to a_backup before recording the new a's sort value.
        foreach (var (oldPath, newPath) in f.Changes.Renamed)
        {
            _order.Rename(oldPath, newPath);
            if (addedPaths.Contains(oldPath))
                removed.Add(oldPath);
            else
                (renamed ??= new(StringComparer.OrdinalIgnoreCase))[oldPath] = newPath;
        }
        // Rename targets are offered as additions too so an unlisted old name (or backup-rename target) appears.
        var added = new string[f.Changes.Added.Count + f.Changes.Renamed.Count];
        for (int i = 0; i < f.Changes.Added.Count; i++)
        {
            _order.Record(f.Changes.Added[i]);
            added[i] = f.Changes.Added[i].Path;
        }
        for (int i = 0; i < f.Changes.Renamed.Count; i++)
            added[f.Changes.Added.Count + i] = f.Changes.Renamed[i].NewPath;
        Array.Sort(added, _order);
        return new ListChangeBatch(removed.Contains, renamed, added, _order);
    }

    public override ListChangeBatch OnItemRenamed(string oldPath, string newPath)
    {
        _order.Rename(oldPath, newPath);
        return ListChangeBatch.Rename(oldPath, newPath, _order);
    }

    public override async Task<SiblingSwitch?> SwitchSiblingAsync(NavDirection direction)
    {
        if (Watcher?.Folder is not { } from) return null;
        var order = _order.NewEmpty();
        var next = await Task.Run(() =>
        {
            for (var folder = from; ;)
            {
                folder = FolderListing.FindSiblingFolder(folder, direction, CodecDiscovery.SupportedExtensions);
                if (folder == null) return default;
                var watcher = StartWatcher(folder);
                var files = FolderListing.ListFolder(folder, CodecDiscovery.SupportedExtensions, order);
                if (files.Length > 0) return (Folder: folder, Watcher: watcher, Files: files);
                watcher?.Dispose();
            }
        });
        if (next.Folder == null || !Adopt(next.Watcher)) return null;

        _order = order;
        return new SiblingSwitch(Path.GetFileName(next.Folder),
            new ListChangeBatch(static _ => true, null, next.Files, order));
    }
}
