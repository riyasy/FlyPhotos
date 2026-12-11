
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using FlyPhotos.Core.Model;
using Microsoft.UI.Xaml;

namespace FlyPhotos.Infra.Configuration;

public class AppSettings
{
    // ElementTheme is a WinUI/SDK enum — converter must be at property level
    [JsonConverter(typeof(JsonStringEnumConverter<ElementTheme>))]
    public ElementTheme Theme { get; set; } = ElementTheme.Default;

    [JsonConverter(typeof(JsonStringEnumConverter<WindowBackdropType>))]
    public WindowBackdropType WindowBackdrop { get; set; } = WindowBackdropType.Transparent;

    /// <summary>Opaque window colour for <see cref="WindowBackdropType.Custom"/>, as "#RRGGBB".</summary>
    public string WindowBackgroundColor { get; set; } = "#000000";

    [JsonConverter(typeof(JsonStringEnumConverter<DefaultMouseWheelBehavior>))]
    public DefaultMouseWheelBehavior DefaultMouseWheelBehavior { get; set; } = DefaultMouseWheelBehavior.Zoom;
    public int FineZoomStepPercent { get; set; } = 2;

    [JsonConverter(typeof(JsonStringEnumConverter<PanZoomBehaviourOnNavigation>))]
    public PanZoomBehaviourOnNavigation PanZoomBehaviourOnNavigation { get; set; } = PanZoomBehaviourOnNavigation.Reset;

    public int CacheSizeOneSideHqImages { get; set; } = 2;
    public int CacheSizeOneSidePreviews { get; set; } = 200;
    public bool ShowThumbnails { get; set; } = true;
    public bool EnableThumbnailAnimation { get; set; } = false;
    public string ThumbnailSelectionColor { get; set; } = "#ADFF2F";
    public bool AutoFade { get; set; } = true;
    public int FadeIntensity { get; set; } = 60;
    public bool OpenExitZoom { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter<ImageInterpolation>))]
    public ImageInterpolation ImageScalingQuality { get; set; } = ImageInterpolation.Linear;

    public bool CheckeredBackground { get; set; } = false;
    public int ImageFitPercentage { get; set; } = 100;
    public bool StretchSmallImages { get; set; } = false;
    public int TransparentBackgroundIntensity { get; set; } = 40;
    public int ThumbnailSize { get; set; } = 40;
    public int ScrollThreshold { get; set; } = 60;

    [JsonConverter(typeof(JsonStringEnumConverter<MouseFwdBackBehavior>))]
    public MouseFwdBackBehavior MouseFwdBackBehavior { get; set; } = MouseFwdBackBehavior.Navigate;
    public bool SwapMouseFwdBack { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter<MiddleClickBehavior>))]
    public MiddleClickBehavior MiddleClickBehavior { get; set; } = MiddleClickBehavior.FullScreen;

    [JsonConverter(typeof(JsonStringEnumConverter<RightClickHoldBehavior>))]
    public RightClickHoldBehavior RightClickHoldBehavior { get; set; } = RightClickHoldBehavior.ZoomIn;

    public bool ConfirmForDelete { get; set; } = true;
    public bool ShowFileName { get; set; } = true;
    public bool ShowCacheStatus { get; set; } = true;
    public bool ShowImageDimensions { get; set; } = false;
    public bool AutoHideMouse { get; set; } = false;
    public bool AutoHideCaptionButtons { get; set; } = false;
    public bool SizeWindowToImageOnRestore { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter<ClickOutsideBehavior>))]
    public ClickOutsideBehavior ClickOutsideBehavior { get; set; } = ClickOutsideBehavior.RestoreWindow;

    public bool UseExternalExeForContextMenu { get; set; } = false;
    public bool ShowExternalAppShortcuts { get; set; } = false;
    public string ExternalApp1 { get; set; } = string.Empty;
    public string ExternalApp2 { get; set; } = string.Empty;
    public string ExternalApp3 { get; set; } = string.Empty;
    public string ExternalApp4 { get; set; } = string.Empty;
    public bool ShowZoomPercent { get; set; } = true;
    public bool ShowEdgeNavArrows { get; set; } = false;
    public bool DecodeRawData { get; set; } = false;
    /// <summary>Convert HQ images from their embedded colour profile (#86). Off: the readers' usual decode.</summary>
    public bool ColorManagement { get; set; } = false;
    /// <summary>With <see cref="ColorManagement"/>: convert to the monitor's profile instead of sRGB.</summary>
    public bool UseMonitorProfile { get; set; } = false;
    public string Language { get; set; } = "Default";

    [JsonConverter(typeof(JsonStringEnumConverter<WindowLaunchMode>))]
    public WindowLaunchMode WindowLaunchMode { get; set; } = WindowLaunchMode.Maximized;

    public string WindowState { get; set; } = "";
    public bool AllowMultiInstance { get; set; } = false;
    public bool StickyZoomLevels { get; set; } = true;

    [JsonConverter(typeof(JsonStringEnumConverter<ListSource>))]
    public ListSource ListSource { get; set; } = ListSource.Explorer;

    [JsonConverter(typeof(JsonStringEnumConverter<FolderSortBy>))]
    public FolderSortBy FolderSortBy { get; set; } = FolderSortBy.Name;

    public bool FolderSortDescending { get; set; } = false;

    /// <summary>Seconds each photo stays up, 3–60; counted from when its full-quality image is on screen.</summary>
    public int SlideshowDelaySeconds { get; set; } = 3;
    public bool SlideshowLoop { get; set; } = true;
    public bool SlideshowFullScreen { get; set; } = true;
    public bool SlideshowBlackBackground { get; set; } = true;
    public bool SlideshowFitToScreen { get; set; } = true;
    public bool SlideshowPauseOnFocusLoss { get; set; } = true;
    /// <summary>Show every page of a multi-page file (TIFF, ICO, PDF), not only the first.</summary>
    public bool SlideshowAllPages { get; set; } = true;

    // String serialization for elements is handled by [JsonConverter] on the RawDecoder type,
    // since property-level JsonStringEnumConverter<T> does not apply to collection elements.
    // A new name, not RawDecoderPriority: older settings files hold the order without LibRaw, which would hide it.
    public ObservableCollection<RawDecoder> RawDecoderOrder { get; set; } =
        [RawDecoder.LibRaw, RawDecoder.Rawler, RawDecoder.WIC];

    /// <summary>
    /// Only the commands whose keys the user changed, keyed by CommandId member name (never its
    /// numeric value, so reordering the enum cannot remap anybody's bindings). A command that is
    /// absent uses its code defaults, which is what lets a later release add commands with working
    /// keys and no migration; an empty list means the user deliberately unbound it.
    ///
    /// The setter substitutes an empty map for null: the property initializer covers a key that is
    /// absent from usersettings.json, but a hand-written <c>"KeyBindings": null</c> deserializes as
    /// null and would take the app down on the first lookup.
    /// </summary>
    public Dictionary<string, List<string>> KeyBindings { get; set => field = value ?? []; } = [];
}
