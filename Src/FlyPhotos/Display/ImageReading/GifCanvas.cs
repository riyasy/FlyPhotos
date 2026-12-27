using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// An animated GIF's own size, and where its first frame goes on it. WIC reports the first frame's size as the
/// image's, but that frame may cover only a part.
/// </summary>
internal readonly record struct GifCanvas(int Width, int Height, Rect FirstFrame)
{
    // A broken header can claim gigabytes, and the animator keeps three bitmaps of this size (128 MB each at the limit).
    private const long MaxPixels = 32_000_000;

    /// <summary>The first frame covers it all, as in most GIFs.</summary>
    public bool IsFilled => FirstFrame.Width >= Width && FirstFrame.Height >= Height;

    /// <summary>Reads it from the header. The first frame's size for a still GIF, or when the GIF's own is unusable.</summary>
    public static async Task<GifCanvas> ReadAsync(BitmapDecoder decoder, int maxSize)
    {
        int frameWidth = (int)decoder.PixelWidth, frameHeight = (int)decoder.PixelHeight;
        var firstFrameOnly = new GifCanvas(frameWidth, frameHeight, new Rect(0, 0, frameWidth, frameHeight));

        var (width, height) = await ReadPairAsync(decoder.BitmapContainerProperties, "/logscrdesc/Width", "/logscrdesc/Height");
        // The frame count comes last: it reads through the whole file.
        if ((width <= frameWidth && height <= frameHeight) || decoder.FrameCount < 2) return firstFrameOnly;

        var frame = await decoder.GetFrameAsync(0);
        var (left, top) = await ReadPairAsync(frame.BitmapProperties, "/imgdesc/Left", "/imgdesc/Top");
        // Some files state a size too small for their first frame; browsers grow it too.
        width = Math.Max(width, left + frameWidth);
        height = Math.Max(height, top + frameHeight);
        return width > maxSize || height > maxSize || (long)width * height > MaxPixels
            ? firstFrameOnly
            : new GifCanvas(width, height, new Rect(left, top, frameWidth, frameHeight));
    }

    /// <summary>The first frame in its place on the whole canvas, at <paramref name="scale"/>. Disposes
    /// <paramref name="firstFrame"/>.</summary>
    public CanvasBitmap Place(CanvasBitmap firstFrame, double scale = 1)
    {
        using (firstFrame)
        {
            var target = new CanvasRenderTarget(firstFrame.Device, (float)Math.Max(1, Math.Round(Width * scale)),
                (float)Math.Max(1, Math.Round(Height * scale)), 96);
            using var ds = target.CreateDrawingSession();
            ds.Clear(Colors.Transparent);
            ds.DrawImage(firstFrame, new Rect(FirstFrame.X * scale, FirstFrame.Y * scale,
                FirstFrame.Width * scale, FirstFrame.Height * scale));
            return target;
        }
    }

    /// <summary>Two 16-bit header values; 0 for one that is missing.</summary>
    private static async Task<(int, int)> ReadPairAsync(BitmapPropertiesView properties, string first, string second)
    {
        // A List, not a collection expression: WinRT can't marshal an array here.
        // ReSharper disable once UseCollectionExpression
        var values = await properties.GetPropertiesAsync(new List<string> { first, second });
        return (Value(first), Value(second));

        int Value(string key) => values.TryGetValue(key, out var v) && v.Value is ushort number ? number : 0;
    }
}
