using FlyPhotos.Core.Model;
using FlyPhotos.Display.Sources;
using FlyPhotos.Display.State;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using FlyPhotos.Tests.Display.Harness;

namespace FlyPhotos.Tests.Display;

/// <summary>
/// Covers <see cref="IPhotoSource"/> implementations (<see cref="PhotoSourceFactory"/>, <see cref="SingleFileSource"/>,
/// <see cref="ExplorerSource"/> live renames/deletes/rescans) and controller behavior over a scripted source.
/// </summary>
[TestClass]
public sealed class PhotoSourceTests : PhotoSourceTestBase
{
    // --- Factory & SingleFileSource ---

    [TestMethod]
    public void Factory_selects_source_by_instance_and_list_source_setting()
    {
        AppConfig.Settings.ListSource = ListSource.Explorer;
        using (var s = PhotoSourceFactory.Create(launchedExternally: false))
            Assert.IsInstanceOfType<ExplorerSource>(s);

        AppConfig.Settings.ListSource = ListSource.Folder;
        using (var s = PhotoSourceFactory.Create(launchedExternally: false))
            Assert.IsInstanceOfType<FolderSource>(s);

        AppConfig.Volatile.IsSecondaryInstance = true;
        using (var s = PhotoSourceFactory.Create(launchedExternally: true))
            Assert.IsInstanceOfType<SingleFileSource>(s);
    }

    [TestMethod]
    public async Task SingleFileSource_exposes_no_capabilities_and_lists_only_selected_path()
    {
        using var source = new SingleFileSource();
        Assert.AreEqual(PhotoSourceCapabilities.None, source.Capabilities);
        Assert.IsFalse(source.CanSwitchSibling);

        var listing = source.ListInitial(@"C:\photos\one.jpg");
        Assert.AreEqual(0, listing.SelectedPosition);
        CollectionAssert.AreEqual(new[] { @"C:\photos\one.jpg" }, listing.Files.ToArray());
        Assert.IsNull(await source.SwitchSiblingAsync(NavDirection.Next));
    }

    // --- ExplorerSource live renames, deletes & rescans (Backlog item 9) ---

    [TestMethod]
    public void Explorer_mode_follows_external_deletes_and_renames_in_place_and_ignores_new_files()
    {
        using var h = new DisplayHarness(photos: 5, openAt: 2, source: ListSource.Explorer);
        var details = new List<FileDisplayDetails>();
        h.Controller.FileNameOrDetailsChanged += details.Add;
        h.Open();

        // New file is ignored in Explorer mode.
        File.WriteAllBytes(Path.Combine(h.PhotoFolder, "img_00002b.jpg"), []);
        Thread.Sleep(600);
        h.Settle();
        Assert.AreEqual(5, h.Nav.Keys.Count, "Explorer mode ignores newly added files");

        // External rename of current photo keeps its position and key-list reference.
        var keysBefore = h.Nav.Keys;
        var renamedPath = Path.Combine(h.PhotoFolder, "zzz_renamed.jpg");
        File.Move(h.Current.FilePath, renamedPath);
        h.RunUntil(() => h.CurrentName == "zzz_renamed.jpg", "external rename in Explorer mode");
        Assert.AreSame(keysBefore, h.Nav.Keys, "in-place rename keeps the same key list reference");
        Assert.AreEqual(2, h.Nav.Position, "Explorer view order is kept");
        Assert.IsTrue(details[^1].DisplayText.Contains("zzz_renamed.jpg"));

        // External delete of a neighbor removes it; delete of current photo advances to next.
        File.Delete(h.PathOf(0));
        h.RunUntil(() => h.Nav.Keys.Count == 4, "neighbor delete in Explorer mode");
        Assert.AreEqual("zzz_renamed.jpg", h.CurrentName);
        Assert.AreEqual(1, h.Nav.Position);

        var shown = h.Current;
        File.Delete(shown.FilePath);
        h.RunUntil(() => !ReferenceEquals(h.Current, shown), "current photo delete in Explorer mode");
        Assert.AreEqual("img_00003.jpg", h.CurrentName);
        h.Settle();
        Assert.IsNull(shown.Slots.Hq);
        h.CheckInvariants();
    }

    [TestMethod]
    public async Task Explorer_save_by_replace_and_temp_rename_over_keep_the_photo_listed()
    {
        var folder = Folder("e", "a.jpg", "b.jpg", "c.jpg", "c_backup.jpg");
        using var source = new ExplorerSource(launchedExternally: false);
        source.ListInitial(Path.Combine(folder, "a.jpg"));
        var watcher = source.Watcher!;
        Assert.IsNotNull(watcher);

        var aPath = Path.Combine(folder, "a.jpg");
        var bPath = Path.Combine(folder, "b.jpg");
        var cPath = Path.Combine(folder, "c.jpg");
        var cBackup = Path.Combine(folder, "c_backup.jpg");
        var tmpPath = Path.Combine(folder, "tmp.jpg");

        // Delete + add of same path in one batch (editor save-over): kept, returns null.
        var replaceBatch = await source.ResolveChangeAsync(
            new WatcherSourceChange(watcher, new FolderChanges([new FileStamp(aPath, 1, 1, 1)], [aPath], [], false)),
            keepName: "a.jpg");
        Assert.IsNull(replaceBatch, "replaced file must not be removed");

        // Delete + temp-image rename over the same path in one batch: kept, not removed.
        var tempRenameBatch = await source.ResolveChangeAsync(
            new WatcherSourceChange(watcher, new FolderChanges([], [bPath], [new FileRename(tmpPath, bPath)], false)),
            keepName: "b.jpg");
        Assert.IsNotNull(tempRenameBatch);
        Assert.IsFalse(tempRenameBatch.IsRemoved(bPath), "rename-over target must not be removed");

        // Backup-rename save (c -> c_backup, plus fresh c, even overwriting an existing c_backup): kept, returns null.
        var backupBatch = await source.ResolveChangeAsync(
            new WatcherSourceChange(watcher, new FolderChanges(
                [new FileStamp(cPath, 1, 1, 1)], [cBackup], [new FileRename(cPath, cBackup)], false)),
            keepName: "c.jpg");
        Assert.IsNull(backupBatch, "backup-rename save must keep c.jpg listed and ignore the backup");
    }

    [TestMethod]
    public void Explorer_backup_rename_save_keeps_viewer_on_original_photo()
    {
        using var h = new DisplayHarness(photos: 3, openAt: 1, source: ListSource.Explorer);
        h.Open();
        var origPath = h.Current.FilePath;
        var backupPath = Path.Combine(h.PhotoFolder, "img_00001_backup.jpg");

        File.Move(origPath, backupPath);
        File.WriteAllBytes(origPath, [1, 2, 3]);
        Thread.Sleep(600);
        h.Settle();

        Assert.AreEqual("img_00001.jpg", h.CurrentName, "viewer stays on original file, not backup");
        Assert.AreEqual(3, h.Nav.Keys.Count, "backup is not added in Explorer mode");
        Assert.AreEqual(1, h.Nav.Position);
        h.CheckInvariants();
    }

    [TestMethod]
    public void Explorer_watcher_does_not_emit_changes_for_new_files()
    {
        var folder = Folder("e", "a.jpg");
        using var source = new ExplorerSource(launchedExternally: false);
        int events = 0;
        source.Changed += _ => Interlocked.Increment(ref events);
        source.ListInitial(Path.Combine(folder, "a.jpg"));

        for (int i = 0; i < 5; i++)
            File.WriteAllBytes(Path.Combine(folder, $"new_{i}.jpg"), [1, 2, 3]);
        Thread.Sleep(700);

        Assert.AreEqual(0, Volatile.Read(ref events), "Explorer watcher suppresses add-only batches");
    }

    [TestMethod]
    public async Task Explorer_rescan_removes_only_missing_files_in_watched_folder_and_survives_missing_folder()
    {
        var folder = Folder("e", "a.jpg", "b.jpg", "keep.xyz");
        using var source = new ExplorerSource(launchedExternally: false);
        source.ListInitial(Path.Combine(folder, "a.jpg"));
        var watcher = source.Watcher!;
        Assert.IsNotNull(watcher);

        File.Delete(Path.Combine(folder, "b.jpg"));
        var rescan = new WatcherSourceChange(watcher, Rescan);
        var batch = await source.ResolveChangeAsync(rescan, keepName: "keep.xyz");

        Assert.IsNotNull(batch);
        Assert.IsTrue(batch.IsRemoved(Path.Combine(folder, "b.jpg")), "deleted file in watched folder removed");
        Assert.IsFalse(batch.IsRemoved(Path.Combine(folder, "a.jpg")), "existing file kept");
        Assert.IsFalse(batch.IsRemoved(Path.Combine(folder, "keep.xyz")), "unsupported existing file kept");
        Assert.IsFalse(batch.IsRemoved(@"C:\other_search_folder\missing.jpg"),
            "files from other directories in a search result are untouched");

        // Dropped share / deleted folder: rescan returns null instead of emptying the list.
        var goneDir = Folder("gone", "x.jpg");
        using var goneSource = new ExplorerSource(launchedExternally: false);
        goneSource.ListInitial(Path.Combine(goneDir, "x.jpg"));
        var goneWatcher = goneSource.Watcher!;
        Assert.IsNotNull(goneWatcher);
        goneWatcher.Dispose(); // release OS handle on Windows so Directory.Delete succeeds while _watcher ref matches
        Directory.Delete(goneDir, recursive: true);

        var droppedBatch = await goneSource.ResolveChangeAsync(
            new WatcherSourceChange(goneWatcher, Rescan),
            keepName: "x.jpg");
        Assert.IsNull(droppedBatch, "unreachable folder leaves the list untouched");

        // Access-denied folder: rescan returns null instead of emptying the list.
        var deniedDir = Folder("denied", "x.jpg");
        using var deniedSource = new ExplorerSource(launchedExternally: false);
        deniedSource.ListInitial(Path.Combine(deniedDir, "x.jpg"));
        var deniedWatcher = deniedSource.Watcher!;
        Assert.IsNotNull(deniedWatcher);
        using (DenyListDirectory(deniedDir))
        {
            var deniedBatch = await deniedSource.ResolveChangeAsync(
                new WatcherSourceChange(deniedWatcher, Rescan),
                keepName: "x.jpg");
            Assert.IsNull(deniedBatch, "access-denied folder leaves the list untouched");
        }
    }

    // --- Controller invariants via FakePhotoSource ---

    // Lists the opened photo's folder, as Explorer mode does without an Explorer window.
    private static SourceListing WholeFolder(string path) =>
        new(FileDiscovery.DiscoverFiles(path, flyLaunchedExternally: false), 0);

    private sealed record FakeChange(ListChangeBatch Batch) : SourceChange;

    private sealed class FakePhotoSource : IPhotoSource
    {
        public PhotoSourceCapabilities Capabilities { get; init; } =
            PhotoSourceCapabilities.MultiItem | PhotoSourceCapabilities.BackgroundCaching | PhotoSourceCapabilities.AllowModify;
        public bool CanSwitchSibling { get; set; }
        public Func<string, SourceListing>? OnListInitial { get; init; }
        public int DisposeCount;

        public event Action<SourceChange>? Changed;

        public SourceListing ListInitial(string selectedPath) =>
            OnListInitial?.Invoke(selectedPath) ?? new SourceListing(new[] { selectedPath }, 0);

        public Task<ListChangeBatch?> ResolveChangeAsync(SourceChange change, string? keepName) =>
            Task.FromResult(change is FakeChange f ? f.Batch : null);

        public ListChangeBatch OnItemRenamed(string oldPath, string newPath) =>
            ListChangeBatch.Rename(oldPath, newPath);

        public Task<SiblingSwitch?> SwitchSiblingAsync(NavDirection direction) =>
            Task.FromResult<SiblingSwitch?>(null);

        public void Emit(ListChangeBatch batch) => Changed?.Invoke(new FakeChange(batch));

        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }

    [TestMethod]
    public void CtrlPageDown_in_explorer_mode_still_raises_UserNavigated()
    {
        using var h = new DisplayHarness(photos: 3, source: ListSource.Explorer);
        h.Open();
        int navigated = 0;
        h.Controller.UserNavigated += () => navigated++;

        string? result = "unset";
        h.Run(async () => result = await h.Controller.TryOpenSiblingFolderAsync(NavDirection.Next));

        Assert.IsNull(result);
        Assert.AreEqual(1, navigated, "Ctrl+PageDown pauses slideshow even when sibling switching is unsupported");
        Assert.AreEqual(0, h.Strip.Bounces.Count);
        h.CheckInvariants();
    }

    [TestMethod]
    public void A_source_whose_ListInitial_throws_falls_back_to_the_opened_photo_alone()
    {
        var fake = new FakePhotoSource
        {
            OnListInitial = _ => throw new IOException("simulated failure")
        };
        using var h = new DisplayHarness(photos: 3, photoSource: fake);
        h.Open();

        Assert.AreEqual(1, h.Nav.Keys.Count);
        Assert.AreEqual("img_00000.jpg", h.CurrentName);
        h.Log.Errors.Clear();
        h.CheckInvariants();
    }

    [TestMethod]
    public void Closing_while_ListInitial_is_running_disposes_the_source_after_listing_returns()
    {
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var fake = new FakePhotoSource
        {
            OnListInitial = path =>
            {
                entered.Set();
                release.Wait(5000);
                return new SourceListing(new[] { path }, 0);
            }
        };

        using var h = new DisplayHarness(photos: 2, photoSource: fake);
        Assert.IsTrue(entered.Wait(5000), "startup thread entered ListInitial");

        // Load the first photo first so _firstPhotoLoadedTcs completes (testing the Task.Wait non-throwing branch too).
        var first = h.Controller.LoadFirstPhoto();
        h.RunUntil(() => first.IsCompleted, "first photo loaded", stepCache: false);

        h.Controller.Dispose();
        int disposesAtClose = Volatile.Read(ref fake.DisposeCount);
        release.Set();

        h.RunUntil(() => Volatile.Read(ref fake.DisposeCount) > disposesAtClose,
            "the startup thread to dispose the source again once ListInitial finishes after close", stepCache: false);
    }

    [TestMethod]
    public void Source_without_AllowModify_forbids_delete_and_rename()
    {
        var fake = new FakePhotoSource
        {
            Capabilities = PhotoSourceCapabilities.MultiItem | PhotoSourceCapabilities.BackgroundCaching
        };
        using var h = new DisplayHarness(photos: 3, photoSource: fake);
        h.Open();

        Assert.IsFalse(h.Controller.CanDeleteCurrentPhoto());
        Assert.IsFalse(h.Controller.CanRenameCurrentPhoto());
        h.CheckInvariants();
    }

    [TestMethod]
    public void Source_changes_before_publish_apply_after_publish_and_after_dispose_are_dropped()
    {
        var fake = new FakePhotoSource
        {
            OnListInitial = WholeFolder
        };
        using var h = new DisplayHarness(photos: 3, photoSource: fake);
        // Emit removal before PublishListing completes.
        fake.Emit(ListChangeBatch.Remove(h.PathOf(2)));
        h.Open();
        h.RunUntil(() => h.Nav.Keys.Count == 2, "early source change applied after publish");
        Assert.AreEqual(2, h.Nav.Keys.Count);

        h.Controller.Dispose();
        fake.Emit(ListChangeBatch.Remove(h.PathOf(1)));
        Thread.Sleep(50);
        h.Ui.RunPending();
        Assert.AreEqual(2, h.Nav.Keys.Count, "change after dispose is dropped");
    }

    [TestMethod]
    public void Source_without_BackgroundCaching_skips_prefetch_even_with_multiple_photos()
    {
        var fake = new FakePhotoSource
        {
            Capabilities = PhotoSourceCapabilities.MultiItem | PhotoSourceCapabilities.AllowModify,
            OnListInitial = WholeFolder
        };
        using var h = new DisplayHarness(photos: 3, photoSource: fake);
        h.Open();

        Assert.AreEqual(3, h.Nav.Keys.Count);
        Assert.IsTrue(h.Decoder.All.All(d => d.Path == h.PathOf(0)),
            "neighbors are not prefetched when BackgroundCaching is unset");
        h.CheckInvariants();
    }

    [TestMethod]
    public void Listing_that_spells_opened_photo_differently_updates_kept_photo_and_follows_source_changes()
    {
        // The \\?\ form stands in for a network path: another spelling Windows resolves to the same files.
        var fake = new FakePhotoSource
        {
            OnListInitial = path =>
                new SourceListing(WholeFolder(path).Files.Select(f => @"\\?\" + f).ToArray(), 0)
        };
        using var h = new DisplayHarness(photos: 2, openAt: 0, photoSource: fake);
        var launchPath = h.PathOf(0);
        var listed = @"\\?\" + launchPath;
        var renamed = Path.Combine(Path.GetDirectoryName(listed)!, "img_renamed.jpg");
        h.Open();

        Assert.AreEqual(listed, h.Current.FilePath, "kept photo adopts the source's listed path");
        CollectionAssert.Contains(h.Canvas.Renames.ToArray(), (launchPath, listed),
            "canvas view state migrates to the listed path");

        // Live rename and delete keyed by the listed path now match the opened photo.
        fake.Emit(ListChangeBatch.Rename(listed, renamed));
        h.RunUntil(() => h.CurrentName == "img_renamed.jpg", "rename followed");
        Assert.AreEqual(renamed, h.Current.FilePath);

        fake.Emit(ListChangeBatch.Remove(renamed));
        h.RunUntil(() => h.CurrentName == "img_00001.jpg", "delete followed");
        Assert.AreEqual(1, h.Nav.Keys.Count);
        h.CheckInvariants();
    }

    [TestMethod]
    [DataRow(true, DisplayName = "the other file exists")]
    [DataRow(false, DisplayName = "the other file can't be opened")]
    public void Delete_and_rename_never_target_a_same_named_file_in_another_folder(bool otherExists)
    {
        var otherFolder = Folder("other", "a.jpg");
        var other = Path.Combine(otherFolder, "img_00000.jpg");
        if (otherExists) File.WriteAllBytes(other, [1]);
        var fake = new FakePhotoSource
        {
            OnListInitial = path =>
            {
                var (files, position) =
                    FileDiscovery.PlaceSelectedFile(path, new[] { Path.Combine(otherFolder, "a.jpg"), other });
                return new SourceListing(files, position);
            }
        };
        using var h = new DisplayHarness(photos: 1, photoSource: fake);
        var targets = new List<string>();
        h.Controller.DeleteFile = path =>
        {
            targets.Add(path);
            return Task.FromResult(new DeleteResult(false, false));
        };
        h.Controller.RenameFile = (path, _) =>
        {
            targets.Add(path);
            return Task.FromResult(new RenameResult(false));
        };
        h.Open();

        h.Run(() => h.Controller.DeleteCurrentPhoto(h.Controller.CurrentPhotoKey));
        h.Run(() => h.Controller.RenameCurrentPhoto("new.jpg"));

        CollectionAssert.AreEqual(new[] { h.PathOf(0), h.PathOf(0) }, targets);
        Assert.AreEqual(h.PathOf(0), h.Current.FilePath);
        h.CheckInvariants();
    }
}
