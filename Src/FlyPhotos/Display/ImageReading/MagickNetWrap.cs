#nullable enable

using System;
using System.IO;
using System.Threading.Tasks;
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
            bitmap = Upload(resourceCreator, image, null);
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
    /// Alpha is premultiplied inside Magick, or by the colour conversion when one runs.
    /// </summary>
    public static HqDisplayItem GetHq(ICanvasResourceCreatorWithDpi d2dCanvas, string path)
    {
        using var image = new MagickImage(path);
        image.AutoOrient();
        var color = ColorManagement.Prepare(image);
        return new StaticHqDisplayItem(Upload(d2dCanvas, image, color), Origin.Disk);
    }

    private static CanvasBitmap Upload(ICanvasResourceCreator ctrl, MagickImage image, ColorTransform? color)
    {
        // A colour conversion premultiplies at full precision, so it needs straight input.
        bool hasAlpha = PrepareForExport(image, premultiply: color == null);
        using var frame = NativeImage.AllocateBgra(checked((int)image.Width), checked((int)image.Height));
        using var pixels = image.GetPixelsUnsafe();
        ExportBgra(pixels, 0, frame.Width, frame.Height, hasAlpha, frame.Pixels);
        color?.Apply(frame.Pixels, frame.Width, frame.Height, ColorTransform.Layout.StraightBgra);
        return frame.ToBitmap(ctrl);
    }

    // CMYK and Lab would export their raw channels as B, G and R, so they go to sRGB. Adding alpha to an
    // opaque image would expand Magick's float cache; no Depth = 8 pass is needed, the export scales to 8 bits.
    internal static bool PrepareForExport(MagickImage image, bool premultiply = true)
    {
        if (image.ColorSpace is not (ColorSpace.sRGB or ColorSpace.RGB or ColorSpace.scRGB or ColorSpace.Gray
            or ColorSpace.LinearGray))
            image.ColorSpace = ColorSpace.sRGB;
        if (!image.HasAlpha) return false;
        if (premultiply) image.Alpha(AlphaAction.Associate);
        return true;
    }

    // ToByteArray allocates the entire frame on the large object heap. Read Magick's Q16 HDRI cache
    // in place and write straight into the native upload or tile-row buffer.
    internal static void ExportBgra(IUnsafePixelCollection<float> pixels, int y, int width, int height,
        bool hasAlpha, Span<byte> bgra)
    {
        int channels = (int)pixels.Channels;
        // Gray shares red's slot. An extra channel can be a palette index or unused TGA alpha.
        int red = (int)pixels.GetChannelIndex(PixelChannel.Red)!.Value;
        int green = (int)(pixels.GetChannelIndex(PixelChannel.Green) ?? (uint)red);
        int blue = (int)(pixels.GetChannelIndex(PixelChannel.Blue) ?? (uint)red);
        int alpha = hasAlpha ? (int)pixels.GetChannelIndex(PixelChannel.Alpha)!.Value : -1;
        for (int row = 0; row < height; row++)
        {
            var source = pixels.GetReadOnlyArea(0, y + row, (uint)width, 1);
            var target = bgra.Slice(row * width * 4, width * 4);
            for (int x = 0, i = 0; x < target.Length; x += 4, i += channels)
            {
                target[x] = ToByte(source[i + blue]);
                target[x + 1] = ToByte(source[i + green]);
                target[x + 2] = ToByte(source[i + red]);
                target[x + 3] = alpha < 0 ? (byte)255 : ToByte(source[i + alpha]);
            }
        }

        // Q16 HDRI allows out-of-range and fractional samples. Match Magick's clamp and rounding.
        static byte ToByte(float value) => (byte)(Math.Clamp(value, 0, 65535) / 257f + 0.5f);
    }
}
