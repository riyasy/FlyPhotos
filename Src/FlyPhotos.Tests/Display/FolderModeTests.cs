using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Tests.Display.Harness;

namespace FlyPhotos.Tests.Display;

/// <summary>
/// Folder mode end to end on real temp folders: the watcher's adds and deletes reach the screen, a rename moves the
/// photo with the viewer, and switching to a sibling folder holds HQ loading for the quiet period.
/// </summary>
[TestClass]
public sealed class FolderModeTests
{
    [TestMethod]
    public void Files_added_and_deleted_on_disk_reach_the_list_and_the_viewer_stays_on_its_photo()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 2, source: ListSource.Folder);
        h.Open();
        File.WriteAllBytes(Path.Combine(h.PhotoFolder, "img_00002b.jpg"), []);
        h.RunUntil(() => h.Nav.Keys.Count == 6, "the watcher's add");
        Assert.AreEqual("img_00002.jpg", h.CurrentName);

        File.Delete(h.PathOf(0));
        h.RunUntil(() => h.Nav.Keys.Count == 5, "the watcher's delete");
        Assert.AreEqual("img_00002.jpg", h.CurrentName);
        Assert.AreEqual(1, h.Nav.Position);

        var shown = h.Current;
        File.Delete(shown.FilePath);
        h.RunUntil(() => !ReferenceEquals(h.Current, shown), "the deleted photo on screen to be replaced");
        Assert.AreEqual("img_00002b.jpg", h.CurrentName, "the next one in sort order");
        h.Settle();
        Assert.IsNull(shown.Slots.Hq, "the deleted photo's images are released");
        h.CheckInvariants();
    }

    [TestMethod]
    public void Renaming_in_fly_moves_the_photo_and_the_viewer_with_it()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 1, source: ListSource.Folder);
        h.Open();
        var photo = h.Current;
        RenameResult? result = null;
        h.Run(async () => result = await h.Controller.RenameCurrentPhoto("zzz.jpg"));
        Assert.IsTrue(result!.Success, result.FailMessage);
        Assert.AreSame(photo, h.Current, "the same photo, key and images");
        Assert.AreEqual("zzz.jpg", h.CurrentName);
        Assert.AreEqual(4, h.Nav.Position, "moved to its sorted place");
        Assert.IsTrue(h.Canvas.Renames.Any(r => r.New.EndsWith("zzz.jpg")));
        // The watcher reports the same rename a moment later: nothing left to do.
        Thread.Sleep(300);
        h.Settle();
        Assert.AreEqual(5, h.Nav.Keys.Count);
        h.CheckInvariants();
    }

    [TestMethod]
    public void Switching_to_a_sibling_folder_shows_its_first_photo_and_holds_hq_for_the_quiet_period()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 2, source: ListSource.Folder);
        var after = Directory.CreateDirectory(Path.Combine(h.Folder, "c_photos")).FullName;
        foreach (var n in new[] { "c1.jpg", "c2.jpg", "c3.jpg" }) File.WriteAllBytes(Path.Combine(after, n), []);
        Directory.CreateDirectory(Path.Combine(h.Folder, "a_empty")); // no images: skipped
        h.Open();
        var oldPhotos = h.Nav.Keys.Select(k => h.Controller.Photos.GetPhoto(k)!).ToList();

        string? name = null;
        h.Run(async () => name = await h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next));
        Assert.AreEqual("c_photos", name);
        Assert.AreEqual("c1.jpg", h.CurrentName);
        Assert.AreEqual(3, h.Nav.Keys.Count);
        h.Settle();
        Assert.IsFalse(h.Decoder.All.Any(d => d.Kind == DecodeKind.Hq && d.Path.StartsWith(after)), "HQ held while skipping folders");
        Assert.AreEqual(DisplayLevel.Preview, h.ShownLevel, "previews still load");

        h.Advance(500);
        h.Settle();
        Assert.AreEqual(DisplayLevel.Hq, h.ShownLevel);
        Assert.IsTrue(oldPhotos.All(p => p.Slots.Preview == null && p.Slots.Hq == null), "the old folder's images are released");

        h.Run(async () => name = await h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next));
        Assert.IsNull(name, "no folder after c_photos");
        Assert.AreEqual(NavDirection.Next, h.Strip.Bounces[^1]);
        h.Run(async () => name = await h.Controller.TryOpenSiblingFolderAsync(NavDirection.Prev));
        Assert.AreEqual("b_photos", name);
        Assert.AreEqual("img_00000.jpg", h.CurrentName);
        h.Run(async () => name = await h.Controller.TryOpenSiblingFolderAsync(NavDirection.Prev));
        Assert.IsNull(name, "a folder without images is skipped, and there is none before it");
        h.Settle();
        h.Advance(500);
        h.Settle();
        h.CheckInvariants();
    }

    [TestMethod]
    public void A_file_added_before_the_listing_is_published_appears_once()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 2, source: ListSource.Folder);
        Thread.Sleep(300); // the startup thread has watched and listed the folder, and waits for the first photo
        File.WriteAllBytes(Path.Combine(h.PhotoFolder, "img_00002b.jpg"), []);
        Thread.Sleep(800); // the watcher's batch is out, held until the listing is published
        h.Open();

        h.RunUntil(() => h.Nav.Keys.Count == 6, "the new file");
        Thread.Sleep(300);
        h.Settle();
        Assert.AreEqual(6, h.Nav.Keys.Count, "listed once, not twice");
        Assert.AreEqual(1, h.Nav.Keys.Count(k => h.Controller.Photos.GetPhoto(k)!.FilePath.EndsWith("img_00002b.jpg")));
        Assert.AreEqual("img_00002.jpg", h.CurrentName);
        h.CheckInvariants();
    }

    [TestMethod]
    public void A_held_folder_switch_key_switches_one_folder_at_a_time()
    {
        using var h = new DisplayHarness(photos: 3, source: ListSource.Folder);
        foreach (var (folder, file) in new[] { ("c_photos", "c1.jpg"), ("d_photos", "d1.jpg") })
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(h.Folder, folder)).FullName, file), []);
        h.Open();

        var first = h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next);
        var repeat = h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next); // key repeat while the switch runs
        Assert.IsTrue(repeat.IsCompleted, "dropped at once");
        Assert.IsNull(repeat.Result);

        h.RunUntil(() => first.IsCompleted, "the first switch", stepCache: false);
        Assert.AreEqual("c_photos", first.Result, "one folder on, not two");
        Assert.AreEqual("c1.jpg", h.CurrentName);
        h.Settle();
        h.Advance(500);
        h.Settle();
        h.CheckInvariants();
    }

    [TestMethod]
    public void Deleting_in_fly_then_the_watchers_report_of_it_removes_the_photo_once()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 2, source: ListSource.Folder);
        h.Controller.DeleteFile = path =>
        {
            File.Delete(path); // a real delete, so the watcher reports it; not to the Recycle Bin
            return Task.FromResult(new DeleteResult(true, false));
        };
        h.Open();
        DeleteResult? result = null;
        h.Run(async () => result = await h.Controller.DeleteCurrentPhoto(h.Controller.CurrentPhotoKey));
        Assert.IsTrue(result!.DeleteSuccess);
        Assert.AreEqual("img_00003.jpg", h.CurrentName);
        var shown = h.Current;

        Thread.Sleep(300); // the watcher's report of the delete: nothing left to do
        h.Settle();
        Assert.AreEqual(4, h.Nav.Keys.Count);
        Assert.AreSame(shown, h.Current, "the viewer does not move again");
        Assert.AreEqual(2, h.Nav.Position);
        h.CheckInvariants();
    }

    [TestMethod]
    public void Closing_during_a_folder_switch_switches_nothing()
    {
        using var h = new DisplayHarness(photos: 3, source: ListSource.Folder);
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(h.Folder, "c_photos")).FullName, "c1.jpg"), []);
        h.Open();
        var keys = h.Nav.Keys;

        var switching = h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next); // finds the sibling off the UI thread
        h.Controller.Dispose(); // the window closes meanwhile
        h.RunUntil(() => switching.IsCompleted, "the switch", stepCache: false);

        Assert.IsNull(switching.Result);
        Assert.AreSame(keys, h.Nav.Keys, "the list is untouched after close");
        Assert.AreEqual(0, h.Strip.Bounces.Count);
    }

    [TestMethod]
    public void A_watcher_batch_queued_at_close_is_dropped()
    {
        using var h = new DisplayHarness(photos: 3, source: ListSource.Folder);
        h.Open();
        File.WriteAllBytes(Path.Combine(h.PhotoFolder, "img_00001b.jpg"), []);
        var deadline = Environment.TickCount64 + 5_000;
        while (h.Ui.Queued == 0) // the watcher's batch, waiting for the UI thread
        {
            Assert.IsTrue(Environment.TickCount64 < deadline, "the watcher reported the new file");
            Thread.Sleep(5);
        }

        h.Controller.Dispose();
        h.Ui.RunPending();
        Assert.AreEqual(3, h.Nav.Keys.Count, "not applied after close");
    }

    [TestMethod]
    public void A_folder_that_cannot_be_watched_opens_alone_and_cannot_switch_folders()
    {
        using var h = new DisplayHarness(photos: 3, source: ListSource.Folder,
            beforeStart: folder => Directory.Delete(folder, recursive: true));
        var sibling = Directory.CreateDirectory(Path.Combine(h.Folder, "c_photos")).FullName;
        File.WriteAllBytes(Path.Combine(sibling, "c1.jpg"), []);
        h.Open();
        Assert.AreEqual(1, h.Nav.Keys.Count);

        string? name = "unset";
        h.Run(async () => name = await h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next));
        Assert.IsNull(name, "siblings are found from the watched folder; there is none");
        Assert.AreEqual(0, h.Strip.Bounces.Count, "not even a bounce");
        h.CheckInvariants();
    }

    [TestMethod]
    public void Files_added_after_switching_to_a_sibling_folder_appear_in_the_new_folder()
    {
        using var h = new DisplayHarness(photos: 3, source: ListSource.Folder);
        var nextDir = Directory.CreateDirectory(Path.Combine(h.Folder, "c_photos")).FullName;
        File.WriteAllBytes(Path.Combine(nextDir, "c1.jpg"), []);
        h.Open();

        string? name = null;
        h.Run(async () => name = await h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next));
        Assert.AreEqual("c_photos", name);
        Assert.AreEqual(1, h.Nav.Keys.Count);

        File.WriteAllBytes(Path.Combine(nextDir, "c2.jpg"), []);
        h.RunUntil(() => h.Nav.Keys.Count == 2, "file added in switched folder");
        h.Advance(500);
        h.Settle();
        h.CheckInvariants();
    }
}
