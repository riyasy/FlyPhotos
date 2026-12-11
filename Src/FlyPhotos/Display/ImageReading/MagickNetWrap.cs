#nullable enable

using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics.DirectX;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Interop;
using ImageMagick;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Display.ImageReading;

internal static class MagickNetWrap
{
    /// <summary>
    /// Fully decodes an image with ImageMagick and returns a preview resized to fit within
    /// <paramref name="maxDimension"/> on the longest side. Small images are uploaded as raw BGRA
    /// pixel buffers to avoid an encode/decode round-trip. Large images are resized and encoded
    /// to a compact JPEG stream (Q80) before being handed to Win2D.
    /// </summary>
    public static async Task<PreviewDisplayItem> GetResized(ICanvasResourceCreatorWithDpi resourceCreator, string path, uint maxDimension = 800)
    {
        using var image = new MagickImage(path);
        image.AutoOrient();

        var metadata = new ImageMetadata(image.Width, image.Height);

        CanvasBitmap bitmap;
        if (image.Width <= maxDimension && image.Height <= maxDimension)
        {
            // Small image: pixels are already decoded in memory.
            // Hand the premultiplied BGRA buffer straight to Win2D, no encode/decode round-trip.
            var pixelBytes = PrepareAndExportBgra(image, premultiply: true);
            bitmap = CanvasBitmap.CreateFromBytes(
                resourceCreator, pixelBytes,
                (int)image.Width, (int)image.Height,
                DirectXPixelFormat.B8G8R8A8UIntNormalized);
        }
        else
        {
            // Large image: resize first, then encode to a compact JPEG stream.
            // Q80 is indistinguishable from Q95 at thumbnail sizes and produces
            // a much smaller buffer for CanvasBitmap.LoadAsync to decode.
            var geometry = new MagickGeometry(maxDimension, maxDimension) { Greater = true };
            image.Resize(geometry);

            using var stream = new MemoryStream(256 * 1024); // pre-size to avoid repeated doublings
            image.Format = MagickFormat.Jpeg;
            image.Quality = 80;
            await image.WriteAsync(stream);

            using var jpeg = ClosableStream.Open(stream);
            bitmap = await CanvasBitmap.LoadAsync(resourceCreator, jpeg.Stream);
        }

        return new PreviewDisplayItem(bitmap, Origin.Disk, metadata);
    }

    /// <summary>
    /// Returns the highest-quality <see cref="HqDisplayItem"/> for an image decoded via ImageMagick.
    /// Alpha is premultiplied inside Magick before export to avoid two SoftwareBitmap copies.
    /// </summary>
    public static HqDisplayItem GetHq(ICanvasResourceCreatorWithDpi d2dCanvas, string path)
    {
        // --- 1. Decode at full resolution ---
        using var image = new MagickImage(path);
        image.AutoOrient();
        var color = ColorManagement.Prepare(image);

        // --- 2. Premultiply alpha inside Magick, then export raw BGRA pixels.
        // This avoids the two SoftwareBitmap copies that straight→premultiplied
        // conversion would otherwise require (saves ~2× full-res frame in managed memory).
        // Converted pixels stay straight until the conversion premultiplies them, at full precision.
        var pixelBytes = PrepareAndExportBgra(image, premultiply: color == null);
        color?.Apply(pixelBytes, (int)image.Width, (int)image.Height, ColorTransform.Layout.StraightBgra);

        // --- 3. Upload directly to Win2D — no SoftwareBitmap intermediaries needed ---
        var bitmap2 = CanvasBitmap.CreateFromBytes(
            d2dCanvas, pixelBytes,
            (int)image.Width, (int)image.Height,
            DirectXPixelFormat.B8G8R8A8UIntNormalized);
        return new StaticHqDisplayItem(bitmap2, Origin.Disk);
    }

    /// <summary>
    /// Readies a decoded image for the BGRA export: converts it to sRGB unless it is already sRGB-compatible
    /// (CMYK and Lab would otherwise export their raw channels as B, G and R; the old <c>MagickFormat.Bgra</c>
    /// coder did the same conversion), and premultiplies alpha inside Magick when the image has alpha (unless the caller's
    /// conversion will). Returns
    /// whether it has. An opaque image is deliberately not given an alpha channel (which would grow the pixel
    /// cache by a third), and no <c>Depth = 8</c> pass is needed: the export scales to 8 bits.
    /// </summary>
    internal static bool PrepareForExport(MagickImage image, bool premultiply = true)
    {
        if (image.ColorSpace is not (ColorSpace.sRGB or ColorSpace.RGB or ColorSpace.scRGB or ColorSpace.Gray
            or ColorSpace.LinearGray))
            image.ColorSpace = ColorSpace.sRGB;
        if (!image.HasAlpha) return false;
        if (premultiply) image.Alpha(AlphaAction.Associate);
        return true;
    }

    /// <summary>Runs <see cref="PrepareForExport"/> (which changes the image) and exports it whole as BGRA8.</summary>
    private static byte[] PrepareAndExportBgra(MagickImage image, bool premultiply)
    {
        bool hasAlpha = PrepareForExport(image, premultiply);
        using var pixels = image.GetPixelsUnsafe();
        return ExportBgra(pixels, 0, 0, image.Width, image.Height, hasAlpha)
               ?? throw new InvalidOperationException("Magick pixel export failed");
    }

    /// <summary>
    /// Exports a block of pixels as BGRA8; call <see cref="PrepareForExport"/> once first. Without alpha, the alpha bytes are forced to 255: some files (16/32-bit
    /// TGAs with attribute bits) carry alpha values that Magick reports as unused but still exports.
    /// </summary>
    internal static byte[]? ExportBgra(IUnsafePixelCollection<float> pixels, int x, int y, uint width, uint height,
        bool hasAlpha)
    {
        var bytes = pixels.ToByteArray(x, y, width, height, "BGRA");
        if (bytes != null && !hasAlpha) SetOpaque(bytes);
        return bytes;
    }

    private static void SetOpaque(byte[] bgra)
    {
        var px = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
        var vectors = MemoryMarshal.Cast<uint, Vector<uint>>(px);
        var alpha = new Vector<uint>(0xFF000000);
        for (int i = 0; i < vectors.Length; i++) vectors[i] |= alpha;
        for (int i = vectors.Length * Vector<uint>.Count; i < px.Length; i++) px[i] |= 0xFF000000;
    }
}