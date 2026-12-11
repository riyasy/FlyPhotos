#nullable enable
using System;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Turns a WIC frame into a bitmap for the canvas: premultiplied BGRA8, EXIF-oriented and in sRGB, decoded to a
/// <see cref="SoftwareBitmap"/> (no managed copy of the pixels) and uploaded with <see cref="ToCanvasBitmap"/>.
/// </summary>
internal static class WicFrame
{
    /// <summary>The longest side of every preview.</summary>
    public const uint PreviewMaxSize = 800;

    private static readonly BitmapTransform Identity = new();
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>Decodes the frame at full size: by WIC's colour management, or with <paramref name="color"/> set, by
    /// that conversion instead (WIC's is off by up to 28 levels). The caller disposes the result.</summary>
    public static async Task<SoftwareBitmap> DecodeAsync(BitmapFrame frame, ColorTransform? color = null)
    {
        if (color == null) return await Decode(frame, Identity);
        SoftwareBitmap? bitmap = null;
        try
        {
            bitmap = await DecodeUnmanagedAsync(frame);
            color.Apply(bitmap);
            return bitmap;
        }
        catch (Exception ex)
        {
            // Colour never fails a decode: the usual one runs instead.
            bitmap?.Dispose();
            Logger.Warn(ex, "Colour conversion failed; decoding without it");
            return await Decode(frame, Identity);
        }
    }

    /// <summary>Decodes the frame at full size with no colour management and straight alpha, for a caller that converts
    /// it itself (<c>Layout.StraightBgra</c>, which premultiplies): converting premultiplied 8-bit loses precision.</summary>
    public static Task<SoftwareBitmap> DecodeUnmanagedAsync(BitmapFrame frame) =>
        Decode(frame, Identity, ColorManagementMode.DoNotColorManage, BitmapAlphaMode.Straight);

    /// <summary>Decodes the first frame of <paramref name="stream"/> and uploads it, converted by its own profile
    /// when colour management asks for it.</summary>
    public static async Task<CanvasBitmap> LoadAsync(ICanvasResourceCreator ctrl, IRandomAccessStream stream)
    {
        var color = ColorManagement.For(stream);
        if (color == null) return await CanvasBitmap.LoadAsync(ctrl, stream);
        using var native = DecodeNative(stream, 0, color);
        return native?.ToBitmap(ctrl) ?? await LoadConvertedAsync(ctrl, stream, color);
    }

    /// <summary>Page <paramref name="index"/> converted by <paramref name="color"/> in memory of our own, so the pixels
    /// exist once (no SoftwareBitmap). Null when it can't: decode the usual way. Leaves the stream at its start.</summary>
    public static NativeImage? DecodeNative(IRandomAccessStream stream, uint index, ColorTransform color)
    {
        NativeImage? image = null;
        try
        {
            image = NativeWic.Decode(stream, index);
            if (image != null) color.Apply(image.Pixels, image.Width, image.Height, ColorTransform.Layout.StraightBgra);
            return image;
        }
        catch (Exception ex)
        {
            image?.Dispose();
            Logger.Warn(ex, "Native decode failed; decoding through WinRT");
            return null;
        }
        finally
        {
            stream.Seek(0);
        }
    }

    /// <summary>Decodes the first frame of <paramref name="stream"/> and uploads it: by Win2D as usual, or with
    /// <paramref name="color"/> set, converted by it. The file's own profile is not read.</summary>
    public static async Task<CanvasBitmap> LoadConvertedAsync(ICanvasResourceCreator ctrl, IRandomAccessStream stream,
        ColorTransform? color)
    {
        if (color == null) return await CanvasBitmap.LoadAsync(ctrl, stream);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await DecodeAsync(await decoder.GetFrameAsync(0), color);
        return bitmap.ToCanvasBitmap(ctrl);
    }

    /// <summary>Decodes the first frame of any WIC-readable stream scaled to fit <paramref name="maxDimension"/> on
    /// its longest side, inside the decoder (the JPEG decoder scales during the IDCT), so a large source never exists
    /// at full size in memory.</summary>
    /// <returns>The decoded preview (the caller disposes it), and the full image's oriented size.</returns>
    public static async Task<(SoftwareBitmap Bitmap, uint FullWidth, uint FullHeight)> DecodeCappedAsync(
        IRandomAccessStream stream, uint maxDimension = PreviewMaxSize)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        uint fullWidth = decoder.OrientedPixelWidth, fullHeight = decoder.OrientedPixelHeight;
        // Scaled sizes are in the stored (pre-EXIF-rotation) space; oriented ones squash a quarter-turned image.
        var (width, height) = Fit(decoder.PixelWidth, decoder.PixelHeight, maxDimension);

        var frame = await decoder.GetFrameAsync(0);
        var transform = new BitmapTransform
        {
            ScaledWidth = width,
            ScaledHeight = height,
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        return (await Decode(frame, transform), fullWidth, fullHeight);
    }

    // A SoftwareBitmap, not GetPixelDataAsync: that hands back a managed LOH array per decode.
    private static async Task<SoftwareBitmap> Decode(BitmapFrame frame, BitmapTransform transform,
        ColorManagementMode colorManagement = ColorManagementMode.ColorManageToSRgb,
        BitmapAlphaMode alpha = BitmapAlphaMode.Premultiplied)
    {
        try
        {
            return await Get();
        }
        catch (Exception ex) when (ex.HResult == E_INVALIDARG)
        {
            // Temporary workaround, measured on one PC only (see docs/backlog.md): the Raw Image Extension fails
            // a CR3's first decode on a new decoder after doing the work, and the retry takes ~80 ms.
            return await Get();
        }

        IAsyncOperation<SoftwareBitmap> Get() => frame.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, alpha, transform,
            ExifOrientationMode.RespectExifOrientation, colorManagement);
    }

    private const int E_INVALIDARG = unchecked((int)0x80070057);

    /// <summary>
    /// Uploads a decoded Bgra8 frame to Win2D at 96 DPI, so its size in DIPs is its pixel size.
    /// CreateFromSoftwareBitmap would otherwise take the file's DPI (72, 300, ...), which changes the layout.
    /// </summary>
    public static unsafe CanvasBitmap ToCanvasBitmap(this SoftwareBitmap softwareBitmap, ICanvasResourceCreator resourceCreator)
    {
        if (softwareBitmap.BitmapAlphaMode == BitmapAlphaMode.Straight)
        {
            // Decoded straight and converted, which premultiplied it in place; Win2D won't take a straight bitmap.
            using var buffer = softwareBitmap.LockBuffer(BitmapBufferAccessMode.ReadWrite);
            using var reference = buffer.CreateReference();
            var plane = buffer.GetPlaneDescription(0);
            byte* pixels = PixelUpload.Bytes(reference) + plane.StartIndex;
            int row = plane.Width * 4;
            for (int y = 1; y < plane.Height && plane.Stride != row; y++) // Win2D takes packed rows
                System.Buffer.MemoryCopy(pixels + (long)y * plane.Stride, pixels + (long)y * row, row, row);
            return PixelUpload.CreateBitmap(resourceCreator, new ReadOnlySpan<byte>(pixels, row * plane.Height), plane.Width,
                plane.Height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized);
        }
        softwareBitmap.DpiX = 96;
        softwareBitmap.DpiY = 96;
        return CanvasBitmap.CreateFromSoftwareBitmap(resourceCreator, softwareBitmap);
    }

    /// <summary>
    /// An embedded thumbnail too large to keep as a preview: over twice the preview size. Some codecs return a
    /// full-size image as the thumbnail (the DNG codec gives a 48 MP ProRAW its whole image).
    /// </summary>
    public static bool IsTooLargeForThumbnail(uint width, uint height) => Math.Max(width, height) > 2 * PreviewMaxSize;

    /// <summary>The size that fits <paramref name="max"/> on the longest side, keeping the aspect ratio; never enlarged.</summary>
    public static (uint Width, uint Height) Fit(uint width, uint height, uint max)
    {
        if (width <= max && height <= max) return (width, height);
        return width >= height
            ? (max, Math.Max(1u, (uint)Math.Round(height * (max / (double)width))))
            : (Math.Max(1u, (uint)Math.Round(width * (max / (double)height))), max);
    }
}
