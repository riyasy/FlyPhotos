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
            StopHeartBeat();
            _windAppearanceManager.Dispose();
        };

        SliderHighResCacheSize.Value = AppConfig.Settings.CacheSizeOneSideHqImages;
        SliderLowResCacheSize.Value = AppConfig.Settings.CacheSizeOneSidePreviews;
        // Use index-based mapping for localized combo box items. Settings are still saved as enum names in AppSettings.
        ComboTheme.SelectedIndex = GetIndexForTheme(AppConfig.Settings.Theme);
        ComboBackGround.SelectedIndex = GetIndexForBackdrop(AppConfig.Settings.WindowBackdrop);
        ButtonShowThumbnail.IsOn = AppConfig.Settings.ShowThumbnails;
        ButtonThumbnailAnimation.IsOn = AppConfig.Settings.EnableThumbnailAnimation;
        ButtonEnableAutoFade.IsOn = AppConfig.Settings.AutoFade;
        ButtonOpenExitZoom.IsOn = AppConfig.Settings.OpenExitZoom;
        SliderFadeIntensity.Value = AppConfig.Settings.FadeIntensity;
        ComboImageScalingQuality.SelectedIndex = GetIndexForImageScalingQuality(AppConfig.Settings.ImageScalingQuality);
        ButtonShowZoomPercent.IsOn = AppConfig.Settings.ShowZoomPercent;
        ButtonShowEdgeNavArrows.IsOn = AppConfig.Settings.ShowEdgeNavArrows;
        ButtonShowCheckeredBackground.IsOn = AppConfig.Settings.CheckeredBackground;
        SliderImageFitPercentage.Value = AppConfig.Settings.ImageFitPercentage;
        ButtonStretchSmallImages.IsOn = AppConfig.Settings.StretchSmallImages;
        SliderFineZoomStep.Value = AppConfig.Settings.FineZoomStepPercent;
        // Items are in enum order.
        ComboMouseFwdBack.SelectedIndex = (int)AppConfig.Settings.MouseFwdBackBehavior;
        ComboClickOutside.SelectedIndex = (int)AppConfig.Settings.ClickOutsideBehavior;
        ButtonSizeWindowToImageOnRestore.IsEnabled = AppConfig.Settings.ClickOutsideBehavior == ClickOutsideBehavior.RestoreWindow;
        ButtonSwapMouseFwdBack.IsOn = AppConfig.Settings.SwapMouseFwdBack;
        SliderTransparentBackgroundIntensity.Value = AppConfig.Settings.TransparentBackgroundIntensity;
        RectThumbnailSelection.Stroke = new SolidColorBrush(ColorConverter.FromHex(AppConfig.Settings.ThumbnailSelectionColor));
        RectWindowBackground.Fill = new SolidColorBrush(WindowAppearanceManager.CustomColor());
        SliderThumbnailSize.Value = AppConfig.Settings.ThumbnailSize;
        ComboWindowLaunchMode.SelectedIndex = GetIndexForWindowLaunchMode(AppConfig.Settings.WindowLaunchMode);
        ButtonAllowMultiInstance.IsOn = AppConfig.Settings.AllowMultiInstance;
        ButtonConfirmBeforeDelete.IsOn = AppConfig.Settings.ConfirmForDelete;
        ButtonShowFileName.IsOn = AppConfig.Settings.ShowFileName;
        ButtonShowCacheStatusExpander.IsOn = AppConfig.Settings.ShowCacheStatus;
        ButtonShowImageDimensions.IsOn = AppConfig.Settings.ShowImageDimensions;
        ComboPanZoomNavBehaviour.SelectedIndex = GetIndexForPanZoomBehaviour(AppConfig.Settings.PanZoomBehaviourOnNavigation);
        ButtonEnableAutoHideMouse.IsOn = AppConfig.Settings.AutoHideMouse;
        ButtonEnableAutoHideCaptionButtons.IsOn = AppConfig.Settings.AutoHideCaptionButtons;
        ButtonSizeWindowToImageOnRestore.IsOn = AppConfig.Settings.SizeWindowToImageOnRestore;
        ButtonEnableExternalShortcut.IsOn = AppConfig.Settings.ShowExternalAppShortcuts;
        ButtonDecodeRawData.IsOn = AppConfig.Settings.DecodeRawData;
        ButtonColorManagement.IsOn = AppConfig.Settings.ColorManagement;
        ButtonUseMonitorProfile.IsOn = AppConfig.Settings.UseMonitorProfile;
        // Items are in enum order.
        ComboListSource.SelectedIndex = (int)AppConfig.Settings.ListSource;
        ComboFolderSortBy.SelectedIndex = (int)AppConfig.Settings.FolderSortBy;
        ComboFolderSortOrder.SelectedIndex = AppConfig.Settings.FolderSortDescending ? 1 : 0;
        UpdateFolderSortVisibility();
        SliderSlideshowDelay.Value = AppConfig.Settings.SlideshowDelaySeconds;
        ToggleSlideshowLoop.IsOn = AppConfig.Settings.SlideshowLoop;
        ToggleSlideshowAllPages.IsOn = AppConfig.Settings.SlideshowAllPages;
        ToggleSlideshowFullScreen.IsOn = AppConfig.Settings.SlideshowFullScreen;
        ToggleSlideshowBlackBackground.IsOn = AppConfig.Settings.SlideshowBlackBackground;
        ToggleSlideshowFitToScreen.IsOn = AppConfig.Settings.SlideshowFitToScreen;
        ToggleSlideshowPauseOnFocusLoss.IsOn = AppConfig.Settings.SlideshowPauseOnFocusLoss;

        MainLayout.KeyDown += MainLayout_OnKeyDown;
        SliderHighResCacheSize.ValueChanged += SliderHighResCacheSize_OnValueChanged;
        SliderLowResCacheSize.ValueChanged += SliderLowResCacheSize_OnValueChanged;
        ComboTheme.SelectionChanged += ComboTheme_OnSelectionChanged;
        ComboBackGround.SelectionChanged += ComboBackGround_OnSelectionChanged;
        ButtonShowThumbnail.Toggled += ButtonShowThumbnail_OnToggled;
        ButtonThumbnailAnimation.Toggled += ButtonThumbnailAnimation_OnToggled;
        ButtonOpenExitZoom.Toggled += ButtonOpenExitZoom_OnToggled;
        ButtonEnableAutoFade.Toggled += ButtonEnableAutoFade_OnToggled;
        SliderFadeIntensity.ValueChanged += SliderFadeIntensity_ValueChanged;
        ComboImageScalingQuality.SelectionChanged += ComboImageScalingQuality_OnSelectionChanged;
        ButtonShowZoomPercent.Toggled += ButtonShowZoomPercent_OnToggled;
        ButtonShowEdgeNavArrows.Toggled += ButtonShowEdgeNavArrows_OnToggled;
        ButtonShowCheckeredBackground.Toggled += ButtonShowCheckeredBackground_OnToggled;
        SliderImageFitPercentage.ValueChanged += SliderImageFitPercentage_ValueChanged;
        ButtonStretchSmallImages.Toggled += ButtonStretchSmallImages_OnToggled;
        SliderFineZoomStep.ValueChanged += SliderFineZoomStep_ValueChanged;
        ComboMouseFwdBack.SelectionChanged += ComboMouseFwdBack_OnSelectionChanged;
        ComboClickOutside.SelectionChanged += ComboClickOutside_OnSelectionChanged;
        ButtonSwapMouseFwdBack.Toggled += ButtonSwapMouseFwdBack_OnToggled;
        SliderTransparentBackgroundIntensity.ValueChanged += SliderTransparentBackgroundIntensity_ValueChanged;
        SliderThumbnailSize.ValueChanged += SliderThumbnailSize_ValueChanged;
        ComboWindowLaunchMode.SelectionChanged += ComboWindowLaunchMode_OnSelectionChanged;
        ButtonAllowMultiInstance.Toggled += ButtonAllowMultiInstance_OnToggled;
        ButtonConfirmBeforeDelete.Toggled += ButtonConfirmBeforeDelete_OnToggled;
        ButtonShowFileName.Toggled += ButtonShowFileName_OnToggled;
        ButtonShowImageDimensions.Toggled += ButtonShowImageDimensions_OnToggled;
        ButtonShowCacheStatusExpander.Toggled += ButtonShowCacheStatusExpander_OnToggled;
        ComboPanZoomNavBehaviour.SelectionChanged += ComboPanZoomNavBehaviour_OnSelectionChanged;
        ButtonEnableAutoHideMouse.Toggled += ButtonEnableAutoHideMouse_OnToggled;
        ButtonEnableAutoHideCaptionButtons.Toggled += ButtonEnableAutoHideCaptionButtons_OnToggled;
        ButtonSizeWindowToImageOnRestore.Toggled += ButtonSizeWindowToImageOnRestore_OnToggled;
        ButtonEnableExternalShortcut.Toggled += ButtonEnableExternalShortcut_OnToggled;
        ButtonDecodeRawData.Toggled += ButtonDecodeRawData_OnToggled;
        ButtonColorManagement.Toggled += ColorManagementSetting_Toggled;
        ButtonUseMonitorProfile.Toggled += ColorManagementSetting_Toggled;
        ComboListSource.SelectionChanged += ComboListSource_OnSelectionChanged;
        ComboFolderSortBy.SelectionChanged += ComboFolderSortBy_OnSelectionChanged;
        ComboFolderSortOrder.SelectionChanged += ComboFolderSortOrder_OnSelectionChanged;
        SliderSlideshowDelay.ValueChanged += SlideshowSetting_Changed;
        ToggleSlideshowLoop.Toggled += SlideshowSetting_Changed;
        ToggleSlideshowAllPages.Toggled += SlideshowSetting_Changed;
        ToggleSlideshowFullScreen.Toggled += SlideshowSetting_Changed;
        ToggleSlideshowBlackBackground.Toggled += SlideshowSetting_Changed;
        ToggleSlideshowFitToScreen.Toggled += SlideshowSetting_Changed;
        ToggleSlideshowPauseOnFocusLoss.Toggled += SlideshowSetting_Changed;
        _rawDecoderOrder.CollectionChanged += RawDecoderOrder_CollectionChanged;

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

    private async void RawDecoderOrder_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // A ListView reorder raises twice (Remove + Add). Handle only the Add part so the save/notify runs once.
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
        AppConfig.Settings.RawDecoderOrder = [.. _rawDecoderOrder];
        await AppConfig.SaveAsync();
        SettingChanged?.Invoke(Setting.RawDecodingChange);
        NotifyRawDecodeChangeIfViewingRaw(PriorityListView);
    }

    private async void ButtonEnableExternalShortcut_OnToggled(object sender, RoutedEventArgs e)
    {
        ExpandWhenOn(SettingsCardExternalShortcuts, ButtonEnableExternalShortcut.IsOn);
        AppConfig.Settings.ShowExternalAppShortcuts = ButtonEnableExternalShortcut.IsOn;
        SettingChanged?.Invoke(Setting.ExtShortcutsShowHide);
        await AppConfig.SaveAsync();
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

    private static async Task SetButtonIconFromAppData(Button btnShortcut, string appShortCut)
    {
        if (string.IsNullOrEmpty(appShortCut)) return;
        var app = await ShellAppProvider.GetAppAsync(appShortCut);
        if (app == null) return;
        
        var bmp = app.Icon;
        btnShortcut.Content = bmp != null
            ? new Image { Source = bmp, Width = 32, Height = 32 }
            : new FontIcon { Glyph = "\uED35", FontSize = 32, FontFamily = App.FluentIconFont }; // Default icon
        
    }

    private async void ButtonDecodeRawData_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.DecodeRawData = ButtonDecodeRawData.IsOn;
        await AppConfig.SaveAsync();
        SettingChanged?.Invoke(Setting.RawDecodingChange);
        NotifyRawDecodeChangeIfViewingRaw(ButtonDecodeRawData);
    }

    // Either colour toggle: stores both. The photo window re-decodes its HQ images with the new target.
    private async void ColorManagementSetting_Toggled(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, ButtonColorManagement)) ExpandWhenOn(SettingsCardColorManagement, ButtonColorManagement.IsOn);
        AppConfig.Settings.ColorManagement = ButtonColorManagement.IsOn;
        AppConfig.Settings.UseMonitorProfile = ButtonUseMonitorProfile.IsOn;
        await AppConfig.SaveAsync();
        SettingChanged?.Invoke(Setting.ColorManagementChange);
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

    // Any slideshow control: stores them all. A running slideshow applies its look at once; the rest it reads when needed.
    private async void SlideshowSetting_Changed(object sender, object e)
    {
        var s = AppConfig.Settings;
        s.SlideshowDelaySeconds = (int)SliderSlideshowDelay.Value;
        s.SlideshowLoop = ToggleSlideshowLoop.IsOn;
        s.SlideshowAllPages = ToggleSlideshowAllPages.IsOn;
        s.SlideshowFullScreen = ToggleSlideshowFullScreen.IsOn;
        s.SlideshowBlackBackground = ToggleSlideshowBlackBackground.IsOn;
        s.SlideshowFitToScreen = ToggleSlideshowFitToScreen.IsOn;
        s.SlideshowPauseOnFocusLoss = ToggleSlideshowPauseOnFocusLoss.IsOn;
        SettingChanged?.Invoke(Setting.Slideshow);
        await AppConfig.SaveAsync();
    }

    private async void ButtonEnableAutoHideMouse_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.AutoHideMouse = ButtonEnableAutoHideMouse.IsOn;
        SettingChanged?.Invoke(Setting.AutoHideMouseToggle);
        await AppConfig.SaveAsync();
    }

    private async void ButtonEnableAutoHideCaptionButtons_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.AutoHideCaptionButtons = ButtonEnableAutoHideCaptionButtons.IsOn;
        SettingChanged?.Invoke(Setting.CaptionButtonsAutoHideToggle);
        await AppConfig.SaveAsync();
    }

    /// <summary>Persists whether image-sized restoration is enabled.</summary>
    private async void ButtonSizeWindowToImageOnRestore_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.SizeWindowToImageOnRestore = ButtonSizeWindowToImageOnRestore.IsOn;
        await AppConfig.SaveAsync();
    }

    private async void ComboPanZoomNavBehaviour_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var panZoomEnum = GetPanZoomForIndex(ComboPanZoomNavBehaviour.SelectedIndex);
        AppConfig.Settings.PanZoomBehaviourOnNavigation = panZoomEnum;
        await AppConfig.SaveAsync();
    }
    
    // The photo list is built when a photo is opened, so these apply from the next opened photo on.
    private async void ComboListSource_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AppConfig.Settings.ListSource = (ListSource)ComboListSource.SelectedIndex;
        UpdateFolderSortVisibility();
        await AppConfig.SaveAsync();
    }

    private async void ComboFolderSortBy_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AppConfig.Settings.FolderSortBy = (FolderSortBy)ComboFolderSortBy.SelectedIndex;
        await AppConfig.SaveAsync();
    }

    private async void ComboFolderSortOrder_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AppConfig.Settings.FolderSortDescending = ComboFolderSortOrder.SelectedIndex == 1;
        await AppConfig.SaveAsync();
    }

    private void UpdateFolderSortVisibility()
    {
        var visibility = AppConfig.Settings.ListSource == ListSource.Folder ? Visibility.Visible : Visibility.Collapsed;
        SettingsCardFolderSortBy.Visibility = visibility;
        SettingsCardFolderSortOrder.Visibility = visibility;
    }

    private async void ButtonShowCacheStatusExpander_OnToggled(object s, RoutedEventArgs e)
    {
        AppConfig.Settings.ShowCacheStatus = ButtonShowCacheStatusExpander.IsOn;
        SettingChanged?.Invoke(Setting.CacheStatusShowHide);
        await AppConfig.SaveAsync();
    }

    private async void ButtonShowFileName_OnToggled(object s, RoutedEventArgs e)
    {
        AppConfig.Settings.ShowFileName = ButtonShowFileName.IsOn;
        SettingChanged?.Invoke(Setting.FileNameShowHide);
        await AppConfig.SaveAsync();
    }

    private async void ButtonShowImageDimensions_OnToggled(object s, RoutedEventArgs e)
    {
        AppConfig.Settings.ShowImageDimensions = ButtonShowImageDimensions.IsOn;
        SettingChanged?.Invoke(Setting.ImageDimensionsShowHide);
        await AppConfig.SaveAsync();
    }

    private async void ButtonConfirmBeforeDelete_OnToggled(object s, RoutedEventArgs e)
    {
        AppConfig.Settings.ConfirmForDelete = ButtonConfirmBeforeDelete.IsOn;
        await AppConfig.SaveAsync();
    }


    private async void ComboWindowLaunchMode_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AppConfig.Settings.WindowLaunchMode = GetWindowLaunchModeForIndex(ComboWindowLaunchMode.SelectedIndex);
        await AppConfig.SaveAsync();
    }

    private async void ButtonAllowMultiInstance_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.AllowMultiInstance = ButtonAllowMultiInstance.IsOn;
        await AppConfig.SaveAsync();
    }

    private async void SliderThumbnailSize_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        AppConfig.Settings.ThumbnailSize = (int)SliderThumbnailSize.Value;
        SettingChanged?.Invoke(Setting.ThumbnailSizeSize);
        await AppConfig.SaveAsync();
    }

    private async void SliderTransparentBackgroundIntensity_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        AppConfig.Settings.TransparentBackgroundIntensity = (int)SliderTransparentBackgroundIntensity.Value;
        SettingChanged?.Invoke(Setting.BackDropTransparency);
        await AppConfig.SaveAsync();
    }

    private async void SliderImageFitPercentage_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        AppConfig.Settings.ImageFitPercentage = (int)SliderImageFitPercentage.Value;
        await AppConfig.SaveAsync();
    }

    private async void SliderFineZoomStep_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        AppConfig.Settings.FineZoomStepPercent = (int)SliderFineZoomStep.Value;
        await AppConfig.SaveAsync();
    }

    private async void ButtonStretchSmallImages_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.StretchSmallImages = ButtonStretchSmallImages.IsOn;
        await AppConfig.SaveAsync();
    }

    private async void ComboMouseFwdBack_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AppConfig.Settings.MouseFwdBackBehavior = (MouseFwdBackBehavior)ComboMouseFwdBack.SelectedIndex;
        await AppConfig.SaveAsync();
    }

    private async void ComboClickOutside_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var behavior = (ClickOutsideBehavior)ComboClickOutside.SelectedIndex;
        AppConfig.Settings.ClickOutsideBehavior = behavior;
        _doubleClickOutsideRow.SetFixedAction(MouseCatalog.DoubleClickOutsideActionKey(behavior));
        // Sizing to the image only applies when the click restores the window.
        ButtonSizeWindowToImageOnRestore.IsEnabled = behavior == ClickOutsideBehavior.RestoreWindow;
        await AppConfig.SaveAsync();
    }

    private async void ButtonSwapMouseFwdBack_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.SwapMouseFwdBack = ButtonSwapMouseFwdBack.IsOn;
        await AppConfig.SaveAsync();
    }

    private async void ButtonShowCheckeredBackground_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.CheckeredBackground = ButtonShowCheckeredBackground.IsOn;
        SettingChanged?.Invoke(Setting.CheckeredBackgroundShowHide);
        await AppConfig.SaveAsync();
    }

    private async void ComboImageScalingQuality_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AppConfig.Settings.ImageScalingQuality = GetImageScalingQualityForIndex(ComboImageScalingQuality.SelectedIndex);
        await AppConfig.SaveAsync();
        SettingChanged?.Invoke(Setting.ImageScalingQualityChange);
    }

    private static int GetIndexForImageScalingQuality(ImageInterpolation quality) => quality switch
    {
        ImageInterpolation.NearestNeighbor => 0,
        ImageInterpolation.Linear => 1,
        ImageInterpolation.Anisotropic => 2,
        ImageInterpolation.HighQualityCubic => 3,
        _ => 1
    };

    private static ImageInterpolation GetImageScalingQualityForIndex(int index) => index switch
    {
        0 => ImageInterpolation.NearestNeighbor,
        1 => ImageInterpolation.Linear,
        2 => ImageInterpolation.Anisotropic,
        3 => ImageInterpolation.HighQualityCubic,
        _ => ImageInterpolation.Linear
    };

    private async void ButtonShowZoomPercent_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.ShowZoomPercent = ButtonShowZoomPercent.IsOn;
        await AppConfig.SaveAsync();
    }

    private async void ButtonShowEdgeNavArrows_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.ShowEdgeNavArrows = ButtonShowEdgeNavArrows.IsOn;
        SettingChanged?.Invoke(Setting.EdgeNavArrowsShowHide);
        await AppConfig.SaveAsync();
    }

    private async void ButtonOpenExitZoom_OnToggled(object sender, RoutedEventArgs e)
    {
        AppConfig.Settings.OpenExitZoom = ButtonOpenExitZoom.IsOn;
        await AppConfig.SaveAsync();
    }

    private async void ButtonEnableAutoFade_OnToggled(object sender, RoutedEventArgs e)
    {
        ExpandWhenOn(SettingsCardFadeControls, ButtonEnableAutoFade.IsOn);
        AppConfig.Settings.AutoFade = ButtonEnableAutoFade.IsOn;
        SettingChanged?.Invoke(Setting.AutoFadeToggle);
        await AppConfig.SaveAsync();
    }

    private async void SliderFadeIntensity_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        AppConfig.Settings.FadeIntensity = (int)SliderFadeIntensity.Value;
        await AppConfig.SaveAsync();
    }

    private async void ComboTheme_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var themeEnum = GetThemeForIndex(ComboTheme.SelectedIndex);
        AppConfig.Settings.Theme = themeEnum;

        _windAppearanceManager.SetWindowTheme(themeEnum);
        SettingChanged?.Invoke(Setting.Theme);
        await AppConfig.SaveAsync();
    }

    private async void ComboBackGround_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var backGroundEnum = GetBackdropForIndex(ComboBackGround.SelectedIndex);
        ExpandWhenOn(SettingsCardWindowBackground,
            ShouldEnableTransparencySlider(ComboBackGround.SelectedIndex) || backGroundEnum == WindowBackdropType.Custom);
        AppConfig.Settings.WindowBackdrop = backGroundEnum;
        SettingChanged?.Invoke(Setting.BackDrop);
        await AppConfig.SaveAsync();
    }

    private async void ButtonShowThumbnail_OnToggled(object sender, RoutedEventArgs e)
    {
        ExpandWhenOn(SettingsCardShowThumbnail, ButtonShowThumbnail.IsOn);
        AppConfig.Settings.ShowThumbnails = ButtonShowThumbnail.IsOn;
        await AppConfig.SaveAsync();
        SettingChanged?.Invoke(Setting.ThumbnailShowHide);
    }

    private async void ButtonThumbnailAnimation_OnToggled(object sender, RoutedEventArgs e)
    {
        // Read live by ThumbNailController on each refresh, so persisting is enough — no SettingChanged needed.
        AppConfig.Settings.EnableThumbnailAnimation = ButtonThumbnailAnimation.IsOn;
        await AppConfig.SaveAsync();
    }

    private async void SliderLowResCacheSize_OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        AppConfig.Settings.CacheSizeOneSidePreviews = (int)SliderLowResCacheSize.Value;
        SettingChanged?.Invoke(Setting.CacheSizeChange);
        await AppConfig.SaveAsync();
    }

    private async void SliderHighResCacheSize_OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        AppConfig.Settings.CacheSizeOneSideHqImages = (int)SliderHighResCacheSize.Value;
        SettingChanged?.Invoke(Setting.CacheSizeChange);
        await AppConfig.SaveAsync();
    }

    private async void ButtonClearDiskCache_OnClick(object sender, RoutedEventArgs e)
    {
        ButtonClearDiskCache.IsEnabled = false;
        await DiskCacherWithSqlite.Instance.ClearAllAsync();
        ButtonClearDiskCache.IsEnabled = true;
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

    private bool ShouldEnableTransparencySlider(int index) => index == 0;

    private bool ShouldEnableBackgroundColor(int index) => GetBackdropForIndex(index) == WindowBackdropType.Custom;

    // Show the "Previous state" explanation only for the LastWindowState option (index 2).
    private string LaunchModeDescription(int index) => index == 2 ? L.Get("SettingsCardWindowLaunchMode/Description") : string.Empty;

    // Items are in ListSource enum order: 0 = Explorer window, 1 = Folder.
    private string ListSourceDescription(int index) =>
        L.Get(index == (int)ListSource.Folder ? "ListSourceDescription_Folder" : "ListSourceDescription_Explorer");

    // Mapping helpers to use index-based combo box handling while keeping AppSettings stored as enum names
    private static int GetIndexForTheme(ElementTheme theme)
    {
        return theme switch
        {
            ElementTheme.Default => 0,
            ElementTheme.Dark => 1,
            ElementTheme.Light => 2,
            _ => 0
        };
    }

    private static ElementTheme GetThemeForIndex(int index)
    {
        return index switch
        {
            1 => ElementTheme.Dark,
            2 => ElementTheme.Light,
            _ => ElementTheme.Default,
        };
    }

    private static int GetIndexForBackdrop(WindowBackdropType backdrop)
    {
        return backdrop switch
        {
            WindowBackdropType.Transparent => 0,
            WindowBackdropType.Frozen => 1,
            WindowBackdropType.Acrylic => 2,
            WindowBackdropType.AcrylicThin => 3,
            WindowBackdropType.Mica => 4,
            WindowBackdropType.MicaAlt => 5,
            WindowBackdropType.None => 6,
            WindowBackdropType.Custom => 7,
            _ => 0
        };
    }

    private static WindowBackdropType GetBackdropForIndex(int index)
    {
        return index switch
        {
            1 => WindowBackdropType.Frozen,
            2 => WindowBackdropType.Acrylic,
            3 => WindowBackdropType.AcrylicThin,
            4 => WindowBackdropType.Mica,
            5 => WindowBackdropType.MicaAlt,
            6 => WindowBackdropType.None,
            7 => WindowBackdropType.Custom,
            _ => WindowBackdropType.Transparent,
        };
    }

    private static int GetIndexForPanZoomBehaviour(PanZoomBehaviourOnNavigation behaviour)
    {
        return behaviour switch
        {
            PanZoomBehaviourOnNavigation.Reset => 0,
            PanZoomBehaviourOnNavigation.RememberPerPhoto => 1,
            PanZoomBehaviourOnNavigation.RetainFromLastPhoto => 2,
            _ => 0
        };
    }

    private static int GetIndexForWindowLaunchMode(WindowLaunchMode mode)
    {
        return mode switch
        {
            WindowLaunchMode.Maximized => 0,
            WindowLaunchMode.FullScreen => 1,
            WindowLaunchMode.LastWindowState => 2,
            _ => 0
        };
    }

    private static WindowLaunchMode GetWindowLaunchModeForIndex(int index)
    {
        return index switch
        {
            1 => WindowLaunchMode.FullScreen,
            2 => WindowLaunchMode.LastWindowState,
            _ => WindowLaunchMode.Maximized,
        };
    }

    private static PanZoomBehaviourOnNavigation GetPanZoomForIndex(int index)
    {
        return index switch
        {
            1 => PanZoomBehaviourOnNavigation.RememberPerPhoto,
            2 => PanZoomBehaviourOnNavigation.RetainFromLastPhoto,
            _ => PanZoomBehaviourOnNavigation.Reset,
        };
    }

    private async void ColorFlyOutOkButton_Click(object sender, RoutedEventArgs e)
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
            SettingChanged?.Invoke(Setting.BackDrop);
        }
        else
        {
            RectThumbnailSelection.Stroke = new SolidColorBrush(newColor);
            AppConfig.Settings.ThumbnailSelectionColor = hex;
            SettingChanged?.Invoke(Setting.ThumbnailSelectionColor);
        }
        await AppConfig.SaveAsync();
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

    private async void OnClearShortcutClick(object sender, RoutedEventArgs e)
    {
        var clearBtn = (Button)sender;
        clearBtn.Visibility = Visibility.Collapsed;
        var slotButton = (Button)((Grid)clearBtn.Parent).Children[0];
        SetShortCutSettingForButton(slotButton, string.Empty);
        await AppConfig.SaveAsync();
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
        await AppConfig.SaveAsync();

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

    private async void MouseOption_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { Tag: MouseRow row } combo) await row.SelectAsync(combo.SelectedIndex);
    }

    /// <summary>Persists whatever the rows now hold and tells the photo window to re-resolve.
    /// Called at the two points a change is complete: the editor closing, and Reset all.</summary>
    private async Task SaveShortcutsAsync()
    {
        await ShortcutCatalog.SaveBindingsAsync(AllShortcutRows);
        SettingChanged?.Invoke(Setting.KeyBindingsChanged);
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
        await SaveShortcutsAsync();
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

        await SaveShortcutsAsync();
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
        if (ComboLanguage.SelectedValue is LanguageInfo info)
            AppConfig.Settings.Language = info.LanguageCode;
        await AppConfig.SaveAsync();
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
