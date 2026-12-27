#nullable enable
using System.Threading;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// JPEG XL through libjxl, so it does not depend on which JXL codec Windows has (#276). First frame only; throws on
/// failure. Benchmarks: docs/work/20261221-jxl-memory-and-oversized.
/// </summary>
internal static class NativeJxlReader
{
    /// <summary>
    /// The full image, colour managed; reports <see cref="HqStepStatus.Oversized"/> when it exceeds the GPU's
    /// maximum bitmap size so the tiled reader takes over without another probe.
    /// </summary>
    public static HqStepResult GetHq(ICanvasResourceCreatorWithDpi ctrl, ImageFile file, CancellationToken ct)
    {
        using var image = NativeJxlWrapper.Decode(file.ReleaseForPathReader(), previewMax: 0,
            fullLimit: ctrl.Device.MaximumBitmapSizeInPixels, out var size, ct);
        if (image == null) return HqStepResult.Oversized(new ImageSize(size.Width, size.Height));
        ColorManagement.Convert(image);
        return HqStepResult.Decoded(new StaticHqDisplayItem(image.ToBitmap(ctrl), Origin.Disk));
    }

    /// <summary>A preview no larger than the strip's, from the DC pass when that is enough.</summary>
    public static PreviewDisplayItem GetResized(ICanvasResourceCreatorWithDpi ctrl, ImageFile file, CancellationToken ct)
    {
        using var image = NativeJxlWrapper.Decode(file.ReleaseForPathReader(), (int)WicFrame.PreviewMaxSize,
            fullLimit: 0, out var size, ct)!;
        return new PreviewDisplayItem(image.ToBitmap(ctrl), Origin.Disk, new ImageMetadata(size.Width, size.Height));
    }
}
