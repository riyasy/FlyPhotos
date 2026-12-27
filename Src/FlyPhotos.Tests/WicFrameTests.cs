using System.Runtime.InteropServices.WindowsRuntime;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Interop;
using ImageMagick;
using ImageMagick.Formats;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace FlyPhotos.Tests;

[TestClass]
public sealed class WicFrameTests
{
    [TestMethod]
    [DataRow(8256u, 5504u, 800u, 533u)]
    [DataRow(5504u, 8256u, 533u, 800u)]
    [DataRow(1024u, 1024u, 800u, 800u)]
    [DataRow(800u, 600u, 800u, 600u)]
    [DataRow(160u, 120u, 160u, 120u)]
    [DataRow(20000u, 10u, 800u, 1u)]
    public void Fit_caps_the_longest_side_and_keeps_the_aspect(uint w, uint h, uint ew, uint eh) =>
        Assert.AreEqual((ew, eh), WicFrame.Fit(w, h, 800));

    [TestMethod]
    [DataRow(160u, 120u, false)]   // EXIF thumbnail
    [DataRow(1024u, 684u, false)]  // Microsoft RAW codec thumbnail
    [DataRow(1600u, 1067u, false)]
    [DataRow(1601u, 1067u, true)]
    [DataRow(6048u, 8064u, true)]  // DNG codec: the whole 48 MP ProRAW image
    public void Only_a_thumbnail_over_twice_the_preview_size_is_scaled(uint w, uint h, bool expected) =>
        Assert.AreEqual(expected, WicFrame.IsTooLargeForThumbnail(w, h));

    [TestMethod]
    public async Task A_large_jpeg_is_decoded_at_preview_size()
    {
        var (bitmap, fw, fh) = await WicFrame.DecodeCappedAsync(await Jpeg(2400, 1200));
        using (bitmap) Assert.AreEqual((800, 400, 2400u, 1200u), (bitmap.PixelWidth, bitmap.PixelHeight, fw, fh));
    }

    [TestMethod]
    public async Task A_small_jpeg_is_decoded_as_is()
    {
        var (bitmap, fw, fh) = await WicFrame.DecodeCappedAsync(await Jpeg(160, 120));
        using (bitmap) Assert.AreEqual((160, 120, 160u, 120u), (bitmap.PixelWidth, bitmap.PixelHeight, fw, fh));
    }

    /// <summary>A portrait camera JPEG stored landscape with EXIF orientation 6 (rotate 90°) comes out upright.</summary>
    [TestMethod]
    public async Task An_exif_rotated_jpeg_is_decoded_upright()
    {
        var (bitmap, fw, fh) = await WicFrame.DecodeCappedAsync(await Jpeg(2400, 1200, orientation: 6));
        using (bitmap) Assert.AreEqual((400, 800, 1200u, 2400u), (bitmap.PixelWidth, bitmap.PixelHeight, fw, fh));
    }

    /// <summary>The stored image's top-left 300 px square lands top-right, still square: rotated, not squashed.</summary>
    [TestMethod]
    public async Task An_exif_rotated_jpeg_is_not_squashed()
    {
        var (bitmap, _, _) = await WicFrame.DecodeCappedAsync(await Jpeg(2400, 1200, orientation: 6, marker: true));
        using (bitmap)
        {
            var px = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyToBuffer(px.AsBuffer());
            int x0 = int.MaxValue, x1 = -1, y0 = int.MaxValue, y1 = -1;
            for (int y = 0; y < bitmap.PixelHeight; y++)
                for (int x = 0; x < bitmap.PixelWidth; x++)
                    if (px[(y * bitmap.PixelWidth + x) * 4 + 2] > 128)
                        (x0, x1, y0, y1) = (Math.Min(x0, x), Math.Max(x1, x), Math.Min(y0, y), Math.Max(y1, y));
            // ±3 px for JPEG bleed; squashed, the square was 200 px wide.
            Assert.AreEqual((399, 0), (x1, y0));
            Assert.AreEqual(100, x1 - x0 + 1, 3);
            Assert.AreEqual(100, y1 - y0 + 1, 3);
        }
    }

    /// <summary>The native decode (colour management's own route) orients as WinRT does, for every EXIF orientation.</summary>
    [TestMethod]
    public async Task The_native_decode_matches_winrt_in_every_orientation()
    {
        for (ushort orientation = 1; orientation <= 8; orientation++)
        {
            var stream = await Jpeg(800, 400, orientation, marker: true);
            var frame = await (await BitmapDecoder.CreateAsync(stream)).GetFrameAsync(0);
            using var winrt = await frame.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            var expected = new byte[winrt.PixelWidth * winrt.PixelHeight * 4];
            winrt.CopyToBuffer(expected.AsBuffer());
            using var native = FlyPhotos.Infra.Interop.NativeWic.Decode(stream)!;
            Assert.AreEqual((winrt.PixelWidth, winrt.PixelHeight), (native.Width, native.Height), $"orientation {orientation}");
            CollectionAssert.AreEqual(expected, native.Pixels.ToArray(), $"orientation {orientation}");
        }
    }

    /// <summary>A camera-sized portrait decodes its JPEG once: rotated under the format converter, every strip
    /// decoded the whole frame again, which never finished.</summary>
    [TestMethod]
    [Timeout(20000)]
    public async Task The_native_decode_of_a_large_portrait_decodes_once()
    {
        var stream = await Jpeg(4928, 3264, orientation: 6);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var native = FlyPhotos.Infra.Interop.NativeWic.Decode(stream)!;
        Assert.AreEqual((3264, 4928), (native.Width, native.Height));
        Assert.IsTrue(watch.ElapsedMilliseconds < 5000, $"{watch.ElapsedMilliseconds} ms");
    }

    [TestMethod]
    public async Task Sequential_jpeg_rows_preserve_pixels_across_tile_gutters()
    {
        using var stream = await Jpeg(300, TileLevel.Size * 2 + 1, rowPattern: true);
        using var expected = NativeWic.Decode(stream)!;
        using var tiles = new TileLevel(expected.Width, expected.Height);

        Assert.IsTrue(LargeImageReader.TryFillJpegRows(stream, tiles, null, CancellationToken.None));
        AssertTileRowsEqual(expected.Pixels, tiles);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Parallel_jpeg_rows_require_restarts_and_preserve_tile_gutters(bool restart)
    {
        const int width = 304, height = TileLevel.Size * 2 + 1;
        var path = Path.Combine(Path.GetTempPath(), $"fly_restart_{Guid.NewGuid():N}.jpg");
        try
        {
            using (var source = await Jpeg(width, height, rowPattern: true))
            using (var image = new MagickImage(source.AsStreamForRead()))
            {
                image.Write(path, new JpegWriteDefines
                {
                    SamplingFactor = JpegSamplingFactor.Ratio444,
                    RestartInterval = restart ? width / 8 : 0
                });
            }

            using var file = File.OpenRead(path);
            using var stream = file.AsRandomAccessStream();
            using var expected = NativeWic.Decode(stream)!;
            using var tiles = new TileLevel(width, height);
            Assert.AreEqual(restart, ParallelJpegReader.TryFill(path, tiles, null, CancellationToken.None));
            if (restart) AssertTileRowsEqual(expected.Pixels, tiles);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Parallel_tiff_rows_match_the_whole_decode_across_tile_gutters(bool alpha)
    {
        const int width = 304, height = TileLevel.Size * 2 + 1;
        var path = Path.Combine(Path.GetTempPath(), $"fly_tiff_bands_{Guid.NewGuid():N}.tif");
        try
        {
            using (var source = await Jpeg(width, height, rowPattern: true))
            using (var image = new MagickImage(source.AsStreamForRead()))
            {
                image.Depth = 8;
                image.ColorType = ColorType.TrueColor;
                if (alpha)
                {
                    image.Alpha(AlphaAction.Set);
                    image.Evaluate(Channels.Alpha, EvaluateOperator.Set, new Percentage(50));
                }
                image.Settings.Compression = CompressionMethod.LZW;
                image.Settings.SetDefine(MagickFormat.Tiff, "rows-per-strip", 2);
                image.Write(path);
            }

            using var file = File.OpenRead(path);
            using var stream = file.AsRandomAccessStream();
            Assert.IsTrue(NativeWic.SupportsTiffBands(stream));
            stream.Seek(0);
            var frame = await (await BitmapDecoder.CreateAsync(stream)).GetFrameAsync(0);
            using var bitmap = await frame.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            var expected = new byte[width * height * 4];
            bitmap.CopyToBuffer(expected.AsBuffer());
            if (alpha) Assert.AreEqual(128, expected[3], 1);
            using var tiles = new TileLevel(width, height);

            Assert.IsTrue(LargeImageReader.FillTiffRows(path, tiles, null, CancellationToken.None));
            AssertTileRowsEqual(expected, tiles);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void AssertTileRowsEqual(ReadOnlySpan<byte> expected, TileLevel tiles)
    {
        int rowBytes = tiles.Width * 4;
        for (int row = 0; row < tiles.Rows; row++)
        {
            var tile = tiles.Tile(0, row);
            for (int localY = 0; localY < TileLevel.Stride; localY++)
            {
                int y = Math.Clamp(row * TileLevel.Size + localY - TileLevel.Gutter, 0, tiles.Height - 1);
                var actual = tile.Slice((localY * TileLevel.Stride + TileLevel.Gutter) * 4, rowBytes);
                Assert.IsTrue(expected.Slice(y * rowBytes, rowBytes).SequenceEqual(actual), $"tile {row}, row {localY}");
            }
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(TileLevel.Size + 1)]
    [DataRow(TileLevel.Size * 3 + 5)]
    public void Tile_rows_copy_real_pixels_and_clamp_the_horizontal_gutters(int width)
    {
        const int height = 3;
        using var level = new TileLevel(width, height);
        var pixels = new byte[width * height * 4];
        new Random(42).NextBytes(pixels);
        var source = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(pixels);
        level.FillAll(pixels);
        for (int col = 0; col < level.Cols; col++)
        {
            var tile = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(level.Tile(col, 0));
            for (int y = 0; y < height + TileLevel.Gutter * 2; y++)
            {
                int sourceY = Math.Clamp(y - TileLevel.Gutter, 0, height - 1);
                for (int x = 0; x < TileLevel.Stride; x++)
                {
                    int sourceX = Math.Clamp(col * TileLevel.Size + x - TileLevel.Gutter, 0, width - 1);
                    Assert.AreEqual(source[sourceY * width + sourceX], tile[y * TileLevel.Stride + x]);
                }
            }
        }
    }

    [TestMethod]
    [DataRow(CompressionMethod.LZW, 2, true)]
    [DataRow(CompressionMethod.LZW, 64, false)]
    [DataRow(CompressionMethod.NoCompression, 64, true)]
    public async Task SupportsTiffBands_requires_independent_strips_or_uncompressed_data(
        CompressionMethod compression, int rowsPerStrip, bool expected)
    {
        const int width = 32, height = 64;
        var path = Path.Combine(Path.GetTempPath(), $"fly_tiff_layout_{Guid.NewGuid():N}.tif");
        try
        {
            using (var image = new MagickImage(MagickColors.SteelBlue, width, height))
            {
                image.Depth = 8;
                image.ColorType = ColorType.TrueColor;
                image.Settings.Compression = compression;
                image.Settings.SetDefine(MagickFormat.Tiff, "rows-per-strip", rowsPerStrip);
                image.Write(path);
            }

            using var file = new ImageFile(path);
            Assert.AreEqual(expected, NativeWic.SupportsTiffBands(await file.GetStreamAsync()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task TryWicIsOversized_returns_null_for_non_wic_data()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fly_not_wic_{Guid.NewGuid():N}.jpg");
        try
        {
            await File.WriteAllTextAsync(path, "not an image");
            using var file = new ImageFile(path);
            Assert.IsNull(await ImageHeaderProbe.TryWicIsOversizedAsync(file, 16384));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Network_hq_decode_releases_file_handle_immediately()
    {
        var shareDir = Environment.GetEnvironmentVariable("FLY_NETWORK_TEST_DIR");
        if (string.IsNullOrWhiteSpace(shareDir) || !Directory.Exists(shareDir))
            Assert.Inconclusive("FLY_NETWORK_TEST_DIR not set to a writable network share.");

        var path = Path.Combine(shareDir, $"fly_handle_test_{Guid.NewGuid():N}.jpg");
        try
        {
            using (var encoded = await Jpeg(64, 64))
            using (var src = encoded.AsStreamForRead())
            using (var dst = File.Create(path))
                await src.CopyToAsync(dst);

            FlyPhotos.Infra.Configuration.AppConfig.Settings = new FlyPhotos.Infra.Configuration.AppSettings();
            using var gpu = new Microsoft.Graphics.Canvas.CanvasDevice();
            using var target = new Microsoft.Graphics.Canvas.CanvasRenderTarget(gpu, 1, 1, 96);
            ImagePipeline.Initialize(target);

            var outcome = await ImagePipeline.LoadHqAsync(target, path);
            try
            {
                Assert.IsNotNull(outcome.Item);
                Assert.IsFalse(outcome.IsOversized);
            }
            finally
            {
                outcome.Item?.Release();
            }

            // ImageFile is disposed: opening the temp copy exclusively must succeed with no phantom WinRT handle.
            using var exclusive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.IsTrue(exclusive.Length > 0);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>A grey JPEG of the given size in memory, optionally with an EXIF orientation tag and a red
    /// 300 px square in its stored top-left corner.</summary>
    private static async Task<IRandomAccessStream> Jpeg(uint w, uint h, ushort orientation = 0, bool marker = false, bool rowPattern = false)
    {
        var pixels = Enumerable.Repeat((byte)128, (int)(w * h * 4)).ToArray();
        if (marker)
            for (int y = 0; y < 300; y++)
                for (int x = 0; x < 300; x++)
                    (pixels[(y * w + x) * 4], pixels[(y * w + x) * 4 + 1], pixels[(y * w + x) * 4 + 2]) = ((byte)0, (byte)0, (byte)255);
        if (rowPattern)
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    pixels[(y * w + x) * 4 + 2] = (byte)(y % 251);
        var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, w, h, 96, 96, pixels);
        if (orientation != 0)
        {
            var props = new Dictionary<string, BitmapTypedValue>
            {
                ["System.Photo.Orientation"] = new BitmapTypedValue(orientation, PropertyType.UInt16)
            };
            await encoder.BitmapProperties.SetPropertiesAsync(props);
        }
        await encoder.FlushAsync();
        stream.Seek(0);
        return stream;
    }
}
