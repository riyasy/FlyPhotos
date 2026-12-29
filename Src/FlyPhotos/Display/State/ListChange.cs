#nullable enable
using System;
using System.Collections.Generic;
using FlyPhotos.Services;

namespace FlyPhotos.Display.State;

/// <summary>
/// One list change for <see cref="PhotoList.ApplyChanges"/>: removals, renames (old -&gt; new), and additions.
/// <paramref name="Order"/> may be null only when <paramref name="Added"/> is empty (removals and in-place renames).
/// </summary>
internal sealed record ListChangeBatch(Predicate<string> IsRemoved, IReadOnlyDictionary<string, string>? Renamed,
    IReadOnlyList<string> Added, IComparer<string>? Order)
{
    /// <summary>The file at <paramref name="path"/> is gone (deleted in Fly).</summary>
    public static ListChangeBatch Remove(string path) =>
        new(p => p.Equals(path, StringComparison.OrdinalIgnoreCase), null, Array.Empty<string>(), null);

    /// <summary>Updates one item's path (in place when <paramref name="order"/> is null, else sorted).</summary>
    public static ListChangeBatch Rename(string oldPath, string newPath, IComparer<string>? order = null) =>
        new(static _ => false,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [oldPath] = newPath },
            Array.Empty<string>(),
            order);
}

/// <summary>
/// The rules for changing the photo list while it is open (a <b>list change</b>): which items survive, which
/// are renamed in place, which paths are genuinely new, and where the viewer lands afterwards. Pure — no
/// photos, bitmaps or threads — so every edge case is unit tested; <see cref="PhotoList"/> supplies the
/// item-specific parts as delegates.
/// </summary>
internal static class ListChange
{
    /// <summary>The outcome of <see cref="Apply{T}"/>: the new order, the removed items, and whether list membership or order changed (false for in-place renames).</summary>
    public readonly record struct Result<T>(List<T> Items, List<T> Removed, bool Changed);

    /// <summary>
    /// Applies removals, renames (in place when <paramref name="order"/> is null, else re-sorted), and sorted
    /// additions to <paramref name="current"/>. Paths compare case-insensitively; if nothing would remain, the
    /// <paramref name="isKeep"/> item is retained.
    /// </summary>
    public static Result<T> Apply<T>(IReadOnlyList<T> current, Func<T, string> pathOf,
        Predicate<string> isRemoved, IReadOnlyDictionary<string, string>? renamed, IReadOnlyList<string> addedSorted,
        IComparer<string>? order, Func<string, T> create, Action<T, string> rename, Predicate<T> isKeep)
    {
        var removed = new List<T>();
        var survivors = new List<T>(current.Count);
        var moved = new List<T>();
        // When renaming in place (order == null), drop any listed item overwritten by another listed item's rename
        // so the list never ends up with duplicate paths.
        HashSet<string>? overwritten = null;
        if (order == null && renamed is { Count: > 0 })
            foreach (var item in current)
                if (renamed.TryGetValue(pathOf(item), out var target))
                    (overwritten ??= new(StringComparer.OrdinalIgnoreCase)).Add(target);

        // Sized by the additions, not the list: a path still listed is crossed off, the rest are new.
        var newPaths = new HashSet<string>(addedSorted, StringComparer.OrdinalIgnoreCase);
        foreach (var item in current)
        {
            var path = pathOf(item);
            if (isRemoved(path))
            {
                removed.Add(item);
                continue;
            }
            if (renamed != null && renamed.TryGetValue(path, out var newPath))
            {
                rename(item, newPath);
                path = newPath;
                (order != null ? moved : survivors).Add(item);
            }
            else if (overwritten?.Contains(path) == true)
            {
                removed.Add(item);
                continue;
            }
            else survivors.Add(item);
            if (newPaths.Count > 0) newPaths.Remove(path);
        }

        foreach (var path in addedSorted)
            if (newPaths.Remove(path)) // false: already listed, or repeated in this batch
                moved.Add(create(path));

        if (survivors.Count == 0 && moved.Count == 0 && removed.FindIndex(isKeep) is >= 0 and var keep)
        {
            survivors.Add(removed[keep]);
            removed.RemoveAt(keep);
        }
        if (removed.Count == 0 && moved.Count == 0) return new Result<T>(survivors, removed, Changed: false);
        if (moved.Count == 0) return new Result<T>(survivors, removed, Changed: true);

        var itemOrder = Comparer<T>.Create((a, b) => order!.Compare(pathOf(a), pathOf(b)));
        // Additions arrive sorted; only renamed items mixed in need a sort (a few at most).
        if (renamed is { Count: > 0 }) moved.Sort(itemOrder);
        return new Result<T>(FolderListing.MergeSorted(survivors, moved, itemOrder), removed, Changed: true);
    }

    /// <summary>
    /// Where the viewer lands after a change: the current key's new position if it is still listed; otherwise
    /// the new key at the same path (<paramref name="isReplacement"/> — the file was replaced in place, e.g. an
    /// editor saved over it, so the viewer stays on it, reloaded); otherwise the first still-listed key after it
    /// in the old order, otherwise the last still-listed one before it, otherwise (only new keys are left) the
    /// first position.
    /// </summary>
    public static int PositionAfter(IReadOnlyList<int> oldKeys, int oldPosition, IReadOnlyList<int> keys,
        int currentKey, Predicate<int> isListed, Predicate<int>? isReplacement = null)
    {
        int target = currentKey;
        if (!isListed(currentKey) && isReplacement != null)
            for (int i = 0; i < keys.Count; i++)
                if (isReplacement(keys[i]))
                    return i;
        if (!isListed(currentKey) && oldPosition >= 0 && oldPosition < oldKeys.Count)
        {
            target = -1;
            for (int i = oldPosition + 1; i < oldKeys.Count && target < 0; i++)
                if (isListed(oldKeys[i])) target = oldKeys[i];
            for (int i = oldPosition - 1; i >= 0 && target < 0; i--)
                if (isListed(oldKeys[i])) target = oldKeys[i];
        }
        return Math.Max(0, KeyWindow.IndexOf(keys, target, centre: 0, half: keys.Count));
    }
}
