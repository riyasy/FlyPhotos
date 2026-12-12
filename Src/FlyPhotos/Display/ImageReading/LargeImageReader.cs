#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Interop;
using ImageMagick;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Decodes images larger than the GPU's maximum bitmap size into a CPU-side <see cref="TilePyramid"/>,
/// drawn by TiledImageRenderer, and uploads the pyramid's top level as the overview bitmap. WIC decodes in
/// one pass when the image fits a byte[] and in tile-row strips beyond that; Magick always goes in strips;
/// libheif only offers a whole-image decode. Which of them to try is decided by <see cref="DecoderChains"/>.
/// Cancellation (the user left the photo) is honoured between strips and pyramid levels, and surfaces as
/// <see cref="OperationCanceledException"/>.
/// </summary>
internal static class LargeImageReader
{
    /// <summary>
    /// Header-only size check (no pixel decode): WIC, then a Magick ping for what WIC can't read.
    /// Only called after a normal HQ read has failed, so normal images never pay for it. False when the
    /// size can't be read, i.e. the file is broken rather than too big.
    /// </summary>
    public static async Task<bool> IsOversizedAsync(ImageFile file, int maxSize)
    {
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(await file.GetPartialReadStreamAsync());
            return decoder.PixelWidth > maxSize || decoder.PixelHeight > maxSize;
        }
        catch (Exception) { /* not WIC-readable; try Magick */ }

        try
        {
            // A header ping: too short to need ReleaseForPathReader, which would cost the next reader a reopen.
            var info = new MagickImageInfo(file.Path);
            return info.Width > maxSize || info.Height > maxSize;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Decodes a HEIF/AVIF with native libheif. libheif returns the whole image as one RGBA buffer of at most
    /// 2 GB, so this fails (and the next decoder takes over) for a larger image.
    /// </summary>
    /// <returns>The tiled item, or null when libheif returned no pixels.</returns>
    public static TiledHqDisplayItem? DecodeHeif(ICanvasResourceCreatorWithDpi ctrl, string path, CancellationToken ct)
    {
        TileLevel? level0 = null;
        try
        {
            using (var img = NativeHeifWrapper.DecodePrimaryImage(path)) // freed once the tiles hold a copy
            {
                if (img == null) return null;
                ct.ThrowIfCancellationRequested();
                ColorManagement.Convert(img);
                level0 = new TileLevel(img.Width, img.Height);
                level0.FillAll(img.Pixels);
            }
            return ToItem(ctrl, ref level0, DirectXPixelFormat.R8G8B8A8UIntNormalized, ct);
        }
        finally
        {
            level0?.Dispose();
        }
    }

    /// <summary>
    /// Builds the pyramid, uploads its top level as the overview bitmap and wraps both in a tiled item, which
    /// then owns <paramref name="level0"/> (set to null). On failure everything built here is freed.
    /// </summary>
    private static TiledHqDisplayItem ToItem(ICanvasResourceCreatorWithDpi ctrl, ref TileLevel? level0,
        DirectXPixelFormat format, CancellationToken ct)
    {
        var pyramid = TilePyramid.Build(level0!, format, ct);
        try
        {
            var top = pyramid.Levels[^1];
            var overview = CanvasBitmap.CreateFromBytes(ctrl.Device, top.ToPackedPixels(), top.Width, top.Height,
                pyramid.Format, 96f);
            level0 = null;
            return new TiledHqDisplayItem(overview, Origin.Disk, pyramid);
        }
        catch
        {
            pyramid.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Decodes frame 0 with WIC, EXIF orientation applied and colour-managed to sRGB. One pass when the
    /// image fits a byte[], otherwise one strip per tile row.
    /// </summary>
    /// <returns>The tiled item, from a premultiplied BGRA pyramid.</returns>
    public static async Task<TiledHqDisplayItem?> DecodeWic(ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        CancellationToken ct)
    {
        var stream = await file.GetStreamAsync();
        var color = ColorManagement.For(stream);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var frame = await decoder.GetFrameAsync(0);
        TileLevel? level0 = new TileLevel((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
        try
        {
            // WIC re-decodes from the top of the file for every strip (strip n costs ~n× strip 0), so decode
            // in one pass whenever the whole image fits in one buffer. Strips only for the truly huge.
            if ((long)level0.Width * level0.Height * 4 <= Array.MaxLength)
            {
                using var pixels = await GetPixels(frame, new BitmapTransform());
                ct.ThrowIfCancellationRequested();
                FillRows(pixels, color, level0, -1, 0);
            }
            else
            {
                // O(n²) in strips; a native sequential IWICBitmapFrameDecode::CopyPixels export fixes it if these are common.
                for (var row = 0; row < level0.Rows; row++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (y0, rows) = level0.StripFor(row);
                    // Bounds are in the oriented (post-EXIF-rotation) output space.
                    var transform = new BitmapTransform
                    {
                        Bounds = new BitmapBounds { X = 0, Y = (uint)y0, Width = (uint)level0.Width, Height = (uint)rows }
                    };
                    using var strip = await GetPixels(frame, transform);
                    FillRows(strip, color, level0, row, y0);
                }
            }
            return ToItem(ctrl, ref level0, DirectXPixelFormat.B8G8R8A8UIntNormalized, ct);
        }
        finally
        {
            level0?.Dispose();
        }

        // Without a conversion of our own, WIC colour-manages to sRGB; with one, it is applied in FillRows.
        Task<SoftwareBitmap> GetPixels(BitmapFrame f, BitmapTransform transform) => f.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation,
            color == null ? ColorManagementMode.ColorManageToSRgb : ColorManagementMode.DoNotColorManage).AsTask();
    }

    /// <summary>
    /// Converts <paramref name="bitmap"/>'s rows by <paramref name="color"/> and copies them into tile-row
    /// <paramref name="row"/> (its first image row <paramref name="y0"/>), or into every tile for row -1. The pixels
    /// stay in the bitmap's native buffer: a managed copy is what the GC kept committed while Fly was idle.
    /// </summary>
    private static unsafe void FillRows(SoftwareBitmap bitmap, ColorTransform? color, TileLevel level0, int row, int y0)
    {
        using var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.ReadWrite);
        using var reference = buffer.CreateReference();
        var plane = buffer.GetPlaneDescription(0);
        byte* p = PixelUpload.Bytes(reference) + plane.StartIndex;
        int rowBytes = plane.Width * 4;
        for (int y = 1; y < plane.Height && plane.Stride != rowBytes; y++) // the tiles read packed rows
            Buffer.MemoryCopy(p + (long)y * plane.Stride, p + (long)y * rowBytes, rowBytes, rowBytes);
        var pixels = new Span<byte>(p, rowBytes * plane.Height);
        color?.Apply(pixels, plane.Width, plane.Height);
        if (row < 0) level0.FillAll(pixels);
        else level0.FillTileRow(row, pixels, y0);
    }

    /// <summary>
    /// Decodes with Magick.NET, the fallback for formats WIC can't read (PSD and others). Auto-oriented,
    /// prepared as in <see cref="MagickNetWrap.PrepareForExport"/> (sRGB, premultiplied when it has alpha), then
    /// exported as BGRA8 one tile-row strip at a time.
    /// </summary>
    public static TiledHqDisplayItem DecodeMagick(ICanvasResourceCreatorWithDpi ctrl, string path, CancellationToken ct)
    {
        using var image = new MagickImage(path);
        ct.ThrowIfCancellationRequested();
        image.AutoOrient();
        var color = ColorManagement.Prepare(image);
        bool hasAlpha = MagickNetWrap.PrepareForExport(image);
        TileLevel? level0 = new TileLevel((int)image.Width, (int)image.Height);
        try
        {
            FillMagickRows(image, level0, hasAlpha, color, ct);
            return ToItem(ctrl, ref level0, DirectXPixelFormat.B8G8R8A8UIntNormalized, ct);
        }
        finally
        {
            level0?.Dispose();
        }
    }

    private static void FillMagickRows(MagickImage image, TileLevel level, bool hasAlpha, ColorTransform? color,
        CancellationToken ct)
    {
        // Reuse one strip including both gutters, and release it before building the smaller levels.
        using var pixels = image.GetPixelsUnsafe();
        using var buffer = NativeImage.AllocateBgra(level.Width, Math.Min(level.Height, TileLevel.Stride));
        for (var row = 0; row < level.Rows; row++)
        {
            ct.ThrowIfCancellationRequested();
            var (y0, rows) = level.StripFor(row);
            var strip = buffer.Pixels[..(level.Width * rows * 4)];
            MagickNetWrap.ExportBgra(pixels, y0, level.Width, rows, hasAlpha, strip);
            color?.Apply(strip, level.Width, rows);
            level.FillTileRow(row, strip, y0);
        }
    }
}
