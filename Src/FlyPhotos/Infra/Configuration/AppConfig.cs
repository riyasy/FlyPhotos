using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using FlyPhotos.Services;

namespace FlyPhotos.Infra.Configuration;

public class SettingsWrapper
{
    [System.Text.Json.Serialization.JsonPropertyName("Settings")]
    public AppSettings Settings { get; init; }
}


public static class AppConfig
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
    private static readonly Lock WriteLock = new();
    private static readonly Timer SaveTimer = new(_ => Flush());

    private static string _userSettingsPath;
    private static bool _pendingSave; // a change is not on disk yet
    private static bool _canSave; // false until Initialize, or when the existing file could not be read or backed up

    // The save timer reads this on its own thread: replace its collections whole, never change them in place.
    public static AppSettings Settings { get; internal set; } // tests set their own
    public static AppVolatileState Volatile { get; } = new();

    // Loads user settings on startup. Falls back to AppSettings defaults if the file is
    // absent or damaged — no separate appsettings.json needed since all defaults live in the class.
    public static void Initialize() =>
        Initialize(Path.Combine(PathResolver.GetUserSettingsFolder(), "usersettings.json"));

    internal static void Initialize(string path) // tests pass their own
    {
        lock (WriteLock)
        {
            Interlocked.Exchange(ref _pendingSave, false);
            _userSettingsPath = path;
            _canSave = true;
            Settings = new AppSettings();
            if (!File.Exists(path)) return;
            try
            {
                Settings = Read(path);
            }
            catch (JsonException ex)
            {
                Logger.Error(ex, "The user settings file is damaged; using defaults");
                _canSave = KeepDamagedFile(path);
            }
            catch (Exception ex)
            {
                // The file may be fine, only locked: never write over it.
                Logger.Error(ex, "Could not read the user settings; using defaults, and not saving in this session");
                _canSave = false;
            }
        }
    }

    // Saves shortly after the last change: a slider calls this for every step.
    public static void SaveSoon()
    {
        Interlocked.Exchange(ref _pendingSave, true);
        SaveTimer.Change(300, Timeout.Infinite);
    }

    public static void Save()
    {
        Interlocked.Exchange(ref _pendingSave, true);
        Flush();
    }

    // Writes a change that is not on disk yet; does nothing when there is none.
    public static void Flush()
    {
        lock (WriteLock)
        {
            // Cleared before writing, so a change that arrives meanwhile is saved again.
            if (!Interlocked.Exchange(ref _pendingSave, false)) return;
            // A secondary instance holds the settings as they were when it started: saving would undo the primary's changes.
            if (!_canSave || Volatile.IsSecondaryInstance) return;
            if (!TryWrite()) Interlocked.Exchange(ref _pendingSave, true); // the next change or the flush on close tries again
        }
    }

    // Replaces the file whole, so it is never half written.
    private static bool TryWrite()
    {
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(
                new SettingsWrapper { Settings = Settings },
                JsonSourceGenerationContext.Default.SettingsWrapper);
            var temp = _userSettingsPath + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(json);
                stream.Flush(flushToDisk: true); // a power loss must not leave an empty file
            }
            File.Move(temp, _userSettingsPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to save settings");
            return false;
        }
    }

    // Retries for a moment: a backup tool or antivirus may hold the file.
    private static AppSettings Read(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Delete: another instance may replace the file meanwhile. Not Write: it could be half written.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return JsonSerializer.Deserialize(reader.ReadToEnd(), JsonSourceGenerationContext.Default.SettingsWrapper)?.Settings
                       ?? throw new JsonException("There are no settings in the file");
            }
            catch (Exception ex) when (attempt < 4 && ex is (IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(50);
            }
        }
    }

    // False when the copy failed: the damaged file is then the only one left, so it must not be overwritten.
    private static bool KeepDamagedFile(string path)
    {
        try
        {
            File.Copy(path, Path.ChangeExtension(path, ".bad.json"), overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Could not keep the damaged settings file; not saving in this session");
            return false;
        }
    }
}
