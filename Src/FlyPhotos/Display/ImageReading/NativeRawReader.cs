#nullable enable
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Foundation;

namespace FlyPhotos.Display.ImageReading;

/// <summary>Camera RAW through FlyNativeLibRaw. Embedded JPEGs decode through WIC; develops come back as sRGB BGRA8.
/// Pixels are stored-orientation, so every item carries the file's rotation. Throws on failure.</summary>
internal static class NativeRawReader
{
    // An embedded-JPEG minimum no JPEG meets, so LibRaw returns its largest.
    private const int LargestJpeg = 1 << 20;
    // A develop bound no half-size image reaches, so it is never shrunk (0 would mean full size).
    private const int HalfSizeUnshrunk = 1 << 20;

    /// <summary>A preview for the strip and the first view: the smallest embedded JPEG that fills
    /// <see cref="WicFrame.PreviewMaxSize"/>, scaled to it; else a Canon HDR CR3's HEVC PRVW; null when there is neither.</summary>
    public static async Task<PreviewDisplayItem?> GetEmbedded(ICanvasResourceCreatorWithDpi ctrl, string path)
    {
        using (var jpeg = NativeRawWrapper.Embedded(path, (int)WicFrame.PreviewMaxSize))
        {
            if (jpeg != null)
            {
                using var stream = jpeg.Open();
                var (bitmap, _, _) = await WicFrame.DecodeCappedAsync(stream.Stream);
                using (bitmap)
                    return new PreviewDisplayItem(bitmap.ToCanvasBitmap(ctrl), Origin.Disk,
                        new ImageMetadata(jpeg.FullWidth, jpeg.FullHeight), jpeg.Rotation);
            }
        }
        return GetHevcPreview(ctrl, path);
    }

    /// <summary>A preview developed from the RAW data at half size, for a file with no usable embedded JPEG
    /// (an HDR CR3's HEVC previews, or only a tiny thumbnail).</summary>
    public static PreviewDisplayItem GetDeveloped(ICanvasResourceCreatorWithDpi ctrl, string path, CancellationToken ct)
    {
        var (image, rotation) = NativeRawWrapper.Develop(path, (int)WicFrame.PreviewMaxSize, ct);
        using (image)
            return new PreviewDisplayItem(image.ToBitmap(ctrl), Origin.Disk,
                new ImageMetadata(image.PrimaryImageWidth, image.PrimaryImageHeight), rotation);
    }

    /// <summary>
    /// The full image. With <see cref="AppSettings.DecodeRawData"/> off: the largest embedded JPEG, else a Canon HDR
    /// CR3's full-size HEVC large preview, else a half-size develop. On: a full develop.
    /// </summary>
    public static async Task<HqDisplayItem> GetHq(ICanvasResourceCreatorWithDpi ctrl, string path, CancellationToken ct)
    {
        if (AppConfig.Settings.DecodeRawData) return Develop(ctrl, path, 0, ct);
        using (var jpeg = NativeRawWrapper.Embedded(path, LargestJpeg))
        {
            if (jpeg != null)
            {
                using var stream = jpeg.Open();
                var bitmap = await WicFrame.LoadConvertedAsync(ctrl, stream.Stream,
                    ColorManagement.ForRawPreview(stream.Stream, path));
                return new StaticHqDisplayItem(bitmap, Origin.Disk, jpeg.Rotation);
            }
        }
        return GetHevcHq(ctrl, path) ?? Develop(ctrl, path, HalfSizeUnshrunk, ct);
    }

    /// <summary>A Canon HDR CR3's full-size HEVC large preview, tone-mapped to sRGB; null for any other file.</summary>
    public static StaticHqDisplayItem? GetHevcHq(ICanvasResourceCreatorWithDpi ctrl, string path)
    {
        NativeImage? decoded;
        CanonHevc.Image? found;
        // A corrupt HEVC preview falls back to a develop, not to the next decoder.
        try { decoded = DecodeHevc(path, largest: true, out found); }
        catch (System.IO.InvalidDataException) { return null; }
        using var hevc = decoded;
        if (hevc == null) return null;
        ColorManagement.FromSrgb?.Apply(hevc.Pixels, hevc.Width, hevc.Height, ColorTransform.Layout.StraightRgba);
        return new StaticHqDisplayItem(hevc.ToBitmap(ctrl), Origin.Disk, found!.Rotation);
    }

    // A Canon HDR CR3's PRVW, scaled to the preview size; null for any other file.
    private static PreviewDisplayItem? GetHevcPreview(ICanvasResourceCreatorWithDpi ctrl, string path)
    {
        using var hevc = DecodeHevc(path, largest: false, out var found);
        if (hevc == null) return null;
        var (width, height) = WicFrame.Fit((uint)hevc.Width, (uint)hevc.Height, WicFrame.PreviewMaxSize);
        using var full = hevc.ToBitmap(ctrl);
        var preview = new CanvasRenderTarget(full.Device, width, height, 96);
        try
        {
            // Clamped edges: the filter would otherwise blend transparency into the outermost rows and columns.
            using var source = new BorderEffect { Source = full, ExtendX = CanvasEdgeBehavior.Clamp, ExtendY = CanvasEdgeBehavior.Clamp };
            using (var ds = preview.CreateDrawingSession())
                ds.DrawImage(source, new Rect(0, 0, width, height), full.Bounds, 1, CanvasImageInterpolation.HighQualityCubic);
            return new PreviewDisplayItem(preview, Origin.Disk,
                new ImageMetadata(found!.FullWidth, found.FullHeight), found.Rotation);
        }
        catch
        {
            preview.Dispose();
            throw;
        }
    }

    // A Canon HDR CR3's PRVW, or its large preview, tone-mapped to sRGB; null without one.
    private static NativeImage? DecodeHevc(string path, bool largest, out CanonHevc.Image? found)
    {
        found = path.EndsWith(".cr3", System.StringComparison.OrdinalIgnoreCase) ? CanonHevc.Read(path, largest) : null;
        if (found == null) return null;
        var image = NativeHeifWrapper.DecodePrimaryImageFromMemory(found.Heif, out _)
                    ?? throw new System.IO.InvalidDataException("libheif could not decode the CR3's HEVC image");
        try
        {
            if (image.Nclx.Transfer == PqTransfer) HdrToSdrConverter.PqToSrgb(image.Pixels, image.Width, image.Height);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private const ushort PqTransfer = 16; // ISO/IEC 23091-2 transfer_characteristics

    private static HqDisplayItem Develop(ICanvasResourceCreatorWithDpi ctrl, string path, int maxSide, CancellationToken ct)
    {
        var (image, rotation) = NativeRawWrapper.Develop(path, maxSide, ct);
        using (image)
        {
            ColorManagement.FromSrgb?.Apply(image.Pixels, image.Width, image.Height);
            return new StaticHqDisplayItem(image.ToBitmap(ctrl), Origin.Disk, rotation);
        }
    }
}
