using FlyPhotos.Core.Model;
using FlyPhotos.Display.Sources;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using FlyPhotos.Tests.Display.Harness;

namespace FlyPhotos.Tests.Display;

/// <summary>
/// Folder mode's list source on its own, on real temp folders: the paths the controller can't reach from the disk on
/// cue — a rescan after the watcher lost events, and a batch from a folder already left.
/// </summary>
[TestClass]
public sealed class FolderSourceTests : PhotoSourceTestBase
{
    [TestMethod]
    public async Task A_rescan_relists_the_folder_and_keeps_the_photo_on_screen_even_if_unsupported()
    {
        var folder = Folder("b", "a.jpg", "b.jpg", "c.jpg", "keep.xyz");
        using var source = new FolderSource();
        Assert.AreEqual(3, source.ListInitial(Path.Combine(folder, "b.jpg")).Files.Count);
        var watcher = WatcherOf(source, () => File.WriteAllBytes(Path.Combine(folder, "d.jpg"), []));
        File.Delete(Path.Combine(folder, "a.jpg"));

        var batch = await source.ResolveChangeAsync(new WatcherSourceChange(watcher, Rescan), keepName: "keep.xyz");

        Assert.IsNotNull(batch);
        Assert.IsTrue(batch.IsRemoved(Path.Combine(folder, "a.jpg")), "gone from disk");
        Assert.IsFalse(batch.IsRemoved(Path.Combine(folder, "b.jpg")));
        Assert.IsFalse(batch.IsRemoved(Path.Combine(folder, "keep.xyz")), "the photo on screen stays");
        CollectionAssert.AreEquivalent(new[] { "b.jpg", "c.jpg", "d.jpg", "keep.xyz" },
            batch.Added.Select(Path.GetFileName).ToList());
        Assert.IsNotNull(batch.Order, "additions come sorted");
    }

    [TestMethod]
    public async Task Rescan_on_missing_or_access_denied_folder_returns_null()
    {
        // Dropped share / deleted folder: rescan returns null instead of emptying the list.
        var goneDir = Folder("gone", "a.jpg", "b.jpg");
        using var goneSource = new FolderSource();
        goneSource.ListInitial(Path.Combine(goneDir, "a.jpg"));
        var goneWatcher = goneSource.Watcher!;
        Assert.IsNotNull(goneWatcher);
        goneWatcher.Dispose();
        Directory.Delete(goneDir, recursive: true);

        Assert.IsNull(await goneSource.ResolveChangeAsync(new WatcherSourceChange(goneWatcher, Rescan), keepName: "a.jpg"),
            "missing folder leaves the list untouched");

        // Access-denied folder: rescan returns null instead of emptying the list.
        var deniedDir = Folder("denied", "a.jpg", "b.jpg");
        using var deniedSource = new FolderSource();
        deniedSource.ListInitial(Path.Combine(deniedDir, "a.jpg"));
        var deniedWatcher = deniedSource.Watcher!;
        Assert.IsNotNull(deniedWatcher);
        using (DenyListDirectory(deniedDir))
        {
            Assert.IsNull(await deniedSource.ResolveChangeAsync(
                    new WatcherSourceChange(deniedWatcher, Rescan), keepName: "a.jpg"),
                "access-denied folder leaves the list untouched");
        }
    }

    [TestMethod]
    public async Task Backup_rename_save_replaces_original_fresh_and_preserves_sort_order()
    {
        AppConfig.Settings.FolderSortBy = FolderSortBy.Size;
        var folder = Folder("save");
        var aPath = Path.Combine(folder, "a.jpg");
        var backupPath = Path.Combine(folder, "a_backup.jpg");
        File.WriteAllBytes(aPath, new byte[10]); // small original -> becomes backup
        using var source = new FolderSource();
        source.ListInitial(aPath);
        var watcher = source.Watcher!;
        Assert.IsNotNull(watcher);

        var batch = await source.ResolveChangeAsync(
            new WatcherSourceChange(watcher, new FolderChanges(
                [new FileStamp(aPath, 2, 2, 500)], [], [new FileRename(aPath, backupPath)], false)),
            keepName: "a.jpg");

        Assert.IsNotNull(batch);
        Assert.IsTrue(batch.IsRemoved(aPath), "old a.jpg is retired so fresh a.jpg replaces it");
        Assert.IsTrue(batch.Renamed == null || !batch.Renamed.ContainsKey(aPath),
            "backup rename does not move the viewer's item onto a_backup.jpg");
        // Sorted by Size ascending: a_backup.jpg (old size 10) must sort before new a.jpg (size 500).
        CollectionAssert.AreEqual(new[] { "a_backup.jpg", "a.jpg" },
            batch.Added.Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public void Folder_mode_backup_rename_save_reloads_original_and_lists_backup()
    {
        using var h = new DisplayHarness(photos: 3, openAt: 1, source: ListSource.Folder);
        h.Open();
        var oldPhoto = h.Current;
        var origPath = oldPhoto.FilePath;
        var backupPath = Path.Combine(h.PhotoFolder, "img_00001_backup.jpg");

        File.Move(origPath, backupPath);
        File.WriteAllBytes(origPath, [1, 2, 3]);
        h.RunUntil(() => !ReferenceEquals(h.Current, oldPhoto), "fresh photo replaces original");
        h.Settle();

        Assert.AreEqual("img_00001.jpg", h.CurrentName, "viewer stays on original file, reloaded");
        Assert.AreEqual(4, h.Nav.Keys.Count, "backup also appears in Folder mode");
        Assert.IsNull(oldPhoto.Slots.Hq, "old photo retired");
        h.CheckInvariants();
    }

    [TestMethod]
    public async Task A_batch_from_a_folder_left_behind_is_stale()
    {
        var before = Folder("b", "b1.jpg");
        Folder("c", "c1.jpg");
        using var source = new FolderSource();
        source.ListInitial(Path.Combine(before, "b1.jpg"));
        var old = WatcherOf(source, () => File.WriteAllBytes(Path.Combine(before, "b2.jpg"), []));

        var switched = await source.SwitchSiblingAsync(NavDirection.Next);

        Assert.AreEqual("c", switched?.DisplayName);
        Assert.IsNull(await source.ResolveChangeAsync(
            new WatcherSourceChange(old, new FolderChanges([], [Path.Combine(before, "b1.jpg")], [], false)),
            keepName: null), "normal batch from old folder yields nothing");
        Assert.IsNull(await source.ResolveChangeAsync(new WatcherSourceChange(old, Rescan), keepName: null),
            "a rescan for it yields nothing");
    }

    [TestMethod]
    public void Disposing_during_a_folder_switch_leaves_no_watcher_behind()
    {
        var before = Folder("b", "b1.jpg");
        Folder("c", "c1.jpg");
        var source = new FolderSource();
        source.ListInitial(Path.Combine(before, "b1.jpg"));
        using var ui = new ManualUi(); // the switch finishes on this "UI thread", after the dispose below

        var switching = source.SwitchSiblingAsync(NavDirection.Next);
        source.Dispose();
        var deadline = Environment.TickCount64 + 5_000;
        while (!switching.IsCompleted)
        {
            ui.RunPending();
            Assert.IsTrue(Environment.TickCount64 < deadline, "the switch finished");
            Thread.Sleep(1);
        }

        Assert.IsNull(switching.Result, "nothing to switch to once disposed");
        Assert.IsFalse(source.CanSwitchSibling, "the sibling's watcher was stopped, not kept");
    }
}
