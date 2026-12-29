#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using FlyPhotos.Display.State;
using FlyPhotos.Services;

namespace FlyPhotos.Display.Sources;

/// <summary>
/// Explorer-view photo source: discovers files from the launching Explorer tab (falling back to natural directory
/// order) and follows renames and deletes in the opened photo's listed directory without adding new files.
/// </summary>
internal sealed class ExplorerSource(bool launchedExternally) : WatchedFolderSource
{
    public override SourceListing ListInitial(string selectedPath)
    {
        var files = FileDiscovery.DiscoverFiles(selectedPath, launchedExternally);
        var (placed, pos) = FileDiscovery.PlaceSelectedFile(selectedPath, files);

        // Watch the listed entry's directory so the prefix matches PhotoList (even across mapped drive vs. UNC).
        if (Path.GetDirectoryName(placed[pos]) is { } folder) Adopt(StartWatcher(folder, probeAdditions: false));

        return new SourceListing(placed, pos);
    }

    public override async Task<ListChangeBatch?> ResolveChangeAsync(SourceChange change, string? keepName)
    {
        if (change is not WatcherSourceChange e || !IsCurrent(e.Watcher)) return null;

        if (e.Changes.Rescan)
        {
            var folder = e.Watcher.Folder;
            var onDisk = await Task.Run(() => TryEnumerateFolder(folder));
            if (onDisk == null || !IsCurrent(e.Watcher)) return null;
            return new ListChangeBatch(path => IsDirectlyInFolder(path, folder) && !onDisk.Contains(path),
                Renamed: null, Added: [], Order: null);
        }

        // A path that is also added or renamed onto was saved by replace (delete + write, or backup-rename + write):
        // keep the original path listed and ignore any backup it was moved aside to.
        var added = new HashSet<string>(e.Changes.Added.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var a in e.Changes.Added) added.Add(a.Path);
        var removed = new HashSet<string>(e.Changes.Removed, StringComparer.OrdinalIgnoreCase);
        removed.ExceptWith(added);
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (oldPath, newPath) in e.Changes.Renamed)
        {
            removed.Remove(newPath);
            if (added.Contains(oldPath)) continue;
            renamed[oldPath] = newPath;
        }
        if (removed.Count == 0 && renamed.Count == 0) return null;
        return new ListChangeBatch(removed.Contains, renamed, Added: [], Order: null);
    }

    public override ListChangeBatch OnItemRenamed(string oldPath, string newPath) =>
        ListChangeBatch.Rename(oldPath, newPath);

    // Null when the folder is missing or unreadable (dropped share, access denied), so the list stays intact.
    // Not FolderListing.FileOptions: with it a denied folder looks empty instead of throwing.
    private static HashSet<string>? TryEnumerateFolder(string folder)
    {
        try { return new HashSet<string>(Directory.EnumerateFiles(folder), StringComparer.OrdinalIgnoreCase); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // On spans: a rescan asks this for every listed path, on the UI thread.
    private static bool IsDirectlyInFolder(string path, string folder) =>
        Path.GetDirectoryName(path.AsSpan()).Equals(folder, StringComparison.OrdinalIgnoreCase);
}
