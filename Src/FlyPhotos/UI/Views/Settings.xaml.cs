#nullable enable
using FlyPhotos.Core;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Localization;
using FlyPhotos.Infra.Utils;
using FlyPhotos.Services;
using FlyPhotos.Services.ExternalAppListing;
using FlyPhotos.UI.Behaviors;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.System;
using Microsoft.UI.Composition;
using WinUIEx;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace FlyPhotos.UI.Views;

/// <summary>
/// An empty window that can be used on its own or navigated to within a Frame.
/// </summary>
internal sealed partial class Settings
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
    // Allow for the icon column and horizontal spacing in WinUI's left-pane item template.
    private const double NavigationPaneItemChromeWidth = 80;

    public event Action<Setting>? SettingChanged;

    /// <summary>Set by the owner so the RAW handlers can tell whether the on-screen photo is RAW.</summary>
    public Func<bool>? IsCurrentPhotoRaw { get; set; }

    private readonly List<LanguageInfo> _supportedLanguages = [];
    // Window-local copy for PriorityListView so drag-reorder never mutates AppConfig.Settings.RawDecoderOrder in place.
    private readonly ObservableCollection<RawDecoder> _rawDecoderOrder = [.. AppConfig.Settings.RawDecoderOrder];

    private readonly WindowAppearanceManager _windAppearanceManager;
    private FrameworkElement _activeSettingsPage;

    /// <summary>Which swatch opened the shared <c>ColorPickerFlyout</c>.</summary>
    private bool _pickingWindowBackgroundColor;

    private bool _heartBeatStarted;
    private Visual? _heartVisual;
    private SizeChangedEventHandler? _heartSizeChangedHandler;

    private readonly DispatcherTimer _longPressTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private Button? _longPressButton;
    // Set when a long press revealed the clear X, so the Click raised on release doesn't open the picker.
    private bool _suppressShortcutClick;
    private bool _isClosed;

    // The values behind each combo box, in the order of its items in Settings.xaml.
    private static readonly ElementTheme[] ThemeOrder = [ElementTheme.Default, ElementTheme.Dark, ElementTheme.Light];
    private static readonly WindowBackdropType[] BackdropOrder =
    [
        WindowBackdropType.Transparent, WindowBackdropType.Frozen, WindowBackdropType.Acrylic, WindowBackdropType.AcrylicThin,
        WindowBackdropType.Mica, WindowBackdropType.MicaAlt, WindowBackdropType.None, WindowBackdropType.Custom
    ];
    private static readonly WindowLaunchMode[] WindowLaunchModeOrder =
        [WindowLaunchMode.Maximized, WindowLaunchMode.FullScreen, WindowLaunchMode.LastWindowState];
    private static readonly ImageInterpolation[] ImageScalingOrder =
        [ImageInterpolation.NearestNeighbor, ImageInterpolation.Linear, ImageInterpolation.Anisotropic, ImageInterpolation.HighQualityCubic];
    private static readonly PanZoomBehaviourOnNavigation[] PanZoomOrder =
        [PanZoomBehaviourOnNavigation.Reset, PanZoomBehaviourOnNavigation.RememberPerPhoto, PanZoomBehaviourOnNavigation.RetainFromLastPhoto];
    private static readonly ListSource[] ListSourceOrder = [ListSource.Explorer, ListSource.Folder];
    private static readonly FolderSortBy[] FolderSortByOrder =
        [FolderSortBy.Name, FolderSortBy.DateModified, FolderSortBy.DateCreated, FolderSortBy.Size];
    private static readonly bool[] FolderSortDescendingOrder = [false, true];
    private static readonly MouseFwdBackBehavior[] MouseFwdBackOrder = [MouseFwdBackBehavior.Navigate, MouseFwdBackBehavior.StepZoom];
    private static readonly ClickOutsideBehavior[] ClickOutsideOrder =
        [ClickOutsideBehavior.RestoreWindow, ClickOutsideBehavior.CloseApp, ClickOutsideBehavior.Nothing];

    internal Settings()
    {
        InitializeComponent();

        RtlLayoutBehavior.ApplyFlowDirection((FrameworkElement)Content, AppConfig.Settings.Language);

        KeyboardNavigationItem.Content = L.Get("SettingsPivotItemKeyboard/Header");
        MouseNavigationItem.Content = L.Get("SettingsPivotItemMouse/Header");
        SlideshowNavigationItem.Content = L.Get("TextBlockSlideshow/Text");
        CachingNavigationItem.Content = L.Get("TextBlockCaching/Text");
        CodecsNavigationItem.Content = L.Get("SettingsPivotItemCodecs/Header");
        AdvancedNavigationItem.Content = L.Get("TextBlockAdvanced/Text");
        AboutNavigationItem.Content = L.Get("SettingsPivotItemAbout/Header");
        DonateButtonText.Text = L.Get("DonateButton/Content");
        _activeSettingsPage = AppearancePage;
        SettingsNavigation.SelectedItem = AppearanceNavigationItem;
        SettingsNavigation.SelectionChanged += SettingsNavigation_SelectionChanged;

        var settingsTitle = L.Get("SettingsPage/Title");
        Title = settingsTitle.Replace("FlyPhotos - ", string.Empty);
        SettingsTitleText.Text = settingsTitle;

        _windAppearanceManager = new WindowAppearanceManager(this, WindowBackdropType.Acrylic);
        _windAppearanceManager.SetupTransparentTitleBar(SettingsTitleBar);

        SettingsCardVersion.Description = 
            string.Format(L.Get("SettingsCardVersion/Description"), Constants.AppVersion);

        Util.SetWindowIcon(this);

        MainLayout.Loaded += Settings_Loaded;

        // Long press on an assigned external-app slot reveals its red clear X. Button marks
        // pointer events handled internally, so subscribe with handledEventsToo.
        foreach (var btn in new[] { BtnShortcut1, BtnShortcut2, BtnShortcut3, BtnShortcut4 })
        {
            btn.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(ShortcutButton_PointerPressed), true);
            btn.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(ShortcutButton_PointerUp), true);
            btn.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(ShortcutButton_PointerUp), true);
        }
        _longPressTimer.Tick += LongPressTimer_Tick;

        DispatcherQueue.EnsureSystemDispatcherQueue();

        Closed += (_, _) =>
        {
            _isClosed = true;
            AppConfig.Flush();
            _longPressTimer.Stop();
            StopHeartBeat();
            _windAppearanceManager.Dispose();
        };

        BindSettings();
        MainLayout.KeyDown += MainLayout_OnKeyDown;

        // Initialize codec list view
        ListViewCodecs.ItemsSource = CodecDiscovery.GetAllCodecs();

        InitializeShortcutsTab();

        PopulateSupportedLanguages();
        ComboLanguage.ItemsSource = _supportedLanguages;
        ComboLanguage.SelectedItem = _supportedLanguages.FirstOrDefault(l => l.LanguageCode == AppConfig.Settings.Language);
        ComboLanguage.SelectionChanged += ComboLanguage_SelectionChanged;

        if (PathResolver.IsPackagedApp)
        {
            SettingsCardDeveloperSupport.Visibility = Visibility.Collapsed;
            BtnCheckVersion.Visibility = Visibility.Collapsed;
        }

        (AppWindow.Presenter as OverlappedPresenter)?.PreferredMinimumWidth = 600;
        (AppWindow.Presenter as OverlappedPresenter)?.PreferredMinimumHeight = 600;
    }

    /// <summary>Sizes and positions the window on the given monitor. Call once, before Activate().</summary>
    public void Initialize(ulong monitorId)
    {
        this.SetWindowSize(900, 768);
        Util.MoveWindowToMonitor(this, monitorId);
        this.CenterOnScreen();
    }

    // One line per setting: its control, the value now, how to store a new one, what the photo window must react to
    // (null: it reads the setting when it needs it), and what follows in this window.
    private void BindSettings()
    {
        var s = AppConfig.Settings;

        // Appearance
        Bind(ComboTheme, ThemeOrder, s.Theme, v => s.Theme = v, Setting.Theme, _windAppearanceManager.SetWindowTheme);
        Bind(ComboBackGround, BackdropOrder, s.WindowBackdrop, v => s.WindowBackdrop = v, Setting.BackDrop,
            v => ExpandWhenOn(SettingsCardWindowBackground, v is WindowBackdropType.Transparent or WindowBackdropType.Custom));
        Bind(SliderTransparentBackgroundIntensity, s.TransparentBackgroundIntensity, v => s.TransparentBackgroundIntensity = v, Setting.BackDropTransparency);
        RectWindowBackground.Fill = new SolidColorBrush(WindowAppearanceManager.CustomColor());
        Bind(ComboWindowLaunchMode, WindowLaunchModeOrder, s.WindowLaunchMode, v => s.WindowLaunchMode = v);
        Bind(ButtonOpenExitZoom, s.OpenExitZoom, v => s.OpenExitZoom = v);
        Bind(ButtonShowFileName, s.ShowFileName, v => s.ShowFileName = v, Setting.FileNameShowHide);
        Bind(ButtonShowImageDimensions, s.ShowImageDimensions, v => s.ShowImageDimensions = v, Setting.ImageDimensionsShowHide);
        Bind(ButtonShowZoomPercent, s.ShowZoomPercent, v => s.ShowZoomPercent = v);
        Bind(ButtonShowEdgeNavArrows, s.ShowEdgeNavArrows, v => s.ShowEdgeNavArrows = v, Setting.EdgeNavArrowsShowHide);
        Bind(ButtonShowThumbnail, s.ShowThumbnails, v => s.ShowThumbnails = v, Setting.ThumbnailShowHide, v => ExpandWhenOn(SettingsCardShowThumbnail, v));
        Bind(ButtonThumbnailAnimation, s.EnableThumbnailAnimation, v => s.EnableThumbnailAnimation = v);
        Bind(SliderThumbnailSize, s.ThumbnailSize, v => s.ThumbnailSize = v, Setting.ThumbnailSizeSize);
        RectThumbnailSelection.Stroke = new SolidColorBrush(ColorConverter.FromHex(s.ThumbnailSelectionColor));
        Bind(ButtonEnableAutoFade, s.AutoFade, v => s.AutoFade = v, Setting.AutoFadeToggle, v => ExpandWhenOn(SettingsCardFadeControls, v));
        Bind(SliderFadeIntensity, s.FadeIntensity, v => s.FadeIntensity = v);
        Bind(ButtonEnableAutoHideMouse, s.AutoHideMouse, v => s.AutoHideMouse = v, Setting.AutoHideMouseToggle);
        Bind(ButtonEnableAutoHideCaptionButtons, s.AutoHideCaptionButtons, v => s.AutoHideCaptionButtons = v, Setting.CaptionButtonsAutoHideToggle);

        // Viewing. The photo list is built when a photo is opened, so its source and order apply from the next one on.
        Bind(SliderImageFitPercentage, s.ImageFitPercentage, v => s.ImageFitPercentage = v);
        Bind(ButtonStretchSmallImages, s.StretchSmallImages, v => s.StretchSmallImages = v);
        Bind(ComboImageScalingQuality, ImageScalingOrder, s.ImageScalingQuality, v => s.ImageScalingQuality = v, Setting.ImageScalingQualityChange, defaultIndex: 1);
        Bind(ComboPanZoomNavBehaviour, PanZoomOrder, s.PanZoomBehaviourOnNavigation, v => s.PanZoomBehaviourOnNavigation = v);
        Bind(ButtonShowCheckeredBackground, s.CheckeredBackground, v => s.CheckeredBackground = v, Setting.CheckeredBackgroundShowHide);
        Bind(ButtonConfirmBeforeDelete, s.ConfirmForDelete, v => s.ConfirmForDelete = v);
        Bind(ComboListSource, ListSourceOrder, s.ListSource, v => s.ListSource = v, afterChange: _ => UpdateFolderSortVisibility());
        Bind(ComboFolderSortBy, FolderSortByOrder, s.FolderSortBy, v => s.FolderSortBy = v);
        Bind(ComboFolderSortOrder, FolderSortDescendingOrder, s.FolderSortDescending, v => s.FolderSortDescending = v);
        UpdateFolderSortVisibility();

        // Mouse
        Bind(SliderFineZoomStep, s.FineZoomStepPercent, v => s.FineZoomStepPercent = v);
        Bind(ComboClickOutside, ClickOutsideOrder, s.ClickOutsideBehavior, v => s.ClickOutsideBehavior = v, afterChange: v =>
        {
            _doubleClickOutsideRow.SetFixedAction(MouseCatalog.DoubleClickOutsideActionKey(v));
            UpdateSizeToImageEnabled();
        });
        UpdateSizeToImageEnabled();
        Bind(ButtonSizeWindowToImageOnRestore, s.SizeWindowToImageOnRestore, v => s.SizeWindowToImageOnRestore = v);
        Bind(ComboMouseFwdBack, MouseFwdBackOrder, s.MouseFwdBackBehavior, v => s.MouseFwdBackBehavior = v);
        Bind(ButtonSwapMouseFwdBack, s.SwapMouseFwdBack, v => s.SwapMouseFwdBack = v);

        // Slideshow
        Bind(SliderSlideshowDelay, s.SlideshowDelaySeconds, v => s.SlideshowDelaySeconds = v, Setting.Slideshow);
        Bind(ToggleSlideshowLoop, s.SlideshowLoop, v => s.SlideshowLoop = v, Setting.Slideshow);
        Bind(ToggleSlideshowAllPages, s.SlideshowAllPages, v => s.SlideshowAllPages = v, Setting.Slideshow);
        Bind(ToggleSlideshowFullScreen, s.SlideshowFullScreen, v => s.SlideshowFullScreen = v, Setting.Slideshow);
        Bind(ToggleSlideshowBlackBackground, s.SlideshowBlackBackground, v => s.SlideshowBlackBackground = v, Setting.Slideshow);
        Bind(ToggleSlideshowFitToScreen, s.SlideshowFitToScreen, v => s.SlideshowFitToScreen = v, Setting.Slideshow);
        Bind(ToggleSlideshowPauseOnFocusLoss, s.SlideshowPauseOnFocusLoss, v => s.SlideshowPauseOnFocusLoss = v, Setting.Slideshow);

        // External apps, caching, advanced
        Bind(ButtonEnableExternalShortcut, s.ShowExternalAppShortcuts, v => s.ShowExternalAppShortcuts = v, Setting.ExtShortcutsShowHide,
            v => ExpandWhenOn(SettingsCardExternalShortcuts, v));
        Bind(ButtonShowCacheStatusExpander, s.ShowCacheStatus, v => s.ShowCacheStatus = v, Setting.CacheStatusShowHide);
        Bind(SliderLowResCacheSize, s.CacheSizeOneSidePreviews, v => s.CacheSizeOneSidePreviews = v, Setting.CacheSizeChange);
        Bind(SliderHighResCacheSize, s.CacheSizeOneSideHqImages, v => s.CacheSizeOneSideHqImages = v, Setting.CacheSizeChange);
        Bind(ButtonDecodeRawData, s.DecodeRawData, v => s.DecodeRawData = v, Setting.RawDecodingChange, _ => NotifyRawDecodeChangeIfViewingRaw(ButtonDecodeRawData));
        _rawDecoderOrder.CollectionChanged += RawDecoderOrder_CollectionChanged;
        Bind(ButtonColorManagement, s.ColorManagement, v => s.ColorManagement = v, Setting.ColorManagementChange, v => ExpandWhenOn(SettingsCardColorManagement, v));
        Bind(ButtonUseMonitorProfile, s.UseMonitorProfile, v => s.UseMonitorProfile = v, Setting.ColorManagementChange);
        Bind(ButtonAllowMultiInstance, s.AllowMultiInstance, v => s.AllowMultiInstance = v);
    }

    // Each Bind sets the control before hooking it, so showing the current value saves nothing.
    private void Bind(ToggleSwitch toggle, bool value, Action<bool> store, Setting? notify = null, Action<bool>? afterChange = null)
    {
        toggle.IsOn = value;
        toggle.Toggled += (_, _) =>
        {
            store(toggle.IsOn);
            afterChange?.Invoke(toggle.IsOn);
            SaveAndNotify(notify);
        };
    }

    private void Bind(Slider slider, int value, Action<int> store, Setting? notify = null)
    {
        slider.Value = value;
        slider.ValueChanged += (_, _) =>
        {
            store((int)slider.Value);
            SaveAndNotify(notify);
        };
    }

    // defaultIndex: the item shown for a value that is not in the list (a hand-edited settings file).
    private void Bind<T>(ComboBox combo, T[] order, T value, Action<T> store, Setting? notify = null, Action<T>? afterChange = null,
        int defaultIndex = 0)
    {
        var index = Array.IndexOf(order, value);
        combo.SelectedIndex = index < 0 ? defaultIndex : index;
        combo.SelectionChanged += (_, _) =>
        {
            var i = combo.SelectedIndex;
            if (i < 0 || i >= order.Length) return;
            var selected = order[i];
            store(selected);
            afterChange?.Invoke(selected);
            SaveAndNotify(notify);
        };
    }

    private void SaveAndNotify(Setting? setting = null)
    {
        AppConfig.SaveSoon();
        if (!_isClosed && setting is { } s) SettingChanged?.Invoke(s);
    }

    private void RawDecoderOrder_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // A ListView reorder raises twice (Remove + Add). Handle only the Add part so the save/notify runs once.
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
        AppConfig.Settings.RawDecoderOrder = [.. _rawDecoderOrder];
        SaveAndNotify(Setting.RawDecodingChange);
        NotifyRawDecodeChangeIfViewingRaw(PriorityListView);
    }

    // Opens the sub-settings a user just unlocked; never closes them.
    private static void ExpandWhenOn(CommunityToolkit.WinUI.Controls.SettingsExpander expander, bool on)
    {
        if (on) expander.IsExpanded = true;
    }

    private void SettingsNavigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem { Tag: string pageName } ||
            SettingsPages.FindName(pageName) is not FrameworkElement page || page == _activeSettingsPage)
            return;

        StopHeartBeat();
        _activeSettingsPage.Visibility = Visibility.Collapsed;
        _activeSettingsPage = page;
        page.Visibility = Visibility.Visible;

        // The developer-support card is collapsed when packaged.
        if (page == AboutPage && !PathResolver.IsPackagedApp)
            StartHeartBeat();
    }

    private void SettingsTitleBar_PaneToggleRequested(Microsoft.UI.Xaml.Controls.TitleBar sender, object args)
    {
        SettingsNavigation.IsPaneOpen = !SettingsNavigation.IsPaneOpen;
    }

    private async void Settings_Loaded(object sender, RoutedEventArgs e)
    {
        SizeNavigationPaneToLabels();

        await SetButtonIconFromAppData(BtnShortcut1, AppConfig.Settings.ExternalApp1);
        await SetButtonIconFromAppData(BtnShortcut2, AppConfig.Settings.ExternalApp2);
        await SetButtonIconFromAppData(BtnShortcut3, AppConfig.Settings.ExternalApp3);
        await SetButtonIconFromAppData(BtnShortcut4, AppConfig.Settings.ExternalApp4);
    }

    private void SizeNavigationPaneToLabels()
    {
        var measureConstraint = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        var paneWidth = SettingsNavigation.OpenPaneLength;
        foreach (var item in SettingsNavigation.MenuItems.Concat(SettingsNavigation.FooterMenuItems).OfType<NavigationViewItem>())
        {
            var label = new TextBlock
            {
                Text = (string)item.Content,
                FontFamily = item.FontFamily,
                FontSize = item.FontSize,
                FontWeight = item.FontWeight,
                FlowDirection = item.FlowDirection
            };
            label.Measure(measureConstraint);
            paneWidth = Math.Max(paneWidth, Math.Ceiling(label.DesiredSize.Width) + NavigationPaneItemChromeWidth);
        }

        SettingsNavigation.OpenPaneLength = paneWidth;
    }

    private async Task SetButtonIconFromAppData(Button btnShortcut, string appShortCut)
    {
        if (_isClosed || string.IsNullOrEmpty(appShortCut)) return;
        var app = await ShellAppProvider.GetAppAsync(appShortCut);
        if (app == null || _isClosed) return;
        
        var bmp = app.Icon;
        btnShortcut.Content = bmp != null
            ? new Image { Source = bmp, Width = 32, Height = 32 }
            : new FontIcon { Glyph = "\uED35", FontSize = 32, FontFamily = App.FluentIconFont }; // Default icon
        
    }

    // Point the shared teaching tip at the control the user just changed and show it, but only when the
    // on-screen photo is a RAW file, so the user learns the change will re-decode the current image
    // shortly. Re-target then reopen so it repositions even if it was already showing (a drag reorder
    // fires CollectionChanged several times).
    private void NotifyRawDecodeChangeIfViewingRaw(FrameworkElement target)
    {
        if (_isClosed || IsCurrentPhotoRaw?.Invoke() != true) return;
        RawDecodeTeachingTip.IsOpen = false;
        RawDecodeTeachingTip.Target = target;
        RawDecodeTeachingTip.IsOpen = true;
    }

    private void UpdateFolderSortVisibility()
    {
        var visibility = AppConfig.Settings.ListSource == ListSource.Folder ? Visibility.Visible : Visibility.Collapsed;
        SettingsCardFolderSortBy.Visibility = visibility;
        SettingsCardFolderSortOrder.Visibility = visibility;
    }

    // Sizing to the image only applies when a click outside restores the window.
    private void UpdateSizeToImageEnabled() =>
        ButtonSizeWindowToImageOnRestore.IsEnabled = AppConfig.Settings.ClickOutsideBehavior == ClickOutsideBehavior.RestoreWindow;

    private async void ButtonClearDiskCache_OnClick(object sender, RoutedEventArgs e)
    {
        ButtonClearDiskCache.IsEnabled = false;
        await DiskCacherWithSqlite.Instance.ClearAllAsync();
        if (!_isClosed) ButtonClearDiskCache.IsEnabled = true;
    }

    private void ButtonOpenLog_OnClick(object sender, RoutedEventArgs e)
    {
        var logFilePath = Path.Combine(PathResolver.GetLogFolderPath(), "FlyPhotos.log");
        if (File.Exists(logFilePath))
            Process.Start("notepad.exe", logFilePath);
    }

    private void MainLayout_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape) Close();
    }

    private bool ShouldEnableTransparencySlider(int index) => index == Array.IndexOf(BackdropOrder, WindowBackdropType.Transparent);

    private bool ShouldEnableBackgroundColor(int index) => index == Array.IndexOf(BackdropOrder, WindowBackdropType.Custom);

    // Only "Previous state" needs explaining.
    private string LaunchModeDescription(int index) => index == Array.IndexOf(WindowLaunchModeOrder, WindowLaunchMode.LastWindowState)
        ? L.Get("SettingsCardWindowLaunchMode/Description") : string.Empty;

    private string ListSourceDescription(int index) =>
        L.Get(index == Array.IndexOf(ListSourceOrder, ListSource.Folder) ? "ListSourceDescription_Folder" : "ListSourceDescription_Explorer");

    private void ColorFlyOutOkButton_Click(object sender, RoutedEventArgs e)
    {
        Windows.UI.Color picked = FlyoutColorPicker.Color;
        var newColor = Windows.UI.Color.FromArgb(255, picked.R, picked.G, picked.B);
        var hex = $"#{picked.R:X2}{picked.G:X2}{picked.B:X2}";
        ColorPickerFlyout.Hide();

        if (_pickingWindowBackgroundColor)
        {
            RectWindowBackground.Fill = new SolidColorBrush(newColor);
            AppConfig.Settings.WindowBackgroundColor = hex;
            // The Custom backdrop reads WindowBackgroundColor on apply, so re-applying it picks up the colour.
            SaveAndNotify(Setting.BackDrop);
        }
        else
        {
            RectThumbnailSelection.Stroke = new SolidColorBrush(newColor);
            AppConfig.Settings.ThumbnailSelectionColor = hex;
            SaveAndNotify(Setting.ThumbnailSelectionColor);
        }
    }

    private void ColorFlyOutCancelButton_Click(object sender, RoutedEventArgs e)
    {
        ColorPickerFlyout.Hide();
    }

    private void RectThumbnailSelection_Tapped(object sender, TappedRoutedEventArgs e)
    {
        _pickingWindowBackgroundColor = false;
        FlyoutColorPicker.Color = ((SolidColorBrush)RectThumbnailSelection.Stroke).Color;
        FlyoutBase.ShowAttachedFlyout(ButtonSetThumbnailSelColor);
    }

    private void RectWindowBackground_Tapped(object sender, TappedRoutedEventArgs e)
    {
        _pickingWindowBackgroundColor = true;
        FlyoutColorPicker.Color = ((SolidColorBrush)RectWindowBackground.Fill).Color;
        FlyoutBase.ShowAttachedFlyout(ButtonSetWindowBackgroundColor);
    }

    private void ShortcutButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Only the last long-pressed slot can be showing its X.
        if (_longPressButton != null) ClearButtonFor(_longPressButton).Visibility = Visibility.Collapsed;
        _suppressShortcutClick = false;
        _longPressButton = (Button)sender;
        _longPressTimer.Start();
    }

    private void ShortcutButton_PointerUp(object sender, PointerRoutedEventArgs e) => _longPressTimer.Stop();

    private void LongPressTimer_Tick(object? sender, object e)
    {
        _longPressTimer.Stop();
        if (_longPressButton == null || string.IsNullOrEmpty(GetShortCutSettingForButton(_longPressButton))) return;
        _suppressShortcutClick = true;
        ClearButtonFor(_longPressButton).Visibility = Visibility.Visible;
    }

    private static Button ClearButtonFor(Button slotButton) => (Button)((Grid)slotButton.Parent).Children[1];

    private void OnClearShortcutClick(object sender, RoutedEventArgs e)
    {
        var clearBtn = (Button)sender;
        clearBtn.Visibility = Visibility.Collapsed;
        var slotButton = (Button)((Grid)clearBtn.Parent).Children[0];
        SetShortCutSettingForButton(slotButton, string.Empty);
        SaveAndNotify();
        slotButton.Content = new FontIcon { Glyph = "", FontFamily = App.FluentIconFont };
    }

    private async void OnShortcutButtonClick(object sender, RoutedEventArgs e)
    {
        if (_suppressShortcutClick)
        {
            _suppressShortcutClick = false;
            return;
        }

        var dialog = new AppSelectionDialog(this)
        {
            XamlRoot = Content.XamlRoot,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            RequestedTheme = ((FrameworkElement)Content).ActualTheme
        };

        await dialog.ShowAsync();

        if (dialog.SelectedApp == null) return;

        var button = (Button)sender;
        SetShortCutSettingForButton(button, dialog.SelectedApp.GetSerializedState());
        SaveAndNotify();

        var bmp = dialog.SelectedApp.Icon;
        button.Content = bmp != null
            ? new Image { Source = bmp, Width = 32, Height = 32 }
            : new FontIcon { Glyph = "\uED35", FontSize = 32, FontFamily = App.FluentIconFont };
    }

    private static string GetShortCutSettingForButton(Button button) => button.Name switch
    {
        "BtnShortcut1" => AppConfig.Settings.ExternalApp1,
        "BtnShortcut2" => AppConfig.Settings.ExternalApp2,
        "BtnShortcut3" => AppConfig.Settings.ExternalApp3,
        "BtnShortcut4" => AppConfig.Settings.ExternalApp4,
        _ => string.Empty
    };

    private static void SetShortCutSettingForButton(Button button, string shortCut)
    {
        switch (button.Name)
        {
            case "BtnShortcut1":
                AppConfig.Settings.ExternalApp1 = shortCut;
                break;
            case "BtnShortcut2":
                AppConfig.Settings.ExternalApp2 = shortCut;
                break;
            case "BtnShortcut3":
                AppConfig.Settings.ExternalApp3 = shortCut;
                break;
            case "BtnShortcut4":
                AppConfig.Settings.ExternalApp4 = shortCut;
                break;
        }
    }

    // ───────────────────────── Shortcuts tab ─────────────────────────
    // Edits are live: each one is persisted to usersettings.json and pushed to the photo window,
    // which rebuilds its routing table. Every string resolves through MRT, in all 20 locales.

    /// <summary>Built once, already carrying whatever the user saved.</summary>
    private readonly List<ShortcutGroup> _allShortcutGroups = ShortcutCatalog.BuildAll();

    /// <summary>The same row instances, flat. Grouping is a layout concern; conflict lookup and
    /// persistence only care about the rows. Never bound to XAML, so the interface type is safe.</summary>
    private IEnumerable<ShortcutRow> AllShortcutRows => _allShortcutGroups.SelectMany(g => g.Rows);

    /// <summary>Reports the click-outside setting; retargeted when that picker changes.</summary>
    private readonly MouseRow _doubleClickOutsideRow = MouseCatalog.BuildDoubleClickOutside();

    private void InitializeShortcutsTab()
    {
        ShortcutGroupsList.ItemsSource = _allShortcutGroups;

        // No field for these: nothing outside the binding reads them, and ItemsSource keeps the
        // rows alive. The exception is the double-click-outside row, which the hand-written
        // click-outside picker retargets.
        MouseRowsListTop.ItemsSource = MouseCatalog.BuildTop();
        MouseRowsListUpper.ItemsSource = MouseCatalog.BuildUpper();
        MouseRowsListLower.ItemsSource = MouseCatalog.BuildLower(_doubleClickOutsideRow);

        ApplyShortcutFilter(string.Empty);
    }

    private void MouseOption_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { Tag: MouseRow row } combo && row.Select(combo.SelectedIndex)) SaveAndNotify();
    }

    /// <summary>Persists whatever the rows now hold and tells the photo window to re-resolve.
    /// Called at the two points a change is complete: the editor closing, and Reset all.</summary>
    private void SaveShortcuts()
    {
        ShortcutCatalog.StoreBindings(AllShortcutRows);
        SaveAndNotify(Setting.KeyBindingsChanged);
    }

    private void ShortcutSearchBox_OnTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) =>
        ApplyShortcutFilter(sender.Text);

    /// <summary>
    /// Hides what does not match rather than rebuilding the bound collection. The cards are a
    /// non-virtualized tree, so refilling it meant WinUI tearing down and re-creating every visible
    /// SettingsCard on each keystroke; toggling a bound Visibility touches only what changed. Each
    /// group decides for itself. Mouse rows are a separate tab and are not searched.
    /// </summary>
    private void ApplyShortcutFilter(string query)
    {
        query = query.Trim();

        var anyShowing = false;
        foreach (var group in _allShortcutGroups) anyShowing |= group.ApplyFilter(query);

        TxtNoShortcutResults.Visibility = anyShowing ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Opens the editor for one command. It mutates the row directly, so there is nothing
    /// to apply here - conflict lookup is by invariant token, never by display text.</summary>
    private async void ShortcutEdit_OnClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ShortcutRow row) return;

        var before = row.Keys.Select(k => k.Chord).ToList();

        var dialog = new ShortcutEditDialog(row,
            chord => ShortcutCatalog.FindOwner(AllShortcutRows, chord))
        {
            XamlRoot = Content.XamlRoot,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            RequestedTheme = ((FrameworkElement)Content).ActualTheme
        };

        await dialog.ShowAsync();

        // Opening the editor and pressing Done should not rewrite usersettings.json or make the
        // photo window re-resolve. Watching this row alone is enough: every edit the dialog can
        // make - add, remove, reset, and the Reassign that also strips a chord off another
        // command - changes this one too.
        if (row.Keys.Select(k => k.Chord).SequenceEqual(before)) return;

        // A Reassign can strip a chord off a second command, so the whole set is saved, not this row.
        SaveShortcuts();
    }

    private async void ButtonResetAllShortcuts_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = L.Get("ShortcutResetAll_Title"),
            Content = L.Get("ShortcutResetAll_Message"),
            PrimaryButtonText = L.Get("ShortcutResetAll_ResetButton"),
            CloseButtonText = L.Get("ShortcutResetAll_CancelButton"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            RequestedTheme = ((FrameworkElement)Content).ActualTheme
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        foreach (var row in AllShortcutRows) row.ResetToDefault();

        SaveShortcuts();
    }

    // ─────────────────────────────────────────────────────────────────────────────

    private async void ButtonThirdPartyLicenses_Click(object sender, RoutedEventArgs e)
    {
        var filePath = Path.Combine(AppContext.BaseDirectory, "ThirdPartyNotices.txt");
        var file = await StorageFile.GetFileFromPathAsync(filePath);
        await Launcher.LaunchFileAsync(file);
    }

    // The Store scheme isn't registered on every Windows (LTSC, Server), so the web page is the fallback.
    // cid is the Partner Center campaign id, so installs from this page can be told apart.
    private static async Task LaunchStoreProductAsync(string productId)
    {
        if (!await Launcher.LaunchUriAsync(new Uri($"ms-windows-store://pdp/?productid={productId}&cid=FlyPhotosAbout")))
            await Launcher.LaunchUriAsync(new Uri($"https://apps.microsoft.com/detail/{productId.ToLowerInvariant()}?cid=FlyPhotosAbout&mode=full"));
    }

    private async void ButtonMicrosoftStore_Click(object sender, RoutedEventArgs e)
    {
        await LaunchStoreProductAsync("9PMSK128V1QT");
    }

    private async void OtherApp_Click(object sender, RoutedEventArgs e)
    {
        await LaunchStoreProductAsync((string)((FrameworkElement)sender).Tag);
    }

    private async void ComboLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ComboLanguage.SelectedValue is not LanguageInfo info || info.LanguageCode == AppConfig.Settings.Language) return;
        AppConfig.Settings.Language = info.LanguageCode;
        SaveAndNotify();
        await ShowMessageDialog(L.Get("ChangeLanguageAlert/Title"), L.Get("ChangeLanguageAlert/Description"));
    }
    private void PopulateSupportedLanguages()
    {
        _supportedLanguages.Clear();
        foreach (var code in Constants.SupportedLanguages)
        {
            try
            {
                var culture = new CultureInfo(code);
                // Use Parent to get the neutral culture name (e.g., "German" instead of "German (Germany)")
                var neutral = culture.Parent.Name is { Length: > 0 } ? culture.Parent : culture;
                var display = neutral.DisplayName;
                var native = neutral.NativeName;
                _supportedLanguages.Add(new LanguageInfo($"{display} [{native}]", native, code));
            }
            catch (CultureNotFoundException)
            {
                Logger.Warn("Invalid culture code: {0}", code);
            }
        }
    }

    private async Task ShowMessageDialog(string title, string content)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            CloseButtonText = L.Get("MessageClose_Ok"),
            XamlRoot = Content.XamlRoot
        };
        await dialog.ShowAsync();
    }

    void StartHeartBeat()
    {
        // Loaded can fire more than once (e.g. the element re-entering the visual tree).
        // Guard so we never stack duplicate SizeChanged handlers or restart the animation.
        if (_heartBeatStarted) return;
        var heartVisual = ElementCompositionPreview.GetElementVisual(HeartIcon);
        if (heartVisual == null) return;
        _heartBeatStarted = true;
        _heartVisual = heartVisual;
        var compositor = heartVisual.Compositor;
        // Scale from the icon's center. ActualWidth/Height can still be 0 here if the
        // icon hasn't been measured yet, which would pivot from the corner; keep the
        // pivot in sync via SizeChanged so it stays centered without any CPU polling.
        UpdateHeartPivot(heartVisual);
        _heartSizeChangedHandler = (_, _) => UpdateHeartPivot(heartVisual);
        HeartIcon.SizeChanged += _heartSizeChangedHandler;
        // Use a single Vector3 animation instead of two Scalar animations
        var scaleAnimation = compositor.CreateVector3KeyFrameAnimation();
        // Set the total duration to 3 seconds
        scaleAnimation.Duration = TimeSpan.FromSeconds(3);
        scaleAnimation.IterationBehavior = AnimationIterationBehavior.Forever;
        // We compress the 1.2s heartbeat into the first 40% of the 3-second timeline.
        // Rest at natural size (1.0) and beat outward; the 32px box gives headroom so
        // the peaks don't clip.
        scaleAnimation.InsertKeyFrame(0.00f, new Vector3(1.0f, 1.0f, 1f));
        // First beat (peak)
        scaleAnimation.InsertKeyFrame(0.08f, new Vector3(1.2f, 1.2f, 1f));
        // Recoil
        scaleAnimation.InsertKeyFrame(0.16f, new Vector3(1.0f, 1.0f, 1f));
        // Second beat (smaller peak)
        scaleAnimation.InsertKeyFrame(0.24f, new Vector3(1.12f, 1.12f, 1f));
        // End of beat, return to rest
        scaleAnimation.InsertKeyFrame(0.40f, new Vector3(1.0f, 1.0f, 1f));
        // Hold at rest for the remaining 60% of the 3-second loop
        scaleAnimation.InsertKeyFrame(1.00f, new Vector3(1.0f, 1.0f, 1f));
        // Start the single animation on the "Scale" property
        heartVisual.StartAnimation("Scale", scaleAnimation);
    }

    private void UpdateHeartPivot(Visual heartVisual)
    {
        heartVisual.CenterPoint = new Vector3((float)HeartIcon.ActualWidth / 2, (float)HeartIcon.ActualHeight / 2, 0);
    }

    // Idempotent: runs on every page switch and on Closed, so a hidden heart never animates.
    private void StopHeartBeat()
    {
        _heartVisual?.StopAnimation("Scale");
        if (_heartSizeChangedHandler != null)
            HeartIcon.SizeChanged -= _heartSizeChangedHandler;
        _heartSizeChangedHandler = null;
        _heartVisual = null;
        // Allow the beat to restart cleanly if the icon is reloaded into the tree.
        _heartBeatStarted = false;
    }
}

internal static class ColorConverter
{
    public static Windows.UI.Color FromHex(string hex)
    {
        hex = hex.TrimStart('#');
        byte a = 255; // Default alpha value
        byte r = byte.Parse(hex[..2], NumberStyles.HexNumber);
        byte g = byte.Parse(hex[2..4], NumberStyles.HexNumber);
        byte b = byte.Parse(hex[4..6], NumberStyles.HexNumber);

        if (hex.Length == 8)
        {
            a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
        }
        return Windows.UI.Color.FromArgb(a, r, g, b);
    }
}
