#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Interop;
using ImageMagick;
using Microsoft.Graphics.Canvas;
using NLog;
using IRandomAccessStream = Windows.Storage.Streams.IRandomAccessStream;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Decodes images larger than the GPU's maximum bitmap size into a CPU-side <see cref="TilePyramid"/>,
/// drawn by TiledImageRenderer, and uploads the pyramid's top level as the overview bitmap. WIC decodes in
/// one pass when the image fits a byte[] and in tile-row strips beyond that. Supported TIFF and JPEG layouts decode
/// their tile rows in parallel.
/// Magick always goes in strips, and libheif only offers a whole-image decode.
/// Cancellation (the user left the photo) is honoured between strips and pyramid levels, and surfaces as
/// <see cref="OperationCanceledException"/>.
/// </summary>
internal static class LargeImageReader
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// Header-only fallback size check (no pixel decode): cached size, libjxl for a JXL or WIC for the rest, then a
    /// Magick ping.
    /// </summary>
    public static async Task<bool> IsOversizedAsync(ImageFile file, int maxSize)
    {
        if (file.Size is { IsValid: true } known) return known.IsOversized(maxSize);
        // Never WIC for a JXL: which codec would open it depends on the PC.
        if (file.Format == ImageFormat.Jxl)
        {
            if (TryProbeJxlSize(file) is { } jxlSize) return jxlSize.IsOversized(maxSize);
        }
        else if (await TryWicIsOversizedAsync(file, maxSize) is { } oversized) return oversized;

        if (TryProbeMagickSize(file) is { IsValid: true } magickSize)
            return magickSize.IsOversized(maxSize);
        return false;
    }

    /// <summary>Header-only WIC size check; null when WIC cannot open the file.</summary>
    public static async Task<bool?> TryWicIsOversizedAsync(ImageFile file, int maxSize)
    {
        try
        {
            var decoder = await file.GetWicDecoderAsync();
            return decoder.PixelWidth > maxSize || decoder.PixelHeight > maxSize;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Header-only libjxl size, recorded on <paramref name="file"/>; null when libjxl cannot read the header.</summary>
    public static ImageSize? TryProbeJxlSize(ImageFile file)
    {
        if (NativeJxlWrapper.Size(file.ReleaseForPathReader()) is not var (w, h)) return null;
        file.RecordSize(w, h);
        return new ImageSize(w, h);
    }

    /// <summary>Header-only ImageMagick ping (no pixel allocation); null when Magick cannot read the header.</summary>
    public static ImageSize? TryProbeMagickSize(ImageFile file)
    {
        try
        {
            // A header ping: too short to need ReleaseForPathReader, which would cost the next reader a reopen.
            var info = new MagickImageInfo(file.Path);
            if (info.Width == 0 || info.Height == 0 || info.Width > int.MaxValue || info.Height > int.MaxValue)
                return null;
            var size = new ImageSize((int)info.Width, (int)info.Height);
            file.RecordSize(size);
            return size;
        }
        catch (Exception)
        {
            return null;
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
    /// Decodes a JPEG XL with native libjxl straight into the level-0 tiles, so no full-image buffer exists beside
    /// them: a gigapixel JXL needs no second copy of its pixels.
    /// </summary>
    public static unsafe TiledHqDisplayItem DecodeJxl(ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        CancellationToken ct)
    {
        var path = file.ReleaseForPathReader();
        var size = file.Size is { IsValid: true } known ? known
            : TryProbeJxlSize(file) ?? throw new InvalidDataException("Not a readable JPEG XL file");
        TileLevel? level0 = new TileLevel(size.Width, size.Height);
        try
        {
            using (var info = NativeJxlWrapper.DecodeToTiles(path, level0.TileAddresses, level0.Cols, level0.Rows,
                       size.Width, size.Height, ct))
            {
                var color = ColorManagement.For(info);
                var level = level0; // the lambda can't capture level0: it is passed by ref below
                // A tile is packed Stride² pixels, gutters included, so each converts as one small image.
                if (color != null || info.StraightAlpha)
                {
                    Parallel.For(0, level.Cols * level.Rows, new ParallelOptions { CancellationToken = ct }, i =>
                    {
                        fixed (byte* p = level.Tile(i % level.Cols, i / level.Cols))
                        {
                            if (color != null)
                                color.Apply(p, TileLevel.Stride, TileLevel.Stride, TileLevel.Stride * 4,
                                    ColorTransform.Layout.StraightRgba);
                            else
                                PixelUpload.Premultiply(p, TileLevel.Stride, TileLevel.Stride, TileLevel.Stride * 4);
                        }
                    });
                }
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
        var decoder = await BitmapDecoder.CreateAsync(stream);
        TileLevel? level0 = new TileLevel((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
        try
        {
            var codecId = decoder.DecoderInformation.CodecId;
            var fitsWhole = (long)level0.Width * level0.Height * 4 <= Array.MaxLength;
            var level = level0;
            if (codecId == BitmapDecoder.TiffDecoderId && level0.Rows > 1 && !file.IsNetwork)
            {
                if (TryNativeRows(() =>
                    {
                        stream.Seek(0);
                        if (!NativeWic.SupportsTiffBands(stream, TileLevel.Size)) return false;
                        stream.Seek(0);
                        return ColorManagement.TryForNativeRows(stream, out var tiffColor) &&
                               FillTiffRows(file.ReleaseForPathReader(), level, tiffColor, ct);
                    }, file.Path, "parallel TIFF", ct))
                    return ToItem(ctrl, ref level0, DirectXPixelFormat.B8G8R8A8UIntNormalized, ct);
            }

            if (!fitsWhole && codecId == BitmapDecoder.JpegDecoderId)
            {
                ColorTransform? jpegColor = null;
                if (TryNativeRows(() =>
                    {
                        stream.Seek(0);
                        return ColorManagement.TryForNativeRows(stream, out jpegColor);
                    }, file.Path, "JPEG profile", ct))
                {
                    if (level.Rows > 1 && !file.IsNetwork &&
                        TryNativeRows(() => NativeWic.HasIdentityOrientation(stream) &&
                            ParallelJpegReader.TryFill(file.ReleaseForPathReader(), level, jpegColor, ct),
                            file.Path, "parallel JPEG", ct))
                        return ToItem(ctrl, ref level0, DirectXPixelFormat.B8G8R8A8UIntNormalized, ct);

                    var jpegStream = await file.GetStreamAsync();
                    if (TryNativeRows(() => TryFillJpegRows(jpegStream, level, jpegColor, ct), file.Path, "sequential JPEG", ct))
                        return ToItem(ctrl, ref level0, DirectXPixelFormat.B8G8R8A8UIntNormalized, ct);
                }
            }

            var fallbackStream = await file.GetStreamAsync();
            if (!ReferenceEquals(stream, fallbackStream))
                decoder = await BitmapDecoder.CreateAsync(fallbackStream);
            stream = fallbackStream;
            var color = ColorManagement.For(stream);
            var frame = await decoder.GetFrameAsync(0);
            // WIC re-decodes from the top of the file for every strip (strip n costs ~n× strip 0), so decode
            // in one pass whenever the whole image fits in one buffer. Strips only for the truly huge.
            if (fitsWhole)
            {
                using var pixels = await GetPixels(frame, new BitmapTransform());
                ct.ThrowIfCancellationRequested();
                FillRows(pixels, color, level0, -1, 0);
            }
            else
            {
                // WinRT revisits earlier rows when a format or orientation needs nonsequential access.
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

            Task<SoftwareBitmap> GetPixels(BitmapFrame f, BitmapTransform transform) => f.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation,
                color == null ? ColorManagementMode.ColorManageToSRgb : ColorManagementMode.DoNotColorManage).AsTask();
        }
        finally
        {
            level0?.Dispose();
        }
    }

    private static bool TryNativeRows(Func<bool> attempt, string path, string reader, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return attempt();
        }
        catch (Exception ex) when (CanRetryNativeRead(ex))
        {
            ct.ThrowIfCancellationRequested();
            Logger.Warn(ex, "{0} fast path failed for {1}; trying the next reader", reader, path);
            return false;
        }
    }

    private static bool CanRetryNativeRead(Exception ex) => ex switch
    {
        AggregateException aggregate => aggregate.Flatten().InnerExceptions.All(CanRetryNativeRead),
        TypeInitializationException { InnerException: { } cause } => CanRetryNativeRead(cause),
        IOException or InvalidDataException or UnauthorizedAccessException or ExternalException or ArgumentException => true,
        _ => false
    };

    internal static bool FillTiffRows(string path, TileLevel level, ColorTransform? color, CancellationToken ct)
    {
        // Independent WIC decoders can seek to TIFF strips without sharing a file position.
        FillRowsInParallel(level, color, ct, (y, count, pixels) =>
            NativeWic.DecodeTiffBand(path, level.Width, y, count, pixels));
        return true;
    }

    internal static void FillRowsInParallel(TileLevel level, ColorTransform? color, CancellationToken ct,
        NativeWic.CopyRows decodeBand)
    {
        // Each worker holds a decoded strip (up to hundreds of MiB) until it finishes its rows.
        const int maxWorkers = 4;
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = maxWorkers };
        int maxRows = Math.Min(level.Height, TileLevel.Stride);
        int rowBytes = checked(level.Width * 4);
        Parallel.For(0, level.Rows, options, () => NativeImage.AllocateBgra(level.Width, maxRows),
            (row, _, buffer) =>
            {
                var (y, count) = level.StripFor(row);
                var pixels = buffer.Pixels[..(rowBytes * count)];
                decodeBand(y, count, pixels);
                ct.ThrowIfCancellationRequested();
                color?.ApplyBand(pixels, level.Width, count);
                level.FillTileRow(row, pixels, y);
                return buffer;
            },
            buffer => buffer.Dispose());
    }

    internal static bool TryFillJpegRows(IRandomAccessStream stream, TileLevel level, ColorTransform? color,
        CancellationToken ct)
    {
        stream.Seek(0);
        return NativeWic.WithJpegRows(stream, level.Width, copyRows =>
        {
            using var buffer = NativeImage.AllocateBgra(level.Width, Math.Min(level.Height, TileLevel.Stride));
            var rowBytes = level.Width * 4;
            var nextY = 0;
            for (var row = 0; row < level.Rows; row++)
            {
                ct.ThrowIfCancellationRequested();
                var (y0, rows) = level.StripFor(row);
                var newRows = y0 + rows - nextY;
                if (newRows > 0)
                {
                    var pixels = buffer.Pixels.Slice((nextY - y0) * rowBytes, newRows * rowBytes);
                    copyRows(nextY, newRows, pixels);
                    color?.Apply(pixels, level.Width, newRows);
                }
                level.FillTileRow(row, buffer.Pixels, y0);
                nextY += newRows;

                // Carry the already-decoded gutter rows into the next strip to keep reads strictly forward.
                if (row + 1 < level.Rows)
                {
                    var (nextStart, _) = level.StripFor(row + 1);
                    buffer.Pixels.Slice((nextStart - y0) * rowBytes, (nextY - nextStart) * rowBytes)
                        .CopyTo(buffer.Pixels);
                }
            }
        });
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
