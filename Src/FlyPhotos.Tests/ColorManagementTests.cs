using System.Buffers.Binary;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

/// <summary>
/// Colour management (#86): the profile parsing and transform on their own, then each HQ reader end to end on the
/// patch fixtures (TestData/Color/readme.txt), against the sRGB values the patches were made from.
/// </summary>
[TestClass]
public sealed class ColorManagementTests
{
    private static readonly (byte R, byte G, byte B)[] PatchSrgb = [(255, 0, 0), (0, 255, 0), (0, 0, 255), (128, 128, 128), (230, 120, 40)];
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "TestData", "Color");

    private static RgbSpace Space(string icc) => RgbSpace.FromIcc(File.ReadAllBytes(Path.Combine(Dir, icc)))!;

    [TestInitialize]
    public void Setup() => AppConfig.Settings = new AppSettings { ColorManagement = true };

    [TestCleanup]
    public void Cleanup() => AppConfig.Settings = new AppSettings();

    // --- Profiles ---

    [TestMethod]
    [DataRow("sRGB-v4.icc")]
    [DataRow("sRGB-v2-nano.icc")]
    public void An_srgb_profile_needs_no_conversion(string icc) =>
        Assert.IsNull(ColorTransform.Create(Space(icc), RgbSpace.Srgb));

    /// <summary>Display P3 has sRGB's curve: only the colorants tell it apart (a name like "DCI-P3 D65 Gamut with
    /// sRGB Transfer" would not).</summary>
    [TestMethod]
    [DataRow("DisplayP3-v4.icc")]
    [DataRow("DisplayP3-v2-micro.icc")]
    [DataRow("AdobeCompat-v2.icc")]
    public void A_wide_gamut_profile_is_converted(string icc) =>
        Assert.IsNotNull(ColorTransform.Create(Space(icc), RgbSpace.Srgb));

    [TestMethod]
    public void A_grey_profile_is_not_converted() =>
        Assert.IsNull(RgbSpace.FromIcc(File.ReadAllBytes(Path.Combine(Dir, "sGrey-v4.icc"))));

    [TestMethod]
    public void A_lut_profile_is_not_converted()
    {
        // Without its colorant tags a profile is LUT-only as far as the matrix/TRC engine is concerned.
        var icc = File.ReadAllBytes(Path.Combine(Dir, "DisplayP3-v4.icc"));
        for (int i = 0; i + 4 <= icc.Length; i++)
            if (icc.AsSpan(i, 4).SequenceEqual("rXYZ"u8)) icc[i] = (byte)'x';
        Assert.IsNull(RgbSpace.FromIcc(icc));
    }

    [TestMethod]
    public void A_cmyk_profile_is_not_converted()
    {
        var swop = Path.Combine(Environment.SystemDirectory, @"spool\drivers\color\RSWOP.icm");
        if (!File.Exists(swop)) Assert.Inconclusive("no CMYK profile installed");
        Assert.IsNull(RgbSpace.FromIcc(File.ReadAllBytes(swop)));
    }

    [TestMethod]
    public void A_malformed_profile_is_none_and_never_throws()
    {
        var good = File.ReadAllBytes(Path.Combine(Dir, "DisplayP3-v4.icc"));
        Assert.IsNull(RgbSpace.FromIcc([]));
        Assert.IsNull(RgbSpace.FromIcc(good[..100]));
        Assert.IsNull(RgbSpace.FromIcc(good[..200]), "tags point past the end");
        var badTagCount = (byte[])good.Clone();
        badTagCount[128] = 0xFF; // 4 billion tags
        Assert.IsNotNull(RgbSpace.FromIcc(badTagCount), "the count is capped by the bytes there are");
        var noSignature = (byte[])good.Clone();
        noSignature[36] = 0;
        Assert.IsNull(RgbSpace.FromIcc(noSignature));
    }

    // --- The transform ---

    [TestMethod]
    public void The_srgb_tables_round_trip_every_code()
    {
        var decode = RgbSpace.Srgb.DecodeLuts()[0];
        var encode = RgbSpace.Srgb.EncodeLuts()[0];
        for (int c = 0; c < 256; c++)
            Assert.AreEqual(c, encode[(int)(decode[c] * (ColorTransform.LinearSteps - 1) + 0.5f)], $"code {c}");
    }

    /// <summary>Over a grid of every channel value, against the same conversion done in doubles: the float matrix
    /// and the 14-bit table lose at most one level.</summary>
    [TestMethod]
    [DataRow("DisplayP3-v4.icc")]
    [DataRow("AdobeCompat-v2.icc")]
    public void The_transform_matches_the_exact_math_to_one_level(string icc)
    {
        var source = Space(icc);
        var (toXyz, fromXyz) = (source.ToXyz(), RgbSpace.Srgb.FromXyz());
        var decode = source.DecodeLuts();
        var px = new byte[18 * 18 * 18 * 4];
        int n = 0;
        for (int r = 0; r < 256; r += 15)
            for (int g = 0; g < 256; g += 15)
                for (int b = 0; b < 256; b += 15, n += 4)
                    (px[n], px[n + 1], px[n + 2], px[n + 3]) = ((byte)b, (byte)g, (byte)r, 255);
        var original = (byte[])px.Clone();
        Apply(ColorTransform.Create(source, RgbSpace.Srgb)!, px, px.Length / 4, 1);

        for (int i = 0; i < px.Length; i += 4)
        {
            double[] linear = [decode[0][original[i + 2]], decode[1][original[i + 1]], decode[2][original[i]]];
            double[] xyz = [Mul(toXyz, 0, linear), Mul(toXyz, 1, linear), Mul(toXyz, 2, linear)];
            for (int c = 0; c < 3; c++)
            {
                double l = Math.Clamp(Mul(fromXyz, c, xyz), 0, 1);
                double encoded = l <= 0.0031308 ? 12.92 * l : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055;
                Assert.AreEqual(Math.Round(encoded * 255), px[i + 2 - c], 1, $"pixel {i / 4} channel {c}");
            }
        }

        static double Mul(double[] m, int row, double[] v) => m[row * 3] * v[0] + m[row * 3 + 1] * v[1] + m[row * 3 + 2] * v[2];
    }

    [TestMethod]
    public void Grey_stays_grey()
    {
        byte[] px = [128, 128, 128, 255];
        Apply(ColorTransform.Create(Space("DisplayP3-v4.icc"), RgbSpace.Srgb)!, px, 1, 1);
        CollectionAssert.AreEqual(new byte[] { 128, 128, 128, 255 }, px);
    }

    [TestMethod]
    public void Partial_alpha_converts_the_colour_and_keeps_the_alpha()
    {
        var p3 = ColorTransform.Create(Space("DisplayP3-v4.icc"), RgbSpace.Srgb)!;
        byte[] opaque = [40, 120, 230, 255];
        byte[] half = [20, 60, 115, 128]; // the same colour, premultiplied by 128/255
        byte[] clear = [0, 0, 0, 0];
        Apply(p3, opaque, 1, 1);
        Apply(p3, half, 1, 1);
        Apply(p3, clear, 1, 1);
        Assert.AreEqual(128, half[3]);
        for (int c = 0; c < 3; c++) Assert.AreEqual(opaque[c] * 128 / 255.0, half[c], 2, $"channel {c}");
        CollectionAssert.AreEqual(new byte[4], clear);
    }

    /// <summary>Straight in, premultiplied out, at full precision: a P3 green whose red lands near 0 in sRGB, where
    /// un-premultiplying would have cost ~7 levels (P19). Colour under alpha 0 comes out 0.</summary>
    [TestMethod]
    public void Straight_bgra_comes_out_premultiplied_at_full_precision()
    {
        var p3 = ColorTransform.Create(Space("DisplayP3-v4.icc"), RgbSpace.Srgb)!;
        byte[] opaque = [76, 251, 117, 255], half = [76, 251, 117, 128], clear = [76, 251, 117, 0];
        p3.Apply(opaque, 1, 1);
        p3.Apply(half, 1, 1, ColorTransform.Layout.StraightBgra);
        p3.Apply(clear, 1, 1, ColorTransform.Layout.StraightBgra);
        Assert.AreEqual(128, half[3]);
        for (int c = 0; c < 3; c++) Assert.AreEqual(opaque[c] * 128 / 255.0, half[c], 1, $"channel {c}");
        CollectionAssert.AreEqual(new byte[4], clear);
    }

    /// <summary>Several parallel bands, and a stride wider than the row: padding is never written.</summary>
    [TestMethod]
    public void Every_row_is_converted_and_the_padding_is_left_alone()
    {
        const int width = 3, height = 200, stride = width * 4 + 8;
        var px = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++) (px[y * stride + x * 4], px[y * stride + x * 4 + 3]) = (200, 255);
            for (int k = width * 4; k < stride; k++) px[y * stride + k] = 0xAB;
        }
        Apply(ColorTransform.Create(RgbSpace.Srgb, Space("DisplayP3-v4.icc"))!, px, width, height, stride);
        for (int y = 0; y < height; y++)
        {
            Assert.AreNotEqual(200, px[y * stride], $"row {y} converted");
            for (int k = width * 4; k < stride; k++) Assert.AreEqual(0xAB, px[y * stride + k], $"row {y} padding");
        }
    }

    /// <summary>Opaque runs, partial and zero alpha, row tails, every layout: four at a time as one by one.</summary>
    [TestMethod]
    [DataRow(37, (int)ColorTransform.Layout.PremultipliedBgra)]
    [DataRow(37, (int)ColorTransform.Layout.StraightBgra)]
    [DataRow(37, (int)ColorTransform.Layout.StraightRgba)]
    public void The_vector_path_matches_the_scalar_one(int width, int layoutIndex) // the enum is internal
    {
        var layout = (ColorTransform.Layout)layoutIndex;
        const int height = 9;
        var rng = new Random(86);
        var px = new byte[width * height * 4];
        rng.NextBytes(px);
        for (int n = 0; n < px.Length / 4; n++)
        {
            int a = n % 7 == 5 ? 0 : n % 11 == 3 ? rng.Next(1, 255) : 255;
            for (int c = 0; c < 3; c++) px[n * 4 + c] = (byte)(px[n * 4 + c] * a / 255);
            px[n * 4 + 3] = (byte)a;
        }
        var p3 = ColorTransform.Create(Space("DisplayP3-v4.icc"), RgbSpace.Srgb)!;
        var scalar = (byte[])px.Clone();
        p3.Apply(scalar, 1, width * height, layout); // rows under four pixels never take the vector path
        p3.Apply(px, width, height, layout);
        for (int i = 0; i < px.Length; i++) Assert.AreEqual(scalar[i], px[i], 1, $"byte {i}");
    }

    // --- Readers, end to end ---

    [TestMethod]
    [DataRow("p3-v4.jpg", 2)]
    [DataRow("p3-v2.jpg", 2)]
    [DataRow("adobe-v2.jpg", 2)]
    [DataRow("adobe-exif.jpg", 2)] // a camera's Adobe RGB mode: no profile, EXIF uncalibrated + Interop R03
    [DataRow("rec2020-v4.jpg", 2)]
    [DataRow("prophoto-v4.jpg", 14)] // ProPhoto in 8 bits: every exact method, GPU Best too, lands here (study §4)
    [DataRow("p3-v4.png", 2)]
    [DataRow("p3-v4-alpha.png", 4)] // un-premultiplying the sample at alpha 128 costs ±2
    [DataRow("p3-v4.tif", 2)]
    [DataRow("p3-v4.webp", 21)] // lossy: the encode is the floor (study §9.2)
    [DataRow("p3-v4.avif", 6)] // lossy, and libheif's YCbCr → RGB
    [DataRow("p3-v4-3pages.tif", 2)] // page 1; the page renderer converts each page by its own profile
    [DataRow("p3-v4.tif", 2, true)] // Magick, by the profile Magick reads
    public async Task A_tagged_image_shows_its_true_colours(string file, int tolerance, bool magick = false)
    {
        var patches = await HqPatches(file, magick);
        for (int i = 0; i < PatchSrgb.Length; i++)
            AssertNear(PatchSrgb[i], patches[i], tolerance, $"{file} patch {i}");
    }

    [TestMethod]
    [DataRow("adobe-exif.jpg", false, false)]
    [DataRow("adobe-exif.jpg", true, true)]
    [DataRow("adobe-v2.jpg", false, true)]
    public async Task Native_bands_use_embedded_profiles_and_respect_the_adobe_exif_setting(
        string filename, bool enabled, bool converts)
    {
        AppConfig.Settings.ColorManagement = enabled;
        using var image = new ImageFile(Path.Combine(Dir, filename));
        Assert.IsTrue(ColorManagement.TryForNativeRows(await image.GetStreamAsync(), out var color));
        Assert.AreEqual(converts, color != null);
    }

    [TestMethod]
    public async Task Every_page_of_a_tiff_has_its_own_conversion()
    {
        using var image = new ImageFile(Path.Combine(Dir, "p3-v4-3pages.tif"));
        var stream = await image.GetStreamAsync();
        for (uint page = 0; page < 3; page++) Assert.IsNotNull(ColorManagement.For(stream, page), $"page {page}");
    }

    /// <summary>LittleCMS by the profile (none here: US Web Coated SWOP) instead of Magick's naive CMYK → RGB.</summary>
    [TestMethod]
    public async Task Magick_converts_cmyk_through_a_profile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fly_cmyk_{Guid.NewGuid():N}.tif");
        using (var red = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 320, 64))
        {
            red.ColorSpace = ImageMagick.ColorSpace.CMYK; // naively: 0, 100%, 100%, 0
            await red.WriteAsync(path, ImageMagick.MagickFormat.Tiff);
        }
        try
        {
            var on = (await HqPatches(path, magick: true))[0];
            AppConfig.Settings = new AppSettings();
            var off = (await HqPatches(path, magick: true))[0];
            AssertNear((255, 0, 0), off, 1, "off: Magick's naive conversion");
            AssertNear((237, 28, 36), on, 8, "on: SWOP red as sRGB");
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>WIC reads no profile from a GIF (its ICCRGBG1 block), so a tagged GIF shows as sRGB.</summary>
    [TestMethod]
    public async Task A_gif_profile_is_not_read()
    {
        using var image = new ImageFile(Path.Combine(Dir, "p3-v4.gif"));
        Assert.IsNull(ColorManagement.For(await image.GetStreamAsync()));
    }

    /// <summary>The animator gives every frame the reader's conversion (here sRGB → P3, as for a P3 monitor), so its
    /// frame 1 looks like the reader's first frame when it takes over.</summary>
    [TestMethod]
    public async Task An_animation_frame_is_converted_like_the_readers_first_frame()
    {
        var toP3 = ColorTransform.Create(RgbSpace.Srgb, Space("DisplayP3-v4.icc"))!;
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(Dir, "p3-v4-anim.gif"));
        using var stream = FlyPhotos.Infra.Interop.ClosableStream.Open(bytes);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream.Stream);
        using var first = await WicFrame.DecodeAsync(await decoder.GetFrameAsync(0), toP3);
        using var plain = await WicFrame.DecodeAsync(await decoder.GetFrameAsync(0));

        using var animator = await FlyPhotos.Display.Animators.GifAnimator.CreateAsync(bytes, ctrl, toP3);
        await animator.UpdateAsync(TimeSpan.Zero);
        using var surface = new CanvasRenderTarget(TestGpu.Device, animator.PixelWidth, animator.PixelHeight, 96);
        using (var ds = surface.CreateDrawingSession()) ds.DrawImage(animator.Surface);

        var actual = surface.GetPixelBytes();
        CollectionAssert.AreEqual(Bytes(first), actual);
        CollectionAssert.AreNotEqual(Bytes(plain), actual, "converted");
    }

    /// <summary>Converted APNG frames share one patch texture: each frame, the later ones too, shows converted.</summary>
    [TestMethod]
    public async Task Every_apng_frame_is_converted()
    {
        var toP3 = ColorTransform.Create(RgbSpace.Srgb, Space("DisplayP3-v4.icc"))!;
        Windows.UI.Color[] colours = [Windows.UI.Color.FromArgb(255, 230, 120, 40), Windows.UI.Color.FromArgb(255, 40, 120, 230)];
        var bytes = await Display.ClosableStreamTests.Apng(colours[0], colours[1]); // 40 × 30, 100 ms a frame
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        using var animator = await FlyPhotos.Display.Animators.PngAnimator.CreateAsync(bytes, ctrl, toP3);
        using var surface = new CanvasRenderTarget(TestGpu.Device, 40, 30, 96);
        for (int i = 0; i < colours.Length; i++)
        {
            await animator.UpdateAsync(TimeSpan.FromMilliseconds(50 + 100 * i));
            using (var ds = surface.CreateDrawingSession()) ds.DrawImage(animator.Surface);
            var px = surface.GetPixelBytes();
            var expected = new byte[] { colours[i].B, colours[i].G, colours[i].R, 255 };
            toP3.Apply(expected, 1, 1);
            int o = (15 * 40 + 20) * 4;
            AssertNear((expected[2], expected[1], expected[0]), (px[o + 2], px[o + 1], px[o]), 1, $"frame {i}");
        }
    }

    /// <summary>A colour-converted sub-region APNG frame is drawn at its own size, though the texture it is in is canvas-sized.</summary>
    [TestMethod]
    public async Task A_colour_converted_apng_sub_region_frame_uses_patch_dimensions()
    {
        var toP3 = ColorTransform.Create(RgbSpace.Srgb, Space("DisplayP3-v4.icc"))!;
        var bg = Windows.UI.Color.FromArgb(255, 230, 120, 40);
        var patch = Windows.UI.Color.FromArgb(255, 40, 120, 230);
        var bytes = PngBytes.BuildPng(PngBytes.Ihdr(40, 30), PngBytes.Actl(2),
            PngBytes.Fctl(0, 40, 30, 0, 0, 10, 100, 0, 0), PngBytes.Chunk("IDAT", PngBytes.Pixels([bg.R, bg.G, bg.B], 40, 30)),
            PngBytes.Fctl(1, 10, 10, 15, 10, 10, 100, 0, 0), PngBytes.Fdat(2, PngBytes.Pixels([patch.R, patch.G, patch.B], 10, 10)),
            PngBytes.Chunk("IEND", []));

        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        using var animator = await FlyPhotos.Display.Animators.PngAnimator.CreateAsync(bytes, ctrl, toP3);
        await animator.UpdateAsync(TimeSpan.FromMilliseconds(150));

        using var surface = new CanvasRenderTarget(TestGpu.Device, 40, 30, 96);
        using (var ds = surface.CreateDrawingSession()) ds.DrawImage(animator.Surface);
        var px = surface.GetPixelBytes();

        byte[] expBg = [bg.B, bg.G, bg.R, 255];
        byte[] expPatch = [patch.B, patch.G, patch.R, 255];
        toP3.Apply(expBg, 1, 1);
        toP3.Apply(expPatch, 1, 1);

        int outer = (5 * 40 + 5) * 4;
        int inner = (15 * 40 + 20) * 4; // inside (15..24, 10..19)
        int edge = (19 * 40 + 24) * 4;  // bottom-right corner of the 10×10 patch
        AssertNear((expBg[2], expBg[1], expBg[0]), (px[outer + 2], px[outer + 1], px[outer]), 1, "outside patch");
        AssertNear((expPatch[2], expPatch[1], expPatch[0]), (px[inner + 2], px[inner + 1], px[inner]), 1, "inside patch");
        AssertNear((expPatch[2], expPatch[1], expPatch[0]), (px[edge + 2], px[edge + 1], px[edge]), 1, "patch corner");
    }

    /// <summary>nclx names primaries; the spaces stand in for the profiles of the same name.</summary>
    [TestMethod]
    public async Task The_nclx_spaces_match_their_profiles()
    {
        using var image = new ImageFile(Path.Combine(Dir, "rec2020-v4.jpg"));
        var rec2020 = RgbSpace.FromIcc(FlyPhotos.Infra.Interop.NativeWic.FromImage(await image.GetStreamAsync()).Icc!)!;
        AssertColorants(Space("DisplayP3-v4.icc"), RgbSpace.FromNclx(12, 13)!);
        AssertColorants(rec2020, RgbSpace.FromNclx(9, 1)!);
        Assert.AreSame(RgbSpace.Srgb, RgbSpace.FromNclx(1, 13));
        Assert.AreSame(RgbSpace.Srgb, RgbSpace.FromNclx(0, 0), "no nclx profile");
        Assert.IsNull(RgbSpace.FromNclx(9, 16), "PQ");
        Assert.IsNull(RgbSpace.FromNclx(9, 18), "HLG");

        static void AssertColorants(RgbSpace expected, RgbSpace actual)
        {
            for (int i = 0; i < 9; i++) Assert.AreEqual(expected.ToXyz()[i], actual.ToXyz()[i], 0.002, $"colorant {i}");
        }
    }

    [TestMethod]
    public void The_builtin_adobe_rgb_matches_its_profile() =>
        Assert.IsTrue(RgbSpace.AdobeRgb.SameAs(Space("AdobeCompat-v2.icc")));

    /// <summary>libheif and rawler hand over RGBA with straight alpha: the same colour in the other channel order,
    /// premultiplied for Win2D.</summary>
    [TestMethod]
    public void Straight_rgba_converts_like_bgra_and_comes_out_premultiplied()
    {
        var p3 = ColorTransform.Create(Space("DisplayP3-v4.icc"), RgbSpace.Srgb)!;
        byte[] bgra = [40, 120, 230, 255];
        byte[] rgba = [230, 120, 40, 128];
        Apply(p3, bgra, 1, 1);
        p3.Apply(rgba, 1, 1, ColorTransform.Layout.StraightRgba);
        static byte Half(byte c) => (byte)((c * 128 + 127) / 255);
        CollectionAssert.AreEqual(new byte[] { Half(bgra[2]), Half(bgra[1]), Half(bgra[0]), 128 }, rgba);
    }

    [TestMethod]
    public async Task A_jpeg_xl_profile_is_read_by_wic()
    {
        (byte R, byte G, byte B)[] patches = [];
        try
        {
            patches = await HqPatches("p3-v4.jxl");
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x88982F50)) // WINCODEC_ERR_COMPONENTNOTFOUND
        {
            Assert.Inconclusive("no JPEG XL codec installed");
        }
        for (int i = 0; i < PatchSrgb.Length; i++) AssertNear(PatchSrgb[i], patches[i], 3, $"patch {i}");
    }

    /// <summary>Off: the reader runs its usual code, which shows the P3 values as if they were sRGB.</summary>
    [TestMethod]
    public async Task Off_leaves_a_tagged_jpeg_as_it_always_was()
    {
        var on = await HqPatches("p3-v4.jpg");
        AppConfig.Settings = new AppSettings();
        var off = await HqPatches("p3-v4.jpg");
        Assert.IsTrue(Math.Abs(off[0].R - on[0].R) + Math.Abs(off[0].G - on[0].G) > 20, "the red patch differs");
    }

    [TestMethod]
    [DataRow("untagged.jpg")]
    [DataRow("srgb-v4.jpg")]
    [DataRow("untagged.webp")]
    [DataRow("uncalibrated.jpg")] // EXIF uncalibrated without Interop R03 names no space
    [DataRow("not-an-image.jpg")]
    public async Task An_srgb_untagged_or_unreadable_file_takes_the_usual_path(string file)
    {
        using var image = new ImageFile(Path.Combine(Dir, file));
        var stream = await image.GetStreamAsync();
        Assert.IsNull(ColorManagement.For(stream));
        Assert.AreEqual(0ul, stream.Position, "the stream is back at the start");
    }

    /// <summary>libheif reports the profile with the pixels: none, or an sRGB nclx, leaves them alone.</summary>
    [TestMethod]
    public void An_untagged_avif_needs_no_conversion()
    {
        using var img = FlyPhotos.Infra.Interop.NativeHeifWrapper.DecodePrimaryImage(Path.Combine(Dir, "untagged.avif"));
        Assert.IsTrue(img.Icc.IsEmpty);
        Assert.IsNull(ColorManagement.Convert(img));
    }

    [TestMethod]
    public async Task Off_never_reads_the_profile()
    {
        AppConfig.Settings = new AppSettings();
        using var image = new ImageFile(Path.Combine(Dir, "p3-v4.jpg"));
        var stream = await image.GetStreamAsync();
        Assert.IsNull(ColorManagement.For(stream));
    }

    /// <summary>A monitor without a usable profile (here: no monitor at all) falls back to sRGB.</summary>
    [TestMethod]
    public async Task The_monitor_target_falls_back_to_srgb()
    {
        AppConfig.Settings = new AppSettings { ColorManagement = true, UseMonitorProfile = true };
        ColorManagement.SetTarget(0, windowsManagesColor: false);
        try
        {
            var patches = await HqPatches("p3-v4.jpg");
            AssertNear(PatchSrgb[0], patches[0], 3, "converted to sRGB");
            Assert.IsNull(ColorManagement.FromSrgb, "sRGB pixels need nothing");
        }
        finally
        {
            ColorManagement.SetTarget(0, windowsManagesColor: true);
        }
    }

    /// <summary>A display event that changes nothing (brightness, SDR white level) re-decodes nothing.</summary>
    [TestMethod]
    public void Setting_the_same_target_again_is_no_change()
    {
        AppConfig.Settings = new AppSettings { ColorManagement = true, UseMonitorProfile = true };
        try
        {
            ColorManagement.SetTarget((byte[]?)null);
            Assert.IsTrue(ColorManagement.SetTarget(0, windowsManagesColor: false), "first target");
            Assert.IsFalse(ColorManagement.SetTarget(0, windowsManagesColor: false), "same again");
        }
        finally
        {
            ColorManagement.SetTarget((byte[]?)null);
        }
    }

    /// <summary>Q13: a RAW's embedded preview is Adobe RGB when the camera was in that mode, by each maker's rule.
    /// FLY_RAW_COLOR_DIR: the corpus's raw_modern (too big to commit); the `_adobe_`/`_srgb_` files say their mode.</summary>
    [TestMethod]
    public void A_raw_preview_takes_the_cameras_colour_space()
    {
        var dir = Environment.GetEnvironmentVariable("FLY_RAW_COLOR_DIR");
        if (dir == null) Assert.Inconclusive("FLY_RAW_COLOR_DIR not set");
        var raws = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Where(ModeNamed).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".nef" or ".arw" or ".cr2" or ".cr3" or ".rw2" or ".raf" or ".orf" or ".dng" or ".pef" or ".rwl").ToArray();
        static bool Adobe(string raw) => Path.GetFileName(raw).Contains("_adobe_");
        Assert.IsTrue(raws.Any(Adobe) && !raws.All(Adobe));
        foreach (var raw in raws) Assert.AreEqual(Adobe(raw), ColorManagement.ForRawPreview(raw) != null, raw);
    }

    // The colour-check RAWs among raw.pixls.us files: their names carry the camera's colour mode.
    internal static bool ModeNamed(string path) =>
        Path.GetFileName(path).Contains("_adobe_") || Path.GetFileName(path).Contains("_srgb_");

    /// <summary>Q13 end to end: an Adobe-mode RAW's preview HQ comes out more saturated through each RAW reader, an
    /// sRGB-mode one unchanged. FLY_RAW_COLOR_DIR as above.</summary>
    [TestMethod]
    [DataRow("wic")]
    [DataRow("rawler")]
    [DataRow("libraw")]
    public async Task A_raw_preview_hq_is_converted_by_the_cameras_colour_space(string reader)
    {
        var dir = Environment.GetEnvironmentVariable("FLY_RAW_COLOR_DIR");
        if (dir == null) Assert.Inconclusive("FLY_RAW_COLOR_DIR not set");
        foreach (var (file, adobe) in new[] { (@"Sony_ILCE-6400\a6400_adobe_landscape.arw", true), (@"Sony_ILCE-6400\a6400_srgb_landscape.arw", false) })
        {
            var path = Path.Combine(dir, file);
            AppConfig.Settings = new AppSettings { DecodeRawData = false };
            var off = await PreviewChroma(path, reader);
            AppConfig.Settings = new AppSettings { ColorManagement = true, DecodeRawData = false };
            var on = await PreviewChroma(path, reader);
            if (adobe) Assert.IsTrue(on > off * 1.15, $"{file}: chroma {off:F1} off, {on:F1} on");
            else Assert.AreEqual(off, on, $"{file}: unchanged");
        }
    }

    // Mean max-min over a sample of the preview's pixels; channel order doesn't matter to it.
    private static async Task<double> PreviewChroma(string path, string reader)
    {
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        using var image = new ImageFile(path);
        HqDisplayItem item = reader switch
        {
            "wic" => (await WicReader.GetHq(ctrl, image, isRaw: true)).Item!,
            "libraw" => await NativeRawReader.GetHq(ctrl, path, CancellationToken.None),
            _ => RawlerWrapper.GetHq(ctrl, path)!
        };
        try
        {
            var px = item.Bitmap.GetPixelBytes();
            long sum = 0, n = 0;
            for (int i = 0; i + 3 < px.Length; i += 4 * 97, n++)
                sum += Math.Max(px[i], Math.Max(px[i + 1], px[i + 2])) - Math.Min(px[i], Math.Min(px[i + 1], px[i + 2]));
            return sum / (double)n;
        }
        finally
        {
            item.Release();
        }
    }

    [TestMethod]
    public async Task A_raw_preview_with_a_profile_of_its_own_is_converted_by_it()
    {
        const string noRaw = @"C:\no\such.nef"; // the RAW rule then says sRGB
        using var p3 = new ImageFile(Path.Combine(Dir, "p3-v4.jpg"));
        var preview = await p3.GetStreamAsync();
        Assert.IsNotNull(ColorManagement.ForRawPreview(preview, noRaw));
        Assert.AreEqual(0ul, preview.Position, "the preview is back at the start");
        using var untagged = new ImageFile(Path.Combine(Dir, "untagged.jpg"));
        Assert.IsNull(ColorManagement.ForRawPreview(await untagged.GetStreamAsync(), noRaw));

        AppConfig.Settings = new AppSettings();
        Assert.IsNull(ColorManagement.ForRawPreview(preview, noRaw), "colour management off");
        Assert.IsNull(ColorManagement.ForRawPreview(noRaw), "colour management off");
    }

    // --- LUT profiles (Windows' engine) and the monitor target ---

    [TestMethod]
    public void An_hdr_profile_is_not_converted()
    {
        var icc = File.ReadAllBytes(Path.Combine(Dir, "DisplayP3-v4.icc"));
        Assert.IsTrue(RgbSpace.IsRgbProfile(icc));
        int tag = icc.AsSpan().IndexOf("wtpt"u8), data = (int)BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(tag + 4));
        "cicp"u8.CopyTo(icc.AsSpan(tag)); // a cicp tag: BT.2020 primaries, PQ transfer
        icc[data + 8] = 9;
        icc[data + 9] = 16;
        Assert.IsFalse(RgbSpace.IsRgbProfile(icc));
        Assert.IsNull(RgbSpace.FromIcc(icc));
    }

    /// <summary>Windows' engine against ours on matrix profiles: the same conversion within its precision (worst
    /// in dark, out-of-gamut colours), and the alpha bytes untouched.</summary>
    [TestMethod]
    public void Windows_engine_converts_like_ours()
    {
        var wcs = ColorTransform.Create(File.ReadAllBytes(Path.Combine(Dir, "DisplayP3-v4.icc")), SystemSrgb())!;
        var ours = ColorTransform.Create(Space("DisplayP3-v4.icc"), RgbSpace.Srgb)!;
        foreach (var layout in Enum.GetValues<ColorTransform.Layout>())
        {
            var px = new byte[18 * 18 * 18 * 4 + 4];
            int n = 0;
            for (int r = 0; r < 256; r += 15)
                for (int g = 0; g < 256; g += 15)
                    for (int b = 0; b < 256; b += 15, n += 4)
                        (px[n], px[n + 1], px[n + 2], px[n + 3]) = ((byte)b, (byte)g, (byte)r, 255);
            (px[n], px[n + 1], px[n + 2], px[n + 3]) = (20, 60, 100, 128); // partial alpha
            var theirs = (byte[])px.Clone();
            wcs.Apply(theirs, px.Length / 4, 1, layout);
            ours.Apply(px, px.Length / 4, 1, layout);
            long sum = 0;
            for (int i = 0; i < px.Length; i++)
            {
                Assert.AreEqual(px[i], theirs[i], i % 4 == 3 ? 0 : 24, $"{layout} byte {i}");
                sum += Math.Abs(px[i] - theirs[i]);
            }
            Assert.IsTrue(sum < px.Length, $"{layout}: mean difference under 1");
        }
    }

    /// <summary>Over 1 MP the bands run in parallel on one WCS transform: the result is the same as row by row,
    /// and transparent pixels stay all zero.</summary>
    [TestMethod]
    public void Windows_engine_runs_in_parallel_bands()
    {
        var wcs = ColorTransform.Create(File.ReadAllBytes(Path.Combine(Dir, "DisplayP3-v4.icc")), SystemSrgb())!;
        const int width = 1100, height = 1000;
        var px = new byte[width * height * 4];
        for (int i = 0; i < px.Length; i += 4)
            (px[i], px[i + 1], px[i + 2], px[i + 3]) = ((byte)(i * 7), (byte)(i * 13), (byte)(i * 3), (byte)(i % 3 == 0 ? 0 : 255));
        for (int i = 0; i < px.Length; i += 4) if (px[i + 3] == 0) (px[i], px[i + 1], px[i + 2]) = (0, 0, 0);
        var rows = (byte[])px.Clone();
        wcs.Apply(px, width, height);
        for (int y = 0; y < height; y++) wcs.Apply(rows.AsSpan(y * width * 4, width * 4), width, 1);
        CollectionAssert.AreEqual(rows, px);
        for (int i = 0; i < px.Length; i += 4)
            if (px[i + 3] == 0) Assert.AreEqual(0, px[i] | px[i + 1] | px[i + 2], $"pixel {i / 4}");
    }

    [TestMethod]
    public async Task A_lut_profile_is_converted_by_windows()
    {
        var lut = LutProfile(Space("DisplayP3-v4.icc"));
        Assert.IsTrue(RgbSpace.IsRgbProfile(lut) && RgbSpace.FromIcc(lut) == null, "only Windows' engine reads it");
        var path = Path.Combine(Path.GetTempPath(), $"fly_lut_{Guid.NewGuid():N}.png");
        using (var image = new ImageMagick.MagickImage(Path.Combine(Dir, "p3-v4.png")))
        {
            image.RemoveProfile("icc"); // so the new one is attached, not converted to
            image.SetProfile(new ImageMagick.ColorProfile(lut));
            await image.WriteAsync(path);
        }
        try
        {
            var patches = await HqPatches(path);
            // Windows' precision in a dark channel at the gamut edge (unconverted, red would be 234,51,35).
            for (int i = 0; i < PatchSrgb.Length; i++) AssertNear(PatchSrgb[i], patches[i], 26, $"patch {i}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A Display P3 monitor: untagged pixels arrive as the P3 file's own values, and the P3 file needs no
    /// conversion. A LUT-only monitor profile, which Windows' engine rejects too, leaves sRGB.</summary>
    [TestMethod]
    public async Task A_monitor_profile_is_the_target()
    {
        AppConfig.Settings = new AppSettings();
        var p3Values = await HqPatches("p3-v4.jpg"); // off: the file's P3 values, unconverted
        AppConfig.Settings = new AppSettings { ColorManagement = true, UseMonitorProfile = true };
        ColorManagement.SetTarget(File.ReadAllBytes(Path.Combine(Dir, "DisplayP3-v4.icc")));
        try
        {
            var patches = await HqPatches("untagged.jpg");
            for (int i = 0; i < PatchSrgb.Length; i++) AssertNear(p3Values[i], patches[i], 2, $"patch {i}");
            using var image = new ImageFile(Path.Combine(Dir, "p3-v4.jpg"));
            Assert.IsNull(ColorManagement.For(await image.GetStreamAsync()), "already in the target space");

            var lutOnly = LutProfile(Space("DisplayP3-v4.icc"));
            "mntr"u8.CopyTo(lutOnly.AsSpan(12));
            ColorManagement.SetTarget(lutOnly);
            Assert.IsNull(ColorManagement.FromSrgb, "sRGB");
        }
        finally
        {
            ColorManagement.SetTarget(null);
        }
    }

    /// <summary>WIC converts CMYK by its profile in every colour mode; the monitor target takes that sRGB on.</summary>
    [TestMethod]
    [DataRow(".jpg")]
    [DataRow(".tif")] // WIC's CMYK TIFF red differs from its JPEG's at the gamut edge, so only the monitor step is checked
    public async Task A_cmyk_file_reaches_the_monitor_profile(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"fly_cmyk_{Guid.NewGuid():N}{extension}");
        using (var red = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 320, 64))
        {
            red.SetProfile(ImageMagick.ColorProfiles.SRGB);
            red.TransformColorSpace(ImageMagick.ColorProfiles.SRGB, ImageMagick.ColorProfiles.USWebCoatedSWOP);
            red.Quality = 100;
            await red.WriteAsync(path);
        }
        try
        {
            var srgb = (await HqPatches(path))[0];
            if (extension == ".jpg") AssertNear((237, 28, 36), srgb, 3, "SWOP red as sRGB");
            AppConfig.Settings = new AppSettings { ColorManagement = true, UseMonitorProfile = true };
            ColorManagement.SetTarget(File.ReadAllBytes(Path.Combine(Dir, "DisplayP3-v4.icc")));
            var expected = new byte[] { srgb.B, srgb.G, srgb.R, 255 };
            ColorTransform.Create(RgbSpace.Srgb, Space("DisplayP3-v4.icc"))!.Apply(expected, 1, 1);
            AssertNear((expected[2], expected[1], expected[0]), (await HqPatches(path))[0], 1, "on to the P3 monitor");
        }
        finally
        {
            ColorManagement.SetTarget(null);
            File.Delete(path);
        }
    }

    // --- Helpers ---

    private static byte[] SystemSrgb() =>
        File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, @"spool\drivers\color\sRGB Color Space Profile.icm"));

    /// <summary>A LUT-only input profile of <paramref name="space"/>: one A2B0 table (lut16, XYZ PCS) and no
    /// matrix/TRC tags, so only Windows' engine reads it. The matrix sits in a 2-point grid, where it is exact.</summary>
    private static byte[] LutProfile(RgbSpace space)
    {
        var (toXyz, decode) = (space.ToXyz(), space.DecodeLuts());
        const double pcsMax = 65535 / 32768.0; // lut16 XYZ: 0..1 encodes 0..1.99997
        var a2b = new List<byte>();
        void U16(double v) => a2b.AddRange(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness((ushort)Math.Round(Math.Clamp(v, 0, 1) * 65535))));
        a2b.AddRange([.. "mft2"u8, 0, 0, 0, 0, 3, 3, 2, 0]); // 3 in, 3 out, 2 grid points
        for (int i = 0; i < 9; i++) a2b.AddRange(i % 4 == 0 ? [0, 1, 0, 0] : new byte[4]); // identity matrix
        a2b.AddRange([1, 0, 0, 2]); // 256 input entries, 2 output entries
        for (int c = 0; c < 3; c++) for (int i = 0; i < 256; i++) U16(decode[c][i]);
        for (int k = 0; k < 8; k++)
            for (int c = 0; c < 3; c++)
                U16((toXyz[c * 3] * ((k >> 2) & 1) + toXyz[c * 3 + 1] * ((k >> 1) & 1) + toXyz[c * 3 + 2] * (k & 1)) / pcsMax);
        for (int c = 0; c < 3; c++) { U16(0); U16(1); }

        // ICC v2 with the tags every profile needs: desc (empty), cprt, wtpt (D50).
        byte[] xyzD50 = [.. "XYZ "u8, 0, 0, 0, 0, 0, 0, 0xF6, 0xD6, 0, 1, 0, 0, 0, 0, 0xD3, 0x2D];
        (string, byte[])[] tags = [("desc", [.. "desc"u8, 0, 0, 0, 0, 0, 0, 0, 1, .. new byte[1 + 4 + 4 + 2 + 1 + 67]]),
            ("cprt", [.. "text"u8, 0, 0, 0, 0, 0]), ("wtpt", xyzD50), ("A2B0", a2b.ToArray())];
        var icc = new List<byte>(new byte[132 + tags.Length * 12]);
        var table = new List<(int, int)>();
        foreach (var (_, data) in tags)
        {
            table.Add((icc.Count, data.Length));
            icc.AddRange(data);
            while (icc.Count % 4 != 0) icc.Add(0);
        }
        var bytes = icc.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 0x02100000);
        "scnrRGB XYZ "u8.CopyTo(bytes.AsSpan(12));
        "acsp"u8.CopyTo(bytes.AsSpan(36));
        xyzD50.AsSpan(8).CopyTo(bytes.AsSpan(68));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(128), (uint)tags.Length);
        for (int i = 0; i < tags.Length; i++)
        {
            System.Text.Encoding.ASCII.GetBytes(tags[i].Item1).CopyTo(bytes, 132 + i * 12);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(136 + i * 12), (uint)table[i].Item1);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(140 + i * 12), (uint)table[i].Item2);
        }
        return bytes;
    }

    private static byte[] Bytes(Windows.Graphics.Imaging.SoftwareBitmap b)
    {
        var px = new byte[b.PixelWidth * b.PixelHeight * 4];
        b.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(px));
        return px;
    }

    private static unsafe void Apply(ColorTransform t, byte[] px, int width, int height, int stride = 0)
    {
        fixed (byte* p = px) t.Apply(p, width, height, stride == 0 ? width * 4 : stride);
    }

    private static void AssertNear((byte R, byte G, byte B) expected, (byte R, byte G, byte B) actual, int tolerance, string what)
    {
        Assert.IsTrue(Math.Abs(expected.R - actual.R) <= tolerance && Math.Abs(expected.G - actual.G) <= tolerance &&
                      Math.Abs(expected.B - actual.B) <= tolerance, $"{what}: expected {expected}, got {actual}");
    }

    /// <summary>Decodes the file through its HQ reader (or Magick's) and samples the centre of each patch, un-premultiplied.</summary>
    private static async Task<(byte R, byte G, byte B)[]> HqPatches(string file, bool magick = false)
    {
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        using var image = new ImageFile(Path.Combine(Dir, file));
        HqDisplayItem item = magick ? MagickNetWrap.GetHq(ctrl, image.ReleaseForPathReader()) : Path.GetExtension(file) switch
        {
            ".png" => (await PngReader.GetHq(ctrl, image)).Item!,
            ".tif" => (await TiffReader.GetHq(ctrl, image)).Item!,
            ".webp" => await WebpReader.GetHq(ctrl, image),
            ".avif" => (await NativeHeifReader.GetHq(ctrl, image)).Item!,
            ".gif" => await GifReader.GetHq(ctrl, image),
            _ => (await WicReader.GetHq(ctrl, image)).Item!
        };
        try
        {
            var px = item.Bitmap.GetPixelBytes();
            int width = (int)item.Bitmap.SizeInPixels.Width;
            bool rgba = item.Bitmap.Format == Windows.Graphics.DirectX.DirectXPixelFormat.R8G8B8A8UIntNormalized;
            return PatchSrgb.Select((_, i) =>
            {
                int o = (32 * width + i * 64 + 32) * 4, a = px[o + 3];
                byte U(byte v) => (byte)Math.Min(255, (v * 255 + a / 2) / a);
                return rgba ? (U(px[o]), U(px[o + 1]), U(px[o + 2])) : (U(px[o + 2]), U(px[o + 1]), U(px[o]));
            }).ToArray();
        }
        finally
        {
            item.Release();
        }
    }
}
