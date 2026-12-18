using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.Activation;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Infra.Localization;
using FlyPhotos.Services;
using FlyPhotos.UI.Views;
using Microsoft.Windows.AppLifecycle;
using NLog;
using WinUIEx;
using LaunchActivatedEventArgs = Microsoft.UI.Xaml.LaunchActivatedEventArgs;

namespace FlyPhotos;

/// <summary>
///     Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    // The file Fly was opened with (the command line, or the file activation when packaged); empty: show InitWindow.
    private string _selectedFilePath;
    // The instance mutex (HandleInstanceManagement). Kept in a static so it lives as long as the app: a later launch
    // that finds it taken is a secondary instance, or kills this one in single-instance mode.
    private static Mutex _mutex;
    // The viewer window.
    private PhotoDisplayWindow _photoDisplayWindow;

    /// <summary>
    ///     Bundled Segoe Fluent Icons font, loaded from the app package path (the "FluentIcons"
    ///     resource in App.xaml). Use for code-behind FontIcons so they render identically on
    ///     Windows 10/11 and in both packaged and unpackaged builds, independent of any
    ///     system-installed font.
    /// </summary>
    public static Microsoft.UI.Xaml.Media.FontFamily FluentIconFont =>
        (Microsoft.UI.Xaml.Media.FontFamily)Current.Resources["FluentIcons"];

    /// <summary>
    ///     Initializes the singleton application object.  This is the first line of authored code
    ///     executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        GlobalDiagnosticsContext.Set("LogPath", PathResolver.GetLogFolderPath());

        // A fire-and-forget task (`_ = SomeAsync()`) that faults is otherwise dropped without a trace. Fires when
        // the GC finalizes the task, so the entry may come a while after the failure.
        TaskScheduler.UnobservedTaskException += (_, e) => Logger.Error(e.Exception, "Unobserved task exception");

        // Must call Initialize before reading AllowMultiInstance setting.
        AppConfig.Initialize();

        // Sample the launching Explorer window before we create any window of our own. File discovery
        // needs it on a background thread later, by which point our own window may be foreground.
        AppConfig.Volatile.LaunchForegroundWindow = Win32Methods.GetForegroundWindow();

        HandleInstanceManagement();

        var appliedLanguage = Localizer.ApplyLanguage(AppConfig.Settings.Language);
        if (appliedLanguage != AppConfig.Settings.Language)
        {
            AppConfig.Settings.Language = appliedLanguage;
            AppConfig.Save();
        }

        InitializeComponent();

        // An exception escaping a UI-thread handler ends the app with no trace in the log; record it first.
        UnhandledException += (_, e) =>
        {
            Logger.Fatal(e.Exception, $"Unhandled exception (HRESULT 0x{e.Exception?.HResult:X8}): {e.Message}");
            LogManager.Flush();
        };
    }

    /// <summary>
    ///     Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _selectedFilePath = PathResolver.IsPackagedApp ? 
            GetFilePathFromArgsPackaged(AppInstance.GetCurrent().GetActivatedEventArgs().Data as IFileActivatedEventArgs) : 
            GetFilePathFromCommandLine();

        if (string.IsNullOrEmpty(_selectedFilePath))
        {
            var initWindow = new InitWindow();
            initWindow.SetWindowSize(600, 600);
            initWindow.CenterOnScreen();
            initWindow.Activate();
            initWindow.Closed += delegate
            {
                if (File.Exists(initWindow.SelectedFile))
                    LaunchPhotoDisplayWindow(initWindow.SelectedFile, false);
            };
        }
        else
        {
            LaunchPhotoDisplayWindow(_selectedFilePath, true);
        }
    }

    private void LaunchPhotoDisplayWindow(string selectedFilePath, bool extLaunch)
    {
        _photoDisplayWindow = new PhotoDisplayWindow(selectedFilePath, extLaunch);
        _photoDisplayWindow.ActivateForStartup();
    }

    /// <summary>
    ///     Handles single/multi-instance startup logic.
    ///     When AllowMultiInstance is false (default): kills any existing FlyPhotos processes (original behavior).
    ///     When AllowMultiInstance is true: the first instance acquires the mutex and is the full-featured primary.
    ///     Subsequent instances become secondary — they launch with restricted mode (no folder scan, no Settings, no Delete).
    /// </summary>
    private void HandleInstanceManagement()
    {
        const string appName = "FlyPhotosFlyPhotosWinUI";
        _mutex = new Mutex(true, appName, out var createdNew);

        if (AppConfig.Settings.AllowMultiInstance)
        {
            // Multi-instance mode: first instance is primary, others are secondary.
            AppConfig.Volatile.IsSecondaryInstance = !createdNew;
        }
        else
        {
            // Single-instance mode (default): kill any other running instances.
            if (!createdNew)
            {
	                // If a Fly launches a packaged instance of Fly and if the child kills the parent too quickly,
	                // the launch broker may consider the launch "Failed" and kill the child itself. 
	                // Instead, we delay the kill by 0.5 second so that Windows considers the launch "Successful" first.
                // In unpackaged mode, we can kill other instances immediately since there's no launch broker to worry about.
                if (PathResolver.IsPackagedApp)
                    Task.Run(async () => { await Task.Delay(500); KillOtherFlys(); });
                else
                    KillOtherFlys();
            }

            AppConfig.Volatile.IsSecondaryInstance = false;
        }
    }

    private static void KillOtherFlys()
    {
        var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(current.ProcessName))
            if (process.Id != current.Id)
                try { process.Kill(); }
                catch (Exception ex) { Logger.Warn(ex, "Failed to kill previous instance {0}", process.Id); }
    }

    private static string GetFilePathFromCommandLine() => 
        Environment.GetCommandLineArgs().Skip(1).FirstOrDefault();

    private static string GetFilePathFromArgsPackaged(IFileActivatedEventArgs fileArgs)
    {
        if (fileArgs == null || fileArgs.Files.Count <= 0)
            return string.Empty;
        else
            return fileArgs.Files[0].Path;
    }
}