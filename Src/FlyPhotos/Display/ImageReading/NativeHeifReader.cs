#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Display.ImageReading;

/// <summary>HEIC and AVIF through libheif, still or animated.</summary>
internal static class NativeHeifReader
{
    /// <summary>
    /// Gets the embedded thumbnail using the high-performance native HeifDecoder. Without one, a preview scaled
    /// from a full decode, unless <paramref name="embeddedOnly"/>: then null. Records the primary image's size
    /// in <paramref name="primarySize"/> even when no embedded thumbnail exists.
    /// </summary>
    public static PreviewDisplayItem? GetEmbedded(ICanvasResourceCreatorWithDpi ctrl, string inputPath,
        out ImageSize? primarySize, bool embeddedOnly = false)
    {
        using var heifImage = NativeHeifWrapper.DecodeThumbnail(inputPath, embeddedOnly, out int pw, out int ph);
        primarySize = pw > 0 && ph > 0 ? new ImageSize(pw, ph) : null;
        if (heifImage == null) return null;

        CanvasBitmap canvasBitmap = heifImage.ToBitmap(ctrl);
        // Canon and Sony store 1620 px previews: four times the memory a cached preview needs.
        if (Math.Max(heifImage.Width, heifImage.Height) > WicFrame.PreviewMaxSize)
        {
            using var full = canvasBitmap;
            canvasBitmap = BitmapShrinker.Shrink(full.Device, full, WicFrame.PreviewMaxSize);
        }
        var metaData = new ImageMetadata(heifImage.PrimaryImageWidth, heifImage.PrimaryImageHeight);
        return new PreviewDisplayItem(canvasBitmap, Origin.Disk, metaData);
    }

    /// <summary>
    /// Gets the high-quality primary image using the high-performance native HeifDecoder.
    /// </summary>
    public static async Task<HqStepResult> GetHq(ICanvasResourceCreatorWithDpi ctrl, ImageFile file)
    {
        // 1. On a share, decode from the bytes, so an animation reuses them (one read). Locally libheif reads the path
        //    itself, with our handle closed and no copy of the file in memory.
        bool isAnimated;
        using var heifImage = (await file.GetBytesIfNetworkAsync() is { } bytes
                                  ? NativeHeifWrapper.DecodePrimaryImageFromMemory(bytes, out isAnimated)
                                  : NativeHeifWrapper.DecodePrimaryImage(file.ReleaseForPathReader(), out isAnimated))
                              ?? throw new InvalidDataException("No primary image could be decoded");

        int maxSize = ctrl.Device.MaximumBitmapSizeInPixels;
        if (heifImage.Width > maxSize || heifImage.Height > maxSize)
            return HqStepResult.Oversized(new ImageSize(heifImage.Width, heifImage.Height));

        // 2. An image sequence (an animated AVIF, .heics): AvifAnimator plays it from the file's
        //    bytes. Read before the bitmap exists, so a failed read leaves no GPU bitmap behind.
        var animationBytes = isAnimated ? await file.GetBytesAsync() : null;

        // 3. Create the Win2D bitmap directly from the native pixels.
        var color = ColorManagement.Convert(heifImage);
        var canvasBitmap = heifImage.ToBitmap(ctrl);

        // 4. Return the complete display item.
        HqDisplayItem item = animationBytes != null
            ? new AnimatedHqDisplayItem(canvasBitmap, Origin.Disk, animationBytes, ImageFormat.Avif, color)
            : new StaticHqDisplayItem(canvasBitmap, Origin.Disk);
        return HqStepResult.Decoded(item);
    }
}
