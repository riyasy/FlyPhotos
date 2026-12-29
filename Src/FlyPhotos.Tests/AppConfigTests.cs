using System.Text;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;

namespace FlyPhotos.Tests;

/// <summary>Loading and saving usersettings.json: nothing the user set may be lost, whatever happens to the file.</summary>
[TestClass]
public sealed class AppConfigTests
{
    private const string Valid = """{ "Settings": { "FadeIntensity": 77, "Language": "de-DE" } }""";
    private const string Truncated = """{ "Settings": { "FadeInt""";

    private readonly string _dir = Directory.CreateTempSubdirectory("fly_cfg_").FullName;
    private string SettingsFile => Path.Combine(_dir, "usersettings.json");
    private string BadFile => Path.Combine(_dir, "usersettings.bad.json");

    [TestCleanup]
    public void Cleanup()
    {
        AppConfig.Flush(); // a save still waiting for its timer would write into the deleted folder
        AppConfig.Volatile.IsSecondaryInstance = false;
        AppConfig.Settings = new AppSettings();
        Directory.Delete(_dir, recursive: true);
    }

    private void Load(string content)
    {
        File.WriteAllText(SettingsFile, content);
        AppConfig.Initialize(SettingsFile);
    }

    private AppSettings Reload()
    {
        AppConfig.Initialize(SettingsFile);
        return AppConfig.Settings;
    }

    // What App does at startup: the defaults have no concrete language yet, so it always saves one.
    private static void SaveStartupLanguage()
    {
        AppConfig.Settings.Language = "en-US";
        AppConfig.Save();
    }

    // Holds the file as another program does: nobody may write or replace it, or (FileShare.None) even read it.
    private FileStream Hold(FileShare share) => new(SettingsFile, FileMode.Open, FileAccess.Read, share);

    [TestMethod]
    public void First_launch_uses_defaults_and_the_first_save_creates_the_file()
    {
        AppConfig.Initialize(SettingsFile);
        Assert.AreEqual(new AppSettings().FadeIntensity, AppConfig.Settings.FadeIntensity);
        AppConfig.Flush();
        Assert.IsFalse(File.Exists(SettingsFile), "nothing changed, so nothing is written");

        SaveStartupLanguage();
        Assert.AreEqual("en-US", Reload().Language);
        Assert.IsFalse(File.Exists(BadFile));
    }

    [TestMethod]
    [DataRow(Truncated)]
    [DataRow("")]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("""{ "Settings": null }""")]
    [DataRow("""{ "Settings": { "Theme": "NoSuchTheme" } }""")]
    public void A_damaged_file_is_kept_and_defaults_are_used(string content)
    {
        Load(content);
        Assert.AreEqual(new AppSettings().FadeIntensity, AppConfig.Settings.FadeIntensity);

        SaveStartupLanguage();
        Assert.AreEqual(content, File.ReadAllText(BadFile), "the damaged file is still there to repair");
        Assert.AreEqual("en-US", Reload().Language, "the settings work again");
        Assert.AreEqual(content, File.ReadAllText(BadFile), "the next launch leaves the backup alone");
    }

    [TestMethod]
    public void A_damaged_file_is_not_overwritten_when_it_cannot_be_backed_up()
    {
        Directory.CreateDirectory(BadFile); // the copy fails
        Load(Truncated);
        SaveStartupLanguage();
        Assert.AreEqual(Truncated, File.ReadAllText(SettingsFile));
    }

    [TestMethod]
    public void A_file_locked_at_startup_is_never_overwritten()
    {
        File.WriteAllText(SettingsFile, Valid);
        using (Hold(FileShare.None)) AppConfig.Initialize(SettingsFile);

        SaveStartupLanguage();
        Assert.AreEqual(Valid, File.ReadAllText(SettingsFile));
        Assert.IsFalse(File.Exists(BadFile), "a locked file is not a damaged one");
    }

    [TestMethod]
    public void A_file_locked_only_for_a_moment_is_read()
    {
        File.WriteAllText(SettingsFile, Valid);
        var hold = Hold(FileShare.None);
        var release = Task.Run(() => { Thread.Sleep(70); hold.Dispose(); });
        AppConfig.Initialize(SettingsFile);
        release.Wait();
        Assert.AreEqual(77, AppConfig.Settings.FadeIntensity);
    }

    [TestMethod]
    public void A_file_another_program_is_writing_is_not_taken_for_a_damaged_one()
    {
        File.WriteAllText(SettingsFile, Valid);
        using (var writer = new FileStream(SettingsFile, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            writer.Write(Encoding.UTF8.GetBytes(Truncated));
            writer.Flush();
            AppConfig.Initialize(SettingsFile);
        }
        Assert.IsFalse(File.Exists(BadFile));
    }

    [TestMethod]
    public void Utf16_and_a_byte_order_mark_are_read()
    {
        foreach (var encoding in new Encoding[] { Encoding.Unicode, new UTF8Encoding(true) })
        {
            File.WriteAllText(SettingsFile, Valid, encoding);
            Assert.AreEqual(77, Reload().FadeIntensity, encoding.WebName);
        }
        Assert.IsFalse(File.Exists(BadFile));
    }

    [TestMethod]
    public void Many_quick_changes_end_as_one_save_of_the_last_value()
    {
        Load(Valid);
        for (var i = 1; i <= 200; i++)
        {
            AppConfig.Settings.FadeIntensity = i;
            AppConfig.SaveSoon();
        }
        Assert.AreEqual(Valid, File.ReadAllText(SettingsFile), "not written on every step");

        Assert.IsTrue(SpinWait.SpinUntil(() => new FileInfo(SettingsFile).Length != Valid.Length, 5000),
            "the timer saves by itself"); // reading the file here could block the save
        Assert.AreEqual(200, Reload().FadeIntensity);
        CollectionAssert.AreEqual(new[] { SettingsFile }, Directory.GetFiles(_dir));
    }

    [TestMethod]
    public void Flush_saves_a_waiting_change_at_once_and_only_once()
    {
        Load(Valid);
        AppConfig.Settings.FadeIntensity = 5;
        AppConfig.SaveSoon();
        AppConfig.Flush();
        StringAssert.Contains(File.ReadAllText(SettingsFile), "\"FadeIntensity\": 5,");

        File.WriteAllText(SettingsFile, Valid);
        AppConfig.Flush();
        Assert.AreEqual(Valid, File.ReadAllText(SettingsFile), "nothing is waiting any more");
    }

    [TestMethod]
    public void A_failed_save_keeps_the_old_file_and_Flush_tries_again()
    {
        Load(Valid);
        AppConfig.Settings.FadeIntensity = 5;
        using (Hold(FileShare.Read))
        {
            AppConfig.Save();
            Assert.AreEqual(Valid, File.ReadAllText(SettingsFile));
        }
        AppConfig.Flush();
        Assert.AreEqual(5, Reload().FadeIntensity);
    }

    [TestMethod]
    public void A_leftover_temp_file_does_not_get_in_the_way()
    {
        File.WriteAllText(SettingsFile + ".tmp", new string('x', 10_000)); // killed in the middle of a save
        Load(Valid);
        AppConfig.Settings.FadeIntensity = 5;
        AppConfig.Save();
        Assert.AreEqual(5, Reload().FadeIntensity);
        CollectionAssert.AreEqual(new[] { SettingsFile }, Directory.GetFiles(_dir));
    }

    [TestMethod]
    public void A_secondary_instance_never_writes()
    {
        Load(Valid);
        AppConfig.Volatile.IsSecondaryInstance = true;
        var savedByPrimary = Valid.Replace("77", "55");
        File.WriteAllText(SettingsFile, savedByPrimary);

        AppConfig.Settings.WindowState = "1|2|3|4|False|x";
        AppConfig.Save();
        AppConfig.SaveSoon();
        AppConfig.Flush();
        Assert.AreEqual(savedByPrimary, File.ReadAllText(SettingsFile));
    }

    [TestMethod]
    public void Saves_from_several_threads_never_break_the_file_or_lose_the_last_value()
    {
        Load(Valid);
        Parallel.For(0, 200, i =>
        {
            AppConfig.Settings.FadeIntensity = i;
            switch (i % 3)
            {
                case 0: AppConfig.Save(); break;
                case 1: AppConfig.SaveSoon(); break;
                default: AppConfig.Flush(); break;
            }
        });
        AppConfig.Settings.FadeIntensity = 1234;
        AppConfig.SaveSoon();
        AppConfig.Flush();
        Assert.AreEqual(1234, Reload().FadeIntensity);
        CollectionAssert.AreEqual(new[] { SettingsFile }, Directory.GetFiles(_dir));
    }

    [TestMethod]
    public void The_raw_order_and_key_bindings_survive_a_save()
    {
        Load(Valid);
        RawDecoder[] order = [RawDecoder.WIC, RawDecoder.LibRaw, RawDecoder.Rawler];
        AppConfig.Settings.RawDecoderOrder = order;
        AppConfig.Settings.KeyBindings = new Dictionary<string, List<string>> { ["NextPhoto"] = ["N", "Ctrl+Right"], ["PrevPhoto"] = [] };
        AppConfig.Save();

        var loaded = Reload();
        CollectionAssert.AreEqual(order, loaded.RawDecoderOrder);
        CollectionAssert.AreEqual(new[] { "N", "Ctrl+Right" }, loaded.KeyBindings["NextPhoto"]);
        Assert.AreEqual(0, loaded.KeyBindings["PrevPhoto"].Count);
    }
}
