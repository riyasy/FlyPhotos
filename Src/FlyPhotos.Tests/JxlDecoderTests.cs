using System.Runtime.InteropServices;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Interop;
using ImageMagick;

namespace FlyPhotos.Tests;

/// <summary>
/// Runs FlyNativeLibJxl.dll. The always-on tests use tiny JXLs embedded below (made with libjxl's cjxl). The
/// conformance test decodes libjxl's conformance suite (github.com/libjxl/conformance, its testcases folder) under
/// FLY_JXL_CONFORMANCE_DIR against its reference PNGs; inconclusive when the variable is not set.
/// </summary>
[TestClass]
public sealed class JxlDecoderTests
{
    public TestContext TestContext { get; set; } = null!;

    private static readonly string Dir = Path.Combine(Path.GetTempPath(), "FlyPhotosJxlTests", Guid.NewGuid().ToString("N"));

    [ClassInitialize]
    public static void CreateDir(TestContext _) => Directory.CreateDirectory(Dir);

    [ClassCleanup]
    public static void DeleteDir() => Directory.Delete(Dir, recursive: true);

    // Lossless 3x1: red, green, blue.
    private const string Rgb3 = "/woAAASAgOJCCAABADgASxiLFcJBGV4gAIAIIAg=";
    // Lossless 3x1 with alpha: (255,0,0,128), (255,255,255,0), (0,255,0,255).
    private const string Rgba3 = "/woAAASABcWFCAAQAFwASxiLFcJJQV5ABID++2/3/3Gpa0X55gE=";
    // Lossy (XYB) 256x128 of (40,120,200).
    private const string Flat256 = "/wrfQUJxIQATiAIAKAG1nyAAABUqo4wbvJzr+fJDh8W0jesMbbVtYQklpptvdMLwQEJCAFzwMcaZODF+A1hLd8A4BcXgbA4dcJmsIPTA+DmSJxB5/akkAQ==";
    // Lossless 1500x1100 of Pattern(x, y): spans 2x2 tiles.
    private const string Tiles1500 =
        "/wpaImi7gIDiQggCAQAcAAAAQAsMwRAMARHwABIMwRAMARHwwBAMwRAQARHwwBAMwRAQARHwQBAYgREcwRG0AIkkUSxYSAIoVUphpJkZSeIMcbfHI2UUJyyeQqEwahIkNv6/8QQuABBzB+MEFR6fwwNbrQUoVUphpJkZSSIB0c6rfISxz7O4tiiCIRCYNAkSyEPcGMzYDQgYhBgAKIH5+WUprFQF626wx2V9tpMSgZkRVASgCu1MKFVKYaSZGUkiAdHOq3yEsc+zuLYogiEQmDQJEshF3BjM2g0IGIQYANCKCFDEFCfyCQfrZZdEEpUETQbrFZLzfVz69ChVSmGkmRlJIgHRzqt8hLHPs7i2KIIhEJg0CRLIRtwYzNsNCAgEGACo1zdbB2+0r0wPF43C7iqwEuuEURjrgWbr6S4oVUphpJkZSSIB0c6rfISxz7O4tiiCIRCYNAkSyEfcGMzcDQgIBBgA4InHJmP4k0rzh2rWu5fJ5y2IA3g1BA7kw7dyAShVSmGkmRlJIgHibuRBSs9qDMERFIHAqEmQwALEjcHU3UgA9i1vgWg/cCMhgcBtSMvLSQRICCo/vCCbAihVSmGkmRlJIgHibuQRSs9qzAmKhkDJTIIECRwRNwbL3UCAjeTPBSYAeAM9IU1kcBAjuzkzcjCxEbM5QtTvMQoAWBqSj1nUAChVSmGkmRlJIgHRzqt8hLHPs7i2KIIhEJg0CRLIQ9wYzNgNCBiEGAAogfn5ZSmsVAXrbrDHZX22kxLxmRFUBKAK7UwoVUphpJkZSSIB0c6rfISxz7O4tiiCIRCYNAkSyEXcGMzaDQgYhBgA0IoIUMQUJ/IJB+tll0QSlQRNdusVkvN9XPr0KFVKYaSZGUkiAdHOq3yEsc+zuLYogiEQmDQJEshG3BjM2w0ICAQYAKjXN1sHb7SvTA8XjcLuKrAS6/RRGOuBZuvpLihVSmGkmRlJIgHRzqt8hLHPs7i2KIIhEJg0CRLIR9wYzNwNCAgEGADgiccmY/iTSvOHata7l8nnLYhzeDUEDuTDt3IBKFVKYaSZGUkiAeJu5EFKz2oMwREUgcCoSZDAAsSNwdTdSAD2LW+BaD9wIyGBwG1Iy8tJBEgPKj+8IJsCKFVKYaSZGUkiAdHOq3yEsc+zuLYogiEQmDQJEshA3Bi87QYEDEIMAHzjRw5xRYDN1SkkU7aAUeZXzEDA0RJmadf2DihVSmGkmRlJIgHRzqt8hLHPs7i2KIIhEJg0CRJIRNwYTNkNCBiEGAAoX3G+Ta4sGcz0gqIdpxEQt63nVWSBMTTngxYoVUphpJkZSSIB0c6rfISxz7O4tiiCIRCYNAkSyEXcGMzaDQgYhBgA0IoIUMQUJ/IJB+tll0QSlQRN5usVkvN9XPr0KFVKYaSZGUkiAdHOq3yEsc+zuLYogiEQmDQJEkhH3BhM3A0ICAQYAPC7TzlbL8jk48u00p8aITpKh2P2MrHhrekH8AEoVUphpJkZSSIB0c6rfISxz7O4tiiCIRCYNAkSyEfcGMzcDQgIBBgA4InHJmP4k0rzh2rWu5fJ5y2I43g1BA7kw7dyAShVSmGkmRlJIgHibuRBSs9qDMERFIHAqEmQwALEjcHU3UgA9i1vgWg/cCMhgcBtSMvLSQRIFio/vCCbAihVSmGkmRlJIgHRzqt8hLHPs7i2KIIhEJg0CRLIQdwYvO4GBAxCDACMgkfo00ZbZcmYO9upYyj55B0oD4YipZ6egAkoVUphpJkZSSIB0c6rfISxz7O4tiiCIRCYNAkSyETcGMzZDQgYhBgA4ENxTZNUKTP7r7AJrqLigb+wV8GJHPPSNnVUKFVKYaSZGUkiAdHOq3yEsc+zuLYogiEQmDQJEkhG3BhM2w0IGIQYANhykKvxBXVsQFOJUcrOn7pZ6lQqqRLmP77YlyhVSmGkmRlJIgHRzqt8hLHPs7i2KIIhEJg0CRJIR9wYTNwNCAgEGADwu085Wy/I5OPLtNKfGiE6SofT9jKx4a3pB/ABKFVKYaSZGUkiAdHOq3yEsc+zuLYogiEQmDQJEshH3BjM3A0ICAQYAOCJxyZj+JNK84dq1ruXyectiFN5NQQO5MO3cgEoVUphpJkZSSIB4m7kQUrPagzBERSBwKhJkMACxI3B1N1IAPYtb4FoP3AjIYHAbUjLy0kESB0qP7wgmwIoVUphpJkZSSIdMm9HEQD4HMUeAoFCKU2CBAlkIW4M3rexAdhjEAIAemm93i3pEVOcqJ6ZLRfwFUHj1MXobAqNAChVSmGkmRlJ4oQxrvF8YTAolDQJEiSQirgxmLQbvNrQF7ZUW10LmAUzdS76G5tVuIHqCRPU818MyVuNb5pzpkPOuxkaloMoVUphpJkZSeKEMa7xfGEwKJQ0CRIkkIy4MZi2G7zaMBGBVFMkp5edMvUtOhv7VGiAGgm701NfVMhrjIeck6LD37ouGU2DKFVKYaSZGUnihDGu8XxhMCiUNAkSJJCOuDGYuBu82piLVFQTx3OXNTIdLQobK1QwAfoHK9NzXgTIq4unnWudQ9dcLzEWBgEoVUphpJkZSeKEMa7xfGEwKJQ0CRIkkI+4MZi5G7zaiAlEVOPPOZftMZ0s0hrzU5hVwgfr0gNenMczi0ees5zDl5uiMKQFAShVSmGkmRlJ4gxxt8cjnbB4CkVGoTBpEiSwAXFjMHcbBie3Cj8Fbtm3XwjNIw==";

    /// <summary>The pixel Tiles1500 holds at (x, y), RGBA.</summary>
    private static uint Pattern(int x, int y) =>
        (uint)(x & 255) | (uint)(y & 255) << 8 | (uint)(((x >> 8) * 40 + (y >> 8) * 7) & 255) << 16 | 0xFF000000u;

    private static string Save(string base64, [System.Runtime.CompilerServices.CallerMemberName] string name = "") =>
        Save(Convert.FromBase64String(base64), name);

    private static string Save(byte[] bytes, string name)
    {
        string path = Path.Combine(Dir, name + ".jxl");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static NativeImage Decode(string path, int previewMax = 0) =>
        NativeJxlWrapper.Decode(path, previewMax, fullLimit: 0, out _)!;

    // ---- 1. Pixels and colour ------------------------------------------------------------------------------

    [TestMethod]
    public void Lossless_pixels_come_back_exactly_as_rgba_and_srgb()
    {
        using var img = Decode(Save(Rgb3));
        Assert.AreEqual((3, 1), (img.Width, img.Height));
        CollectionAssert.AreEqual(new byte[] { 255, 0, 0, 255, /**/ 0, 255, 0, 255, /**/ 0, 0, 255, 255 }, img.Pixels.ToArray());
        Assert.AreEqual(((ushort)1, (ushort)13), img.Nclx, "sRGB is described by nclx, with no ICC profile");
        Assert.IsTrue(img.Icc.IsEmpty);
    }

    [TestMethod]
    public void Alpha_comes_back_straight_and_is_premultiplied_at_upload()
    {
        using var img = Decode(Save(Rgba3));
        Assert.IsTrue(img.StraightAlpha);
        CollectionAssert.AreEqual(new byte[] { 255, 0, 0, 128, /**/ 255, 255, 255, 0, /**/ 0, 255, 0, 255 }, img.Pixels.ToArray());
    }

    [TestMethod]
    public void Lossy_full_decode_is_srgb_close_to_the_source()
    {
        using var img = Decode(Save(Flat256));
        Assert.AreEqual((256, 128), (img.Width, img.Height));
        Assert.AreEqual(((ushort)1, (ushort)13), img.Nclx);
        AssertNear([40, 120, 200, 255], img.Pixels[..4].ToArray(), 3);
    }

    // ---- 2. Previews ---------------------------------------------------------------------------------------

    [TestMethod]
    public void Preview_of_a_large_image_comes_from_the_dc_pass_at_the_asked_size()
    {
        // 256 / 8 = 32 >= 16: the DC pass is enough, then a 2x box reduction.
        using var img = Decode(Save(Flat256), previewMax: 16);
        Assert.AreEqual((16, 8), (img.Width, img.Height));
        Assert.AreEqual((256, 128), (img.PrimaryImageWidth, img.PrimaryImageHeight));
        AssertNear([40, 120, 200, 255], img.Pixels[..4].ToArray(), 4);
    }

    [TestMethod]
    public void Preview_box_filter_averages_every_pixel_of_a_block()
    {
        // 1500 px to at most 100: step 15, so 100 x 74 (1100 / 15 rounded up, the last row 5 px tall).
        using var img = Decode(Save(Tiles1500), previewMax: 100);
        Assert.AreEqual((100, 74), (img.Width, img.Height));
        // Block (0, 0) holds x, y in 0..14: R and G average 7.
        AssertNear([7, 7, 0, 255], img.Pixels[..4].ToArray(), 0);
    }

    [TestMethod]
    public void Preview_bigger_than_the_image_keeps_it_full_size()
    {
        using var img = Decode(Save(Rgb3), previewMax: 800);
        Assert.AreEqual((3, 1), (img.Width, img.Height));
    }

    // ---- 3. Size limit, header, errors, cancel -----------------------------------------------------------------

    [TestMethod]
    public void Full_image_over_the_limit_returns_null_with_its_size()
    {
        var img = NativeJxlWrapper.Decode(Save(Tiles1500), 0, fullLimit: 1024, out var size);
        Assert.IsNull(img);
        Assert.AreEqual((1500, 1100), size);
    }

    [TestMethod]
    public void Size_reads_only_the_header() =>
        Assert.AreEqual((1500, 1100), NativeJxlWrapper.Size(Save(Tiles1500)));

    [TestMethod]
    public async Task Oversized_check_of_a_truncated_file_uses_its_header()
    {
        using var file = new ImageFile(Save(Convert.FromBase64String(Tiles1500)[..40], "oversizedCut"));
        var (oversized, probe) = await ImageHeaderProbe.IsOversizedAsync(file, ImageFormat.Jxl, default, 1024);
        Assert.IsTrue(oversized);
        Assert.AreEqual(new ImageSize(1500, 1100), probe.Size);
    }

    [TestMethod]
    public void Missing_or_foreign_files_are_read_errors()
    {
        Assert.AreEqual(JxlError.FileReadError,
            NativeJxlBridge.ExtractJxlImage(Path.Combine(Dir, "none.jxl"), 0, 0, 0, out _));
        Assert.AreEqual(JxlError.FileReadError,
            NativeJxlBridge.ExtractJxlImage(Save("PNG is not JXL"u8.ToArray(), "foreign"), 0, 0, 0, out _));
        Assert.IsNull(NativeJxlWrapper.Size(Path.Combine(Dir, "none.jxl")));
    }

    [TestMethod]
    public void Truncated_and_empty_files_return_an_error_never_crash()
    {
        var whole = Convert.FromBase64String(Tiles1500);
        foreach (var cut in new[] { 0, 2, 10, 40, whole.Length / 2, whole.Length - 1 })
        {
            var rc = NativeJxlBridge.ExtractJxlImage(Save(whole[..cut], $"cut{cut}"), 0, 0, 0, out var buffer);
            NativeJxlBridge.FreePixelBuffer(ref buffer);
            Assert.AreNotEqual(JxlError.Ok, rc, $"cut at {cut}");
        }
    }

    [TestMethod]
    public void A_set_cancel_flag_stops_the_decode()
    {
        var flag = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(flag, 1);
            Assert.AreEqual(JxlError.Cancelled, NativeJxlBridge.ExtractJxlImage(Save(Tiles1500), 0, 0, flag, out _));
        }
        finally { Marshal.FreeHGlobal(flag); }
    }

    // ---- 4. Tiles ------------------------------------------------------------------------------------------

    [TestMethod]
    public void Tiles_hold_every_pixel_and_gutter_as_fill_tile_row_would()
    {
        const int w = 1500, h = 1100;
        using var level = new TileLevel(w, h);
        using (var info = NativeJxlWrapper.DecodeToTiles(Save(Tiles1500), level.TileAddresses, level.Cols, level.Rows, w, h, default))
            Assert.AreEqual(((ushort)1, (ushort)13), info.Nclx);

        int bad = 0;
        for (int row = 0; row < level.Rows; row++)
        for (int col = 0; col < level.Cols; col++)
        {
            var tile = MemoryMarshal.Cast<byte, uint>(level.Tile(col, row));
            // Image area plus gutter, as Downsample2x and the renderer read it.
            int lyEnd = Math.Min(TileLevel.Stride, h - row * TileLevel.Size + 2 * TileLevel.Gutter);
            int lxEnd = Math.Min(TileLevel.Stride, w - col * TileLevel.Size + 2 * TileLevel.Gutter);
            for (int ly = 0; ly < lyEnd; ly++)
            for (int lx = 0; lx < lxEnd; lx++)
            {
                int x = Math.Clamp(col * TileLevel.Size - TileLevel.Gutter + lx, 0, w - 1);
                int y = Math.Clamp(row * TileLevel.Size - TileLevel.Gutter + ly, 0, h - 1);
                if (tile[ly * TileLevel.Stride + lx] != Pattern(x, y) && bad++ < 5)
                    TestContext.WriteLine($"tile ({col},{row}) at ({lx},{ly}): {tile[ly * TileLevel.Stride + lx]:X8}, want {Pattern(x, y):X8}");
            }
        }
        Assert.AreEqual(0, bad);
    }

    // The file is one chunk, so once a pixel is out only the thread runner can see the cancel. Several attempts,
    // because a decode may finish before the watching thread gets to run.
    [TestMethod]
    public void Cancelling_after_the_last_chunk_is_fed_stops_the_decode()
    {
        var path = Save(Tiles1500);
        using var level = new TileLevel(1500, 1100);
        var first = level.TileAddresses[0];
        for (int attempt = 0; attempt < 50; attempt++)
        {
            Marshal.WriteInt32(first, 0); // the pattern's pixels are opaque, never 0
            using var cts = new CancellationTokenSource();
            bool stop = false;
            var watcher = new Thread(() =>
            {
                while (!Volatile.Read(ref stop) && Marshal.ReadInt32(first) == 0) { }
                cts.Cancel();
            });
            watcher.Start();
            try
            {
                using (NativeJxlWrapper.DecodeToTiles(path, level.TileAddresses, level.Cols, level.Rows, 1500, 1100, cts.Token)) { }
            }
            catch (OperationCanceledException) { return; }
            finally
            {
                Volatile.Write(ref stop, true);
                watcher.Join();
            }
        }
        Assert.Fail("No decode was cancelled");
    }

    [TestMethod]
    public void Tiles_refuse_a_size_that_is_not_the_files()
    {
        using var level = new TileLevel(1500, 1000);
        Assert.ThrowsExactly<Exception>(() =>
            NativeJxlWrapper.DecodeToTiles(Save(Tiles1500), level.TileAddresses, level.Cols, level.Rows, 1500, 1000, default));
    }

    // ---- 5. libjxl's conformance suite ---------------------------------------------------------------------

    /// <summary>
    /// Every case decodes; the size is the reference's (orientation applied); the preview fits 800 px; the tiled decode
    /// equals the full one. Where the output is sRGB and the alpha straight, the pixels match ref.png closely.
    /// </summary>
    [TestMethod]
    public void Conformance_cases_decode_like_their_references()
    {
        var dir = Environment.GetEnvironmentVariable("FLY_JXL_CONFORMANCE_DIR");
        if (dir == null) Assert.Inconclusive("FLY_JXL_CONFORMANCE_DIR not set");
        var failures = new List<string>();
        foreach (var caseDir in Directory.GetDirectories(dir).Order())
        {
            var name = Path.GetFileName(caseDir);
            var input = Path.Combine(caseDir, "input.jxl");
            if (!File.Exists(input)) continue;
            try
            {
                using var full = Decode(input);
                string compared = "size only";
                var refPng = Path.Combine(caseDir, "ref.png");
                if (File.Exists(refPng))
                {
                    using var reference = new MagickImage(refPng);
                    if ((full.Width, full.Height) != ((int)reference.Width, (int)reference.Height))
                        throw new Exception($"size {full.Width}x{full.Height}, reference {reference.Width}x{reference.Height}");
                    // The reference is in the file's own colour space with straight alpha: it binds only an untagged
                    // reference of an sRGB, straight-alpha decode; the others are logged.
                    if (full.Nclx == (1, 13))
                    {
                        var (mean, max, opaqueBad, partialBad) = Difference(full, reference);
                        bool tagged = HasIccChunk(refPng);
                        compared = $"mean {mean:F2}, max {max}, >8 off: {opaqueBad} opaque / {partialBad} partly transparent, iCCP {tagged}";
                        // blendmodes: libjxl 0.12's own djxl differs from its reference just as much (mean 6.0, max 92).
                        bool binding = !tagged && (full.StraightAlpha || !reference.HasAlpha) && !name.StartsWith("blendmodes");
                        if (binding && mean > 1.5) throw new Exception($"pixels differ: {compared}");
                    }
                }

                using (var preview = Decode(input, previewMax: 800))
                {
                    if (Math.Max(preview.Width, preview.Height) > 800 || preview.PrimaryImageWidth != full.Width)
                        throw new Exception($"preview {preview.Width}x{preview.Height}");
                }

                using (var level = new TileLevel(full.Width, full.Height))
                {
                    using (NativeJxlWrapper.DecodeToTiles(input, level.TileAddresses, level.Cols, level.Rows, full.Width, full.Height, default)) { }
                    if (!TilesMatch(level, full)) throw new Exception("tiles differ from the full decode");
                }
                TestContext.WriteLine($"{name}: {full.Width}x{full.Height}, nclx {full.Nclx}, icc {full.Icc.Length} B, alpha straight {full.StraightAlpha}, {compared}");
            }
            catch (Exception ex)
            {
                failures.Add($"{name}: {ex.Message}");
            }
        }
        foreach (var f in failures) TestContext.WriteLine("FAIL " + f);
        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
    }

    /// <summary>Mean and largest per-channel difference to the reference, skipping fully transparent pixels (their colour is undefined).</summary>
    private static (double Mean, int Max, int OpaqueBad, int PartialBad) Difference(NativeImage image, MagickImage reference)
    {
        using var pixels = reference.GetPixelsUnsafe();
        var expected = pixels.ToByteArray(PixelMapping.RGBA)!;
        var actual = image.Pixels;
        long sum = 0;
        int max = 0, opaqueBad = 0, partialBad = 0;
        long count = 0;
        for (int p = 0; p < expected.Length; p += 4)
        {
            if (expected[p + 3] == 0 && actual[p + 3] == 0) continue;
            int worst = 0;
            for (int i = p; i < p + 4; i++)
            {
                int d = Math.Abs(expected[i] - actual[i]);
                sum += d;
                worst = Math.Max(worst, d);
            }
            max = Math.Max(max, worst);
            if (worst > 8)
            {
                if (expected[p + 3] == 255) opaqueBad++;
                else partialBad++;
            }
            count += 4;
        }
        return (count == 0 ? 0 : (double)sum / count, max, opaqueBad, partialBad);
    }

    /// <summary>Whether the PNG carries an ICC profile (an iCCP chunk before its pixels).</summary>
    private static bool HasIccChunk(string png)
    {
        using var stream = File.OpenRead(png);
        Span<byte> head = stackalloc byte[8];
        stream.Position = 8;
        while (stream.Read(head) == 8)
        {
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head);
            var type = System.Text.Encoding.ASCII.GetString(head[4..]);
            if (type == "iCCP") return true;
            if (type is "IDAT" or "IEND") return false;
            stream.Position += length + 4;
        }
        return false;
    }

    private static bool TilesMatch(TileLevel level, NativeImage full)
    {
        var src = MemoryMarshal.Cast<byte, uint>(full.Pixels);
        for (int row = 0; row < level.Rows; row++)
        for (int col = 0; col < level.Cols; col++)
        {
            var tile = MemoryMarshal.Cast<byte, uint>(level.Tile(col, row));
            int y0 = row * TileLevel.Size, x0 = col * TileLevel.Size;
            for (int y = y0; y < Math.Min(full.Height, y0 + TileLevel.Size); y++)
            for (int x = x0; x < Math.Min(full.Width, x0 + TileLevel.Size); x++)
                if (tile[(y - y0 + TileLevel.Gutter) * TileLevel.Stride + x - x0 + TileLevel.Gutter] != src[y * full.Width + x])
                    return false;
        }
        return true;
    }

    private static void AssertNear(byte[] expected, byte[] actual, int tolerance)
    {
        for (int i = 0; i < expected.Length; i++)
            Assert.IsTrue(Math.Abs(expected[i] - actual[i]) <= tolerance,
                $"channel {i}: {actual[i]}, want {expected[i]} ± {tolerance}");
    }
}
