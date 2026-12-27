#nullable enable
using FlyPhotos.Core.Model;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// The pictures shown in place of a photo: loading, failed, file not found. Their bitmaps are shared and never freed,
/// so the items need no lease.
/// </summary>
internal static class Indicators
{
    /// <summary>Draws each bitmap on first use.</summary>
    private static IndicatorFactory _factory = null!;

    /// <summary>Backs <see cref="Loading"/>.</summary>
    private static DisplayItem? _loading;

    /// <summary>Backs <see cref="DeferredPreview"/>.</summary>
    private static DisplayItem? _deferredPreview;

    /// <summary>Sets the canvas whose device they are drawn on. Must be called before any other member.</summary>
    public static void Initialize(ICanvasResourceCreatorWithDpi canvas)
    {
        _factory = new IndicatorFactory(canvas);
        _loading = null;
        _deferredPreview = null;
    }

    /// <summary>Shown while nothing of a photo is loaded yet: one shared item, so it can be told apart by reference.</summary>
    public static DisplayItem Loading => _loading ??= Preview(_factory.Loading);

    /// <summary>The strip's icon for a photo whose preview comes later, from the full image.</summary>
    public static DisplayItem DeferredPreview => _deferredPreview ??= Preview(_factory.DeferredPreview);

    /// <summary>No decoder could make a preview.</summary>
    public static PreviewDisplayItem PreviewFailed() => Preview(_factory.PreviewFailed);

    /// <summary>The file is gone, as a preview.</summary>
    public static PreviewDisplayItem PreviewFileNotFound() => Preview(_factory.FileNotFound);

    /// <summary>No decoder could load the full image.</summary>
    public static HqDisplayItem HqFailed() => Hq(_factory.HqFailed);

    /// <summary>The file is gone, as a full image.</summary>
    public static HqDisplayItem HqFileNotFound() => Hq(_factory.FileNotFound);

    private static PreviewDisplayItem Preview(CanvasBitmap bitmap) => new(bitmap, Origin.ErrorScreen);
    private static StaticHqDisplayItem Hq(CanvasBitmap bitmap) => new(bitmap, Origin.ErrorScreen);
}
