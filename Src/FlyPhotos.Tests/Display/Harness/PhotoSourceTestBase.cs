using System.Security.AccessControl;
using System.Security.Principal;
using FlyPhotos.Display.Sources;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;

namespace FlyPhotos.Tests.Display.Harness;

/// <summary>Real temp folders and default settings for testing an <see cref="IPhotoSource"/> on its own.</summary>
public abstract class PhotoSourceTestBase
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FlyPhotoSource_" + Guid.NewGuid().ToString("N"));

    [TestInitialize]
    public void SetupSource()
    {
        AppConfig.Settings = new AppSettings();
        AppConfig.Volatile.IsSecondaryInstance = false;
    }

    [TestCleanup]
    public void CleanupSource()
    {
        AppConfig.Volatile.IsSecondaryInstance = false;
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A folder under the test's root, with empty files in it.</summary>
    protected string Folder(string name, params string[] files)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        foreach (var file in files) File.WriteAllBytes(Path.Combine(folder, file), []);
        return folder;
    }

    /// <summary>The source's current watcher, caught from the batch it reports for <paramref name="change"/>.</summary>
    internal static FolderWatcher WatcherOf(IPhotoSource source, Action change)
    {
        var got = new TaskCompletionSource<FolderWatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Changed += c =>
        {
            if (c is WatcherSourceChange w) got.TrySetResult(w.Watcher);
        };
        change();
        Assert.IsTrue(got.Task.Wait(5000), "the watcher reported the change");
        return got.Task.Result;
    }

    /// <summary>Denies directory listing for the current user until disposed.</summary>
    protected static IDisposable DenyListDirectory(string folder)
    {
        var info = new DirectoryInfo(folder);
        var identity = WindowsIdentity.GetCurrent().User!;
        var rule = new FileSystemAccessRule(identity, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = info.GetAccessControl();
        security.AddAccessRule(rule);
        info.SetAccessControl(security);
        return new RestoreAcl(info, rule);
    }

    private sealed class RestoreAcl(DirectoryInfo info, FileSystemAccessRule rule) : IDisposable
    {
        public void Dispose()
        {
            var security = info.GetAccessControl();
            security.RemoveAccessRule(rule);
            info.SetAccessControl(security);
        }
    }

    /// <summary>What a watcher reports after losing events.</summary>
    internal static readonly FolderChanges Rescan = new([], [], [], Rescan: true);
}
