using FlyPhotos.Core.Model;
using FlyPhotos.Display.State;
using FlyPhotos.Tests.Display.Harness;

namespace FlyPhotos.Tests.Display;

/// <summary>
/// Delete and rename through the controller, as the window calls them: where the viewer goes, what is released, and
/// that a delete and a list change never run at once. The delete itself is scripted (the real one fills the Recycle
/// Bin); the rename is real.
/// </summary>
[TestClass]
public sealed class DeleteAndRenameTests
{
    private static DeleteResult Delete(DisplayHarness h)
    {
        DeleteResult? result = null;
        h.Run(async () => result = await h.Controller.DeleteCurrentPhoto(h.Controller.CurrentPhotoKey));
        return result!;
    }

    // Records the paths asked for and reports success, without touching the disk.
    private static List<string> DeleteSucceeds(DisplayHarness h)
    {
        var deleted = new List<string>();
        h.Controller.DeleteFile = path =>
        {
            deleted.Add(path);
            return Task.FromResult(new DeleteResult(true, false));
        };
        return deleted;
    }

    // --- Delete ---

    [TestMethod]
    public void Deleting_the_photo_on_screen_shows_the_next_one_and_releases_its_images()
    {
        using var h = new DisplayHarness(photos: 10, openAt: 3);
        var deleted = DeleteSucceeds(h);
        h.Open();
        var photo = h.Current;
        Assert.IsTrue(h.Controller.CanDeleteCurrentPhoto());

        var result = Delete(h);

        Assert.IsTrue(result.DeleteSuccess);
        Assert.IsFalse(result.IsLastPhoto);
        CollectionAssert.AreEqual(new[] { h.PathOf(3) }, deleted);
        Assert.AreEqual("img_00004.jpg", h.CurrentName);
        Assert.AreEqual(3, h.Nav.Position);
        Assert.AreEqual(9, h.Nav.Keys.Count);
        Assert.IsFalse(h.Nav.Keys.Any(k => ReferenceEquals(h.Controller.Photos.GetPhoto(k), photo)), "gone from the list");
        Assert.IsNull(photo.Slots.Hq, "its images are released");
        Assert.IsNull(photo.Slots.Preview);
        h.Settle();
        h.CheckInvariants();
    }

    [TestMethod]
    public void Deleting_the_last_photo_in_the_list_shows_the_one_before()
    {
        using var h = new DisplayHarness(photos: 10, openAt: 9);
        DeleteSucceeds(h);
        h.Open();

        var result = Delete(h);

        Assert.IsTrue(result.DeleteSuccess);
        Assert.IsFalse(result.IsLastPhoto);
        Assert.AreEqual("img_00008.jpg", h.CurrentName);
        Assert.AreEqual(8, h.Nav.Position);
        Assert.AreEqual(9, h.Nav.Keys.Count);
        h.Settle();
        h.CheckInvariants();
    }

    [TestMethod]
    public void Deleting_the_only_photo_reports_it_and_leaves_the_photo_for_the_closing_window()
    {
        using var h = new DisplayHarness(photos: 1);
        DeleteSucceeds(h);
        h.Open();
        var photo = h.Current;

        var result = Delete(h);

        Assert.IsTrue(result.DeleteSuccess);
        Assert.IsTrue(result.IsLastPhoto, "the window closes the app");
        Assert.AreEqual(1, h.Nav.Keys.Count, "the list is left alone: the close animation still draws it");
        Assert.AreSame(photo, h.Canvas.HeldPhoto);
        h.CheckInvariants();
    }

    [TestMethod]
    public void A_failed_delete_changes_nothing()
    {
        using var h = new DisplayHarness(photos: 10, openAt: 3);
        h.Controller.DeleteFile = _ => Task.FromResult(new DeleteResult(false, false, "locked"));
        h.Open();
        var photo = h.Current;
        int installs = h.Canvas.History.Count;

        var result = Delete(h);

        Assert.IsFalse(result.DeleteSuccess);
        Assert.AreEqual("locked", result.FailMessage);
        Assert.AreSame(photo, h.Current);
        Assert.AreEqual(10, h.Nav.Keys.Count);
        Assert.AreEqual(installs, h.Canvas.History.Count, "nothing reinstalled");
        Assert.IsNotNull(photo.Slots.Hq, "its images are kept");
        h.CheckInvariants();
    }

    [TestMethod]
    public void A_list_change_that_arrives_during_a_delete_waits_for_it()
    {
        using var h = new DisplayHarness(photos: 10, openAt: 3);
        var onDisk = new TaskCompletionSource<DeleteResult>();
        h.Controller.DeleteFile = _ => onDisk.Task;
        h.Open();

        var delete = h.Controller.DeleteCurrentPhoto(h.Controller.CurrentPhotoKey);
        var change = h.Controller.ChangeListAsync(ListChangeBatch.Remove(h.PathOf(4))); // e.g. a watcher batch
        h.Ui.RunPending();
        Assert.IsFalse(change.IsCompleted, "waits for the delete");
        Assert.AreEqual(10, h.Nav.Keys.Count);

        onDisk.SetResult(new DeleteResult(true, false));
        h.RunUntil(() => delete.IsCompleted && change.IsCompleted, "the delete, then the list change", stepCache: false);

        Assert.IsTrue(delete.Result.DeleteSuccess);
        Assert.AreEqual(8, h.Nav.Keys.Count, "both photos are gone");
        Assert.AreEqual("img_00005.jpg", h.CurrentName, "the delete showed 4, then its removal showed 5");
        Assert.AreEqual(3, h.Nav.Position);
        h.Settle();
        h.CheckInvariants();
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(1)] // the only photo: the window is closing already and must not be told to close again
    public void Closing_while_a_delete_is_on_disk_leaves_the_disposed_controller_alone(int photos)
    {
        using var h = new DisplayHarness(photos: photos);
        var onDisk = new TaskCompletionSource<DeleteResult>();
        h.Controller.DeleteFile = _ => onDisk.Task;
        h.Open();
        var photo = h.Current;
        var keys = h.Nav.Keys;
        int installs = h.Canvas.History.Count;

        var deleting = h.Controller.DeleteCurrentPhoto(h.Controller.CurrentPhotoKey);
        h.Controller.Dispose();
        onDisk.SetResult(new DeleteResult(true, false));
        h.RunUntil(() => deleting.IsCompleted, "delete finished", stepCache: false);

        Assert.IsTrue(deleting.Result.DeleteSuccess, "the file is gone");
        Assert.IsFalse(deleting.Result.IsLastPhoto);
        Assert.AreSame(keys, h.Nav.Keys, "list untouched after dispose");
        Assert.AreSame(photo, h.Current);
        Assert.AreEqual(installs, h.Canvas.History.Count, "nothing shown after dispose");
    }

    // --- Rename (Explorer mode; Folder mode is in FolderModeTests) ---

    [TestMethod]
    public void Renaming_in_explorer_mode_keeps_the_photo_where_it_is()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 1);
        h.Open();
        var details = new List<FileDisplayDetails>();
        h.Controller.FileNameOrDetailsChanged += details.Add;
        var photo = h.Current;
        var oldPath = photo.FilePath;
        var keysBefore = h.Nav.Keys;

        RenameResult? result = null;
        h.Run(async () => result = await h.Controller.RenameCurrentPhoto("zzz.jpg"));

        Assert.IsTrue(result!.Success, result.FailMessage);
        var newPath = Path.Combine(h.PhotoFolder, "zzz.jpg");
        Assert.AreSame(photo, h.Current, "the same photo, key and images");
        Assert.AreSame(keysBefore, h.Nav.Keys, "in-place rename keeps the same key list reference");
        Assert.AreEqual(newPath, photo.FilePath);
        Assert.AreEqual(1, h.Nav.Position, "Explorer's order is kept: no move to a sorted place");
        Assert.IsTrue(File.Exists(newPath) && !File.Exists(oldPath), "renamed on disk");
        CollectionAssert.Contains(h.Canvas.Renames, (oldPath, newPath), "the canvas follows the new path");
        Assert.AreEqual("[2/5] zzz.jpg (2 x 2)", details[^1].DisplayText);
        h.CheckInvariants();
    }

    [TestMethod]
    public void A_disk_cache_write_running_during_a_rename_is_filed_under_the_name_it_was_decoded_from()
    {
        // FMEA 21. Nothing quick for the first photo, so the cache decodes its preview from the file and writes it.
        using var h = new DisplayHarness(photos: 5, openAt: 1, script: d => d.Kind switch
        {
            DecodeKind.FirstPreview => Reply.Nothing,
            DecodeKind.DiskWrite => Reply.Pending,
            _ => Reply.Item,
        });
        h.Open();
        var oldPath = h.Current.FilePath;
        var write = h.Decoder.PendingOf(DecodeKind.DiskWrite).Single(d => d.Path == oldPath);

        RenameResult? result = null;
        h.Run(async () => result = await h.Controller.RenameCurrentPhoto("zzz.jpg"));
        Assert.IsTrue(result!.Success, result.FailMessage);
        write.Succeed();
        h.Settle();

        CollectionAssert.AreEqual(new[] { oldPath }, h.Decoder.DiskWrites.ToArray(),
            "written once, under the path read when the job started, not the new one");
        Assert.AreEqual(Path.Combine(h.PhotoFolder, "zzz.jpg"), h.Current.FilePath);
        h.CheckInvariants();
    }

    [TestMethod]
    [DataRow(ListSource.Explorer)]
    [DataRow(ListSource.Folder)]
    public void A_rename_can_change_only_the_case_of_the_name(ListSource source)
    {
        using var h = new DisplayHarness(photos: 5, openAt: 1, source: source);
        h.Open();
        var photo = h.Current;

        RenameResult? result = null;
        h.Run(async () => result = await h.Controller.RenameCurrentPhoto("IMG_00001.jpg"));
        Assert.IsTrue(result!.Success, result.FailMessage);
        Thread.Sleep(300); // Folder mode: the watcher reports the same rename
        h.Settle();

        Assert.AreSame(photo, h.Current);
        Assert.AreEqual("IMG_00001.jpg", h.CurrentName);
        Assert.AreEqual(1, h.Nav.Position);
        Assert.AreEqual(5, h.Nav.Keys.Count);
        CollectionAssert.Contains(Directory.GetFiles(h.PhotoFolder).Select(Path.GetFileName).ToArray(), "IMG_00001.jpg", "renamed on disk");
        h.CheckInvariants();
    }

    [TestMethod]
    public void A_rename_onto_an_existing_file_fails_and_changes_nothing()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 1);
        h.Open();
        var photo = h.Current;
        var oldPath = photo.FilePath;

        RenameResult? result = null;
        h.Run(async () => result = await h.Controller.RenameCurrentPhoto("img_00003.jpg"));

        Assert.IsFalse(result!.Success);
        Assert.IsFalse(string.IsNullOrEmpty(result.FailMessage), "the user is told why");
        Assert.AreSame(photo, h.Current);
        Assert.AreEqual(oldPath, photo.FilePath);
        Assert.AreEqual(1, h.Nav.Position);
        Assert.AreEqual(5, h.Nav.Keys.Count);
        Assert.IsTrue(File.Exists(oldPath) && File.Exists(h.PathOf(3)), "neither file touched");
        Assert.AreEqual(0, h.Canvas.Renames.Count);
        // The failure message comes from the app's resources, which the test process may not load; if so it is
        // logged as an error and reported with the exception's message instead. Either way it is a failed rename.
        h.Log.Errors.Clear();
        h.CheckInvariants();
    }

    [TestMethod]
    public void Rename_waiting_behind_a_held_gate_renames_the_original_photo_not_the_one_navigated_to()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 1);
        var deleteHold = new TaskCompletionSource<DeleteResult>();
        h.Controller.DeleteFile = _ => deleteHold.Task;
        var renamedPairs = new List<(string Old, string New)>();
        h.Controller.RenameFile = (o, n) =>
        {
            renamedPairs.Add((o, n));
            return Task.FromResult(new RenameResult(true));
        };
        h.Open();
        var otherPath = h.PathOf(2);

        // Hold _listChangeGate with a delete of photo 1, navigate to photo 2, then queue rename on photo 2,
        // then move to photo 3 before the gate releases.
        var deleting = h.Controller.DeleteCurrentPhoto(h.Controller.CurrentPhotoKey);
        h.Next(); // now showing img_00002.jpg
        var renaming = h.Controller.RenameCurrentPhoto("picked_for_2.jpg");
        h.Next(); // now showing img_00003.jpg while rename is still waiting for the gate

        deleteHold.SetResult(new DeleteResult(true, false));
        h.RunUntil(() => deleting.IsCompleted && renaming.IsCompleted, "delete and rename", stepCache: false);

        Assert.AreEqual(1, renamedPairs.Count);
        Assert.AreEqual(otherPath, renamedPairs[0].Old, "renamed the photo that was on screen when rename began");
        Assert.AreEqual(Path.Combine(h.PhotoFolder, "picked_for_2.jpg"), renamedPairs[0].New);
        Assert.AreEqual("img_00003.jpg", h.CurrentName, "photo 3 was not touched");
        h.Settle();
        h.CheckInvariants();
    }

    [TestMethod]
    public void Rename_waiting_behind_a_folder_switch_does_not_rename_a_file_in_the_new_folder()
    {
        using var h = new DisplayHarness(photos: 3, openAt: 0, source: ListSource.Folder);
        var nextDir = Directory.CreateDirectory(Path.Combine(h.Folder, "c_photos")).FullName;
        File.WriteAllBytes(Path.Combine(nextDir, "c1.jpg"), []);
        var renamedPairs = new List<(string Old, string New)>();
        h.Controller.RenameFile = (o, n) =>
        {
            renamedPairs.Add((o, n));
            return Task.FromResult(new RenameResult(true));
        };
        h.Open();
        var originalPath = h.Current.FilePath;

        var switching = h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next);
        var renaming = h.Controller.RenameCurrentPhoto("old_folder_name.jpg");
        h.RunUntil(() => switching.IsCompleted && renaming.IsCompleted, "switch and rename", stepCache: false);

        Assert.AreEqual(1, renamedPairs.Count);
        Assert.AreEqual(originalPath, renamedPairs[0].Old, "never renames c1.jpg in the switched-to folder");
        Assert.AreEqual("c1.jpg", h.CurrentName);
        h.Advance(500);
        h.Settle();
        h.CheckInvariants();
    }

    [TestMethod]
    public void Closing_while_a_rename_is_on_disk_does_not_mutate_the_disposed_controller()
    {
        using var h = new DisplayHarness(photos: 3, openAt: 1);
        var diskRename = new TaskCompletionSource<RenameResult>();
        h.Controller.RenameFile = (_, _) => diskRename.Task;
        h.Open();
        var oldPath = h.Current.FilePath;

        var renaming = h.Controller.RenameCurrentPhoto("after_close.jpg");
        h.Controller.Dispose();
        diskRename.SetResult(new RenameResult(true));
        h.RunUntil(() => renaming.IsCompleted, "rename finished", stepCache: false);

        Assert.IsTrue(renaming.Result.Success);
        Assert.AreEqual(oldPath, h.Current.FilePath, "list untouched after dispose");
        Assert.AreEqual(0, h.Canvas.Renames.Count);
    }

    [TestMethod]
    public void Closing_while_a_rename_waits_on_the_gate_returns_aborted_without_touching_disk()
    {
        using var h = new DisplayHarness(photos: 3, openAt: 1);
        var deleteHold = new TaskCompletionSource<DeleteResult>();
        h.Controller.DeleteFile = _ => deleteHold.Task;
        int renameCalls = 0;
        h.Controller.RenameFile = (_, _) =>
        {
            renameCalls++;
            return Task.FromResult(new RenameResult(true));
        };
        h.Open();

        var deleting = h.Controller.DeleteCurrentPhoto(h.Controller.CurrentPhotoKey);
        var renaming = h.Controller.RenameCurrentPhoto("after_close.jpg");
        h.Controller.Dispose();
        deleteHold.SetResult(new DeleteResult(false, false, aborted: true));
        h.RunUntil(() => deleting.IsCompleted && renaming.IsCompleted, "delete and rename finished", stepCache: false);

        Assert.IsFalse(renaming.Result.Success);
        Assert.IsTrue(renaming.Result.Aborted, "closing while waiting reports aborted so UI shows no error dialog");
        Assert.AreEqual("", renaming.Result.FailMessage);
        Assert.AreEqual(0, renameCalls, "disk rename must not run after close");
    }

    [TestMethod]
    public void Delete_aborts_when_viewer_moved_before_confirm_completed()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 1);
        var deleted = DeleteSucceeds(h);
        h.Open();
        var capturedKey = h.Controller.CurrentPhotoKey;

        // Viewer moved (e.g. watcher batch or navigation) while confirmation dialog was open.
        h.Next();
        DeleteResult? result = null;
        h.Run(async () => result = await h.Controller.DeleteCurrentPhoto(capturedKey));

        Assert.IsTrue(result!.Aborted, "delete must abort when another photo is now showing");
        Assert.IsFalse(result.DeleteSuccess);
        Assert.IsFalse(result.IsLastPhoto);
        Assert.AreEqual(0, deleted.Count, "wrong photo must not be deleted");
        Assert.AreEqual("img_00002.jpg", h.CurrentName);
        Assert.AreEqual(5, h.Nav.Keys.Count);
        h.CheckInvariants();
    }

    [TestMethod]
    public void Delete_arriving_while_rename_holds_gate_waits_and_deletes_the_renamed_file()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 1);
        var diskRename = new TaskCompletionSource<RenameResult>();
        h.Controller.RenameFile = (_, _) => diskRename.Task;
        var deleted = DeleteSucceeds(h);
        h.Open();

        var renaming = h.Controller.RenameCurrentPhoto("renamed_before_delete.jpg");
        var deleting = h.Controller.DeleteCurrentPhoto(h.Controller.CurrentPhotoKey);
        h.Ui.RunPending();
        Assert.IsFalse(deleting.IsCompleted, "delete waits for rename to finish");

        diskRename.SetResult(new RenameResult(true));
        h.RunUntil(() => renaming.IsCompleted && deleting.IsCompleted, "rename then delete", stepCache: false);

        Assert.IsTrue(renaming.Result.Success);
        Assert.IsTrue(deleting.Result.DeleteSuccess);
        CollectionAssert.AreEqual(new[] { Path.Combine(h.PhotoFolder, "renamed_before_delete.jpg") }, deleted);
        Assert.AreEqual(4, h.Nav.Keys.Count);
        Assert.AreEqual("img_00002.jpg", h.CurrentName);
        h.Settle();
        h.CheckInvariants();
    }

    [TestMethod]
    public void Delete_waiting_behind_a_switch_to_a_single_photo_folder_aborts_without_closing()
    {
        using var h = new DisplayHarness(photos: 3, openAt: 0, source: ListSource.Folder);
        var nextDir = Directory.CreateDirectory(Path.Combine(h.Folder, "c_photos")).FullName;
        File.WriteAllBytes(Path.Combine(nextDir, "only.jpg"), []);
        var deleted = DeleteSucceeds(h);
        h.Open();

        var switching = h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next);
        var deleting = h.Controller.DeleteCurrentPhoto(h.Controller.CurrentPhotoKey);
        h.RunUntil(() => switching.IsCompleted && deleting.IsCompleted, "switch then delete", stepCache: false);

        Assert.IsTrue(deleting.Result.Aborted);
        Assert.IsFalse(deleting.Result.DeleteSuccess);
        Assert.IsFalse(deleting.Result.IsLastPhoto, "must not treat the new 1-photo folder as deleting the last photo");
        Assert.AreEqual(0, deleted.Count);
        Assert.AreEqual("only.jpg", h.CurrentName);
        h.Advance(500);
        h.Settle();
        h.CheckInvariants();
    }
}
