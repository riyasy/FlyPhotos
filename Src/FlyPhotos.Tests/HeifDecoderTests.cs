using System.Runtime.InteropServices;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

/// <summary>
/// Runs FlyNativeLibHeif.dll (libheif + libde265 for HEIC, dav1d for AVIF) on the small fixtures in
/// TestData\Heif, made by make_fixtures.py there. Output is straight (not premultiplied) RGBA8.
/// The fixtures are lossy-coded flat colours, so colours are compared with a tolerance.
/// </summary>
[TestClass]
public sealed class HeifDecoderTests
{
    private static readonly string Dir = Path.Combine(Path.GetTempPath(), "FlyPhotosHeifTests", Guid.NewGuid().ToString("N"));

    [ClassInitialize]
    public static void CreateDir(TestContext _) => Directory.CreateDirectory(Dir);

    [ClassCleanup]
    public static void DeleteDir() => Directory.Delete(Dir, recursive: true);

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "TestData", "Heif", name);

    private static readonly byte[] Red = [255, 0, 0], Green = [0, 255, 0], Blue = [0, 0, 255], White = [255, 255, 255];
    private const int Tolerance = 12;

    /// <summary>Asserts the RGBA pixel at (x, y) is <paramref name="rgb"/> within the tolerance, with alpha <paramref name="alpha"/>.</summary>
    private static void AssertPixel(ReadOnlySpan<byte> rgba, int width, int x, int y, byte[] rgb, int alpha = 255)
    {
        int i = (y * width + x) * 4;
        byte[] actual = rgba[i..(i + 4)].ToArray();
        byte[] expected = [.. rgb, (byte)alpha];
        for (int c = 0; c < 4; c++)
            Assert.IsTrue(Math.Abs(actual[c] - expected[c]) <= Tolerance,
                $"pixel ({x},{y}): expected {string.Join(",", expected)}, got {string.Join(",", actual)}");
    }

    private static void AssertQuadrants(NativeImage img)
    {
        Assert.AreEqual((64, 64), (img.Width, img.Height));
        Assert.AreEqual((64, 64), (img.PrimaryImageWidth, img.PrimaryImageHeight));
        Assert.AreEqual(64 * 64 * 4, img.Pixels.Length);
        AssertPixel(img.Pixels, 64, 16, 16, Red);
        AssertPixel(img.Pixels, 64, 48, 16, Green);
        AssertPixel(img.Pixels, 64, 16, 48, Blue);
        AssertPixel(img.Pixels, 64, 48, 48, White);
    }

    private static string Save(byte[] bytes, string name)
    {
        string path = Path.Combine(Dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // ---- Still images -------------------------------------------------------------------------------------

    [TestMethod]
    [DataRow("quadrants.heic")]
    [DataRow("quadrants.avif")]
    public void Still_image_decodes_to_rgba_in_the_right_places(string file)
    {
        using var img = NativeHeifWrapper.DecodePrimaryImage(Fixture(file), out bool animated);
        Assert.IsFalse(animated);
        AssertQuadrants(img);
        Assert.IsFalse(img.StraightAlpha);
    }

    [TestMethod]
    [DataRow("alpha.heic")]
    [DataRow("alpha.avif")]
    public void Alpha_comes_back_straight_not_premultiplied(string file)
    {
        using var img = NativeHeifWrapper.DecodePrimaryImage(Fixture(file));
        AssertPixel(img.Pixels, 32, 8, 16, Red, alpha: 255);
        AssertPixel(img.Pixels, 32, 24, 16, Blue, alpha: 128); // premultiplied would be ~0,0,128
    }

    [TestMethod]
    [DataRow("alpha.heic")]
    [DataRow("alpha.avif")]
    public void Straight_alpha_is_premultiplied_for_win2d(string file)
    {
        using var img = NativeHeifWrapper.DecodePrimaryImage(Fixture(file));
        using var bitmap = img.ToBitmap(TestGpu.Device);
        AssertPixel(bitmap.GetPixelBytes(), 32, 24, 16, [0, 0, 128], alpha: 128);
    }

    [TestMethod]
    public void Odd_size_with_420_chroma_keeps_its_exact_size()
    {
        using var img = NativeHeifWrapper.DecodePrimaryImage(Fixture("odd_size_420.heic"));
        Assert.AreEqual((33, 17), (img.Width, img.Height));
        Assert.AreEqual(33 * 17 * 4, img.Pixels.Length);
        AssertPixel(img.Pixels, 33, 0, 0, Green);
        AssertPixel(img.Pixels, 33, 32, 16, Green); // last pixel: chroma planes are rounded up, the output is not
    }

    [TestMethod]
    public void Monochrome_decodes_to_grey_rgba()
    {
        using var img = NativeHeifWrapper.DecodePrimaryImage(Fixture("monochrome.heic"));
        AssertPixel(img.Pixels, 16, 8, 8, [128, 128, 128]);
    }

    [TestMethod]
    public void Ten_bit_decodes_to_eight_bit_rgba()
    {
        using var img = NativeHeifWrapper.DecodePrimaryImage(Fixture("10bit_red.heic"));
        Assert.AreEqual(16 * 16 * 4, img.Pixels.Length);
        AssertPixel(img.Pixels, 16, 8, 8, Red);
    }

    [TestMethod]
    public void Memory_decode_matches_file_decode()
    {
        string file = Fixture("quadrants.heic");
        using var fromFile = NativeHeifWrapper.DecodePrimaryImage(file);
        using var fromMemory = NativeHeifWrapper.DecodePrimaryImageFromMemory(File.ReadAllBytes(file), out bool animated);

        Assert.IsFalse(animated);
        Assert.AreEqual((fromFile.Width, fromFile.Height), (fromMemory.Width, fromMemory.Height));
        CollectionAssert.AreEqual(fromFile.Pixels.ToArray(), fromMemory.Pixels.ToArray());
    }

    [TestMethod]
    public void Non_ascii_path_decodes()
    {
        // The DLL converts the UTF-16 path to UTF-8 for libheif.
        string path = Path.Combine(Dir, "Fotos_Café_日本_😀.heic");
        File.Copy(Fixture("quadrants.heic"), path);
        using var img = NativeHeifWrapper.DecodePrimaryImage(path);
        AssertQuadrants(img);
    }

    // ---- Thumbnails ---------------------------------------------------------------------------------------

    [TestMethod]
    public void Embedded_thumbnail_is_used()
    {
        using var img = NativeHeifWrapper.DecodeThumbnail(Fixture("with_thumbnail.heic"));
        Assert.AreEqual((64, 32), (img.Width, img.Height));
        Assert.AreEqual((256, 128), (img.PrimaryImageWidth, img.PrimaryImageHeight));
        AssertPixel(img.Pixels, 64, 32, 16, Blue);
    }

    [TestMethod]
    public void Small_image_without_thumbnail_returns_the_primary_image()
    {
        using var img = NativeHeifWrapper.DecodeThumbnail(Fixture("quadrants.heic"));
        AssertQuadrants(img);
    }

    [TestMethod]
    public void Large_image_without_thumbnail_is_scaled_to_800()
    {
        using var img = NativeHeifWrapper.DecodeThumbnail(Fixture("large_no_thumbnail.heic"));
        Assert.AreEqual((800, 400), (img.Width, img.Height));
        Assert.AreEqual((1000, 500), (img.PrimaryImageWidth, img.PrimaryImageHeight));
        Assert.AreEqual(800 * 400 * 4, img.Pixels.Length);
        AssertPixel(img.Pixels, 800, 400, 200, Red);
    }

    /// <summary>Fine detail averages out, and the colour stored under transparent pixels doesn't show.</summary>
    [TestMethod]
    public void Scaled_down_preview_averages_the_pixels()
    {
        using var img = NativeHeifWrapper.DecodeThumbnail(Fixture("fine_columns.avif"));
        Assert.AreEqual((800, 8), (img.Width, img.Height));
        for (int x = 0; x < 400; x++)
        {
            CollectionAssert.AreEqual(new byte[] { 128, 128, 128, 255 }, img.Pixels.Slice(x * 4, 4).ToArray());
            AssertPixel(img.Pixels, 800, 400 + x, 0, Red, alpha: 128);
            Assert.AreEqual(128, img.Pixels[(400 + x) * 4 + 3]);
        }
    }

    [TestMethod]
    public void Scaled_down_preview_of_an_opaque_image_stays_opaque()
    {
        using var img = NativeHeifWrapper.DecodeThumbnail(Fixture("opaque_white.avif"));
        Assert.AreEqual((800, 531), (img.Width, img.Height));
        for (int i = 3; i < img.Pixels.Length; i += 4) Assert.AreEqual(255, img.Pixels[i], $"pixel {i / 4}");
    }

    [TestMethod]
    public void Very_thin_image_keeps_one_pixel_when_scaled_down()
    {
        using var img = NativeHeifWrapper.DecodeThumbnail(Fixture("thin.avif"));
        Assert.AreEqual((800, 1), (img.Width, img.Height));
        AssertPixel(img.Pixels, 800, 799, 0, Red);
    }

    [TestMethod]
    public void Size_is_read_without_decoding()
    {
        Assert.AreEqual((1000, 500), NativeHeifWrapper.PrimaryImageSize(Fixture("large_no_thumbnail.heic")));
        Assert.AreEqual((256, 128), NativeHeifWrapper.PrimaryImageSize(Fixture("with_thumbnail.heic")));
        Assert.IsNull(NativeHeifWrapper.PrimaryImageSize(Save("not heif"u8.ToArray(), "size.heic")));
    }

    [TestMethod]
    public void Embedded_only_returns_the_stored_thumbnail()
    {
        using var img = NativeHeifWrapper.DecodeThumbnail(Fixture("with_thumbnail.heic"), embeddedOnly: true);
        Assert.AreEqual((64, 32), (img.Width, img.Height));
        Assert.AreEqual((256, 128), (img.PrimaryImageWidth, img.PrimaryImageHeight));
    }

    [TestMethod]
    public void Largest_stored_thumbnail_wins()
    {
        using var img = NativeHeifWrapper.DecodeThumbnail(Fixture("two_thumbnails.avif"), embeddedOnly: true);
        Assert.AreEqual((32, 32), (img.Width, img.Height));
        AssertPixel(img.Pixels, 32, 16, 16, Red);
    }

    [TestMethod]
    public void Next_thumbnail_is_used_when_the_largest_does_not_decode()
    {
        byte[] altered = Altered("two_thumbnails.avif", "ispe", 8, 0, 0, 0, 48); // wider than its picture: rejected
        using var img = NativeHeifWrapper.DecodeThumbnail(Save(altered, "broken_thumbnail.avif"), embeddedOnly: true);
        Assert.AreEqual((16, 16), (img.Width, img.Height));
        AssertPixel(img.Pixels, 16, 8, 8, Green);
    }

    [TestMethod]
    public void Large_stored_thumbnail_is_shrunk_to_800()
    {
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var item = NativeHeifReader.GetEmbedded(ctrl, Fixture("large_thumbnail.avif"), out var primary, embeddedOnly: true);
        Assert.IsNotNull(item);
        Assert.AreEqual(new ImageSize(2400, 1200), primary);
        Assert.AreEqual((800u, 400u), (item.Bitmap.SizeInPixels.Width, item.Bitmap.SizeInPixels.Height));
        item.Release();
    }

    [TestMethod]
    [DataRow("large_no_thumbnail.heic", 1000, 500)]
    [DataRow("quadrants.heic", 64, 64)]
    [DataRow("quadrants.avif", 64, 64)]
    public void Embedded_only_without_a_thumbnail_returns_null_but_reports_the_size(string file, int width, int height)
    {
        Assert.IsNull(NativeHeifWrapper.DecodeThumbnail(Fixture(file), embeddedOnly: true, out int w, out int h));
        Assert.AreEqual((width, height), (w, h));
        Assert.AreEqual(HeifError.NoThumbnailFound, NativeHeifBridge.ExtractEmbeddedThumbnail(Fixture(file), out var buffer));
        Assert.AreEqual(IntPtr.Zero, buffer.data); // nothing to free
    }

    [TestMethod]
    [DataRow("large_no_thumbnail.heic", 800u, 400u)]
    [DataRow("quadrants.avif", 64u, 64u)]
    public async Task Preview_without_a_thumbnail_is_decoded_by_libheif_in_the_light_lane(string file, uint width, uint height)
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);

        var steps = new List<string>();
        using var image = new ImageFile(Fixture(file));
        var (outcome, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, image, PreviewCost.Light, onAttempt: steps.Add);
        try
        {
            CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly", "HeifResized" }, steps, string.Join(" -> ", steps));
            Assert.AreEqual(PreviewOutcomeKind.Loaded, outcome.Kind);
            Assert.AreEqual((width, height), (outcome.Item!.Bitmap.SizeInPixels.Width, outcome.Item.Bitmap.SizeInPixels.Height));
        }
        finally { outcome.Item?.Release(); }
    }

    // ---- Animated AVIF ------------------------------------------------------------------------------------

    /// <summary>Owns a pinned copy of the file and an <c>OpenAvifAnimation</c> handle, like AvifAnimator does.</summary>
    private sealed class Animation : IDisposable
    {
        private GCHandle _pin;
        public IntPtr Handle { get; }

        public Animation(byte[] bytes)
        {
            _pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            Handle = NativeAvifBridge.OpenAvifAnimation(_pin.AddrOfPinnedObject(), (nuint)bytes.Length);
        }

        public (int durationMs, byte[] rgba) Next()
        {
            var frame = new byte[NativeAvifBridge.GetAvifCanvasWidth(Handle) * NativeAvifBridge.GetAvifCanvasHeight(Handle) * 4];
            var pin = GCHandle.Alloc(frame, GCHandleType.Pinned);
            try { return (NativeAvifBridge.DecodeNextAvifFrame(Handle, pin.AddrOfPinnedObject()), frame); }
            finally { pin.Free(); }
        }

        public void Dispose()
        {
            NativeAvifBridge.CloseAvifAnimation(Handle);
            _pin.Free();
        }
    }

    [TestMethod]
    public void Animated_avif_is_reported_as_animated_and_its_first_frame_decodes()
    {
        using var img = NativeHeifWrapper.DecodePrimaryImage(Fixture("animated_rgb.avif"), out bool animated);
        Assert.IsTrue(animated);
        Assert.AreEqual((32, 32), (img.Width, img.Height));
        AssertPixel(img.Pixels, 32, 16, 16, Red);

        using var _ = NativeHeifWrapper.DecodePrimaryImageFromMemory(File.ReadAllBytes(Fixture("animated_rgb.avif")), out bool fromMemory);
        Assert.IsTrue(fromMemory);
    }

    // animated_rgb_once.avif plays once, so the sequence ends; animated_rgb.avif loops forever, and libheif
    // follows its edit list and wraps around instead of ending.

    [TestMethod]
    public void Animation_frames_come_in_order_then_end()
    {
        using var anim = new Animation(File.ReadAllBytes(Fixture("animated_rgb_once.avif")));
        Assert.AreNotEqual(IntPtr.Zero, anim.Handle);
        Assert.IsTrue(NativeAvifBridge.IsAvifAnimated(anim.Handle));
        Assert.AreEqual(32, NativeAvifBridge.GetAvifCanvasWidth(anim.Handle));
        Assert.AreEqual(32, NativeAvifBridge.GetAvifCanvasHeight(anim.Handle));

        foreach (var colour in new[] { Red, Green, Blue })
        {
            var (duration, rgba) = anim.Next();
            Assert.IsTrue(duration > 0);
            AssertPixel(rgba, 32, 16, 16, colour);
        }

        Assert.AreEqual(0, anim.Next().durationMs, "past the last frame");
        Assert.AreEqual(0, anim.Next().durationMs, "still at the end");
    }

    [TestMethod]
    public void Animation_frames_report_their_own_durations()
    {
        using var anim = new Animation(File.ReadAllBytes(Fixture("animated_rgb_once.avif")));
        CollectionAssert.AreEqual(new[] { 100, 200, 300 }, new[] { anim.Next().durationMs, anim.Next().durationMs, anim.Next().durationMs });
    }

    // The libavif files (see make_fixtures.py) cover the mdhd layouts our encoder doesn't write.
    [TestMethod]
    [DataRow("animated_rgb_once.avif", 600, 100)]
    [DataRow("animated_rgb.avif", 600, 100)] // loops forever: still one loop
    [DataRow("colors-animated-8bpc.avif", 166, 33)] // 5 ticks at 30/s
    [DataRow("colors-animated-8bpc-audio.avif", 166, 33)] // version 0 box; the audio track's mdhd is not the one
    [DataRow("colors-animated-12bpc-keyframes-0-2-3.avif", 5000, 1000)] // one tick per second; an alpha track too
    public void Loop_duration_is_one_pass_through_the_frames(string file, int loopMs, int firstFrameMs)
    {
        using var anim = new Animation(File.ReadAllBytes(Fixture(file)));
        Assert.AreEqual(loopMs, NativeAvifBridge.GetAvifLoopDurationMs(anim.Handle));
        Assert.AreEqual(firstFrameMs, anim.Next().durationMs, "the decode cursor is untouched");
    }

    [TestMethod]
    [DataRow("animated_rgb.avif", false)]
    [DataRow("colors-animated-12bpc-keyframes-0-2-3.avif", true)]
    public void Animation_reports_an_alpha_track(string file, bool alpha)
    {
        using var anim = new Animation(File.ReadAllBytes(Fixture(file)));
        Assert.AreEqual(alpha, NativeAvifBridge.AvifHasAlpha(anim.Handle));
    }

    [TestMethod]
    public void Reset_after_the_end_restarts_at_the_first_frame()
    {
        using var anim = new Animation(File.ReadAllBytes(Fixture("animated_rgb_once.avif")));
        for (int i = 0; i < 3; i++) anim.Next();
        Assert.AreEqual(0, anim.Next().durationMs);

        NativeAvifBridge.ResetAvifAnimation(anim.Handle);
        var (duration, rgba) = anim.Next();
        Assert.IsTrue(duration > 0);
        AssertPixel(rgba, 32, 16, 16, Red);
    }

    [TestMethod]
    public void Reset_mid_sequence_restarts_at_the_first_frame()
    {
        using var anim = new Animation(File.ReadAllBytes(Fixture("animated_rgb_once.avif")));
        anim.Next();
        anim.Next();
        NativeAvifBridge.ResetAvifAnimation(anim.Handle);
        AssertPixel(anim.Next().rgba, 32, 16, 16, Red);
    }

    [TestMethod]
    public void Infinitely_looping_animation_wraps_around()
    {
        using var anim = new Animation(File.ReadAllBytes(Fixture("animated_rgb.avif")));
        byte[][] expected = [Red, Green, Blue, Red, Green, Blue, Red];
        foreach (var colour in expected)
        {
            var (duration, rgba) = anim.Next();
            Assert.IsTrue(duration > 0, "a looping animation never ends");
            AssertPixel(rgba, 32, 16, 16, colour);
        }
    }

    [TestMethod]
    public void Still_avif_opened_as_an_animation_has_no_frames()
    {
        using var anim = new Animation(File.ReadAllBytes(Fixture("quadrants.avif")));
        Assert.AreNotEqual(IntPtr.Zero, anim.Handle);
        Assert.IsFalse(NativeAvifBridge.IsAvifAnimated(anim.Handle));
        Assert.AreEqual(64, NativeAvifBridge.GetAvifCanvasWidth(anim.Handle));
        Assert.AreEqual(0, anim.Next().durationMs);
    }

    [TestMethod]
    public void Animation_calls_with_a_null_handle_are_harmless()
    {
        Assert.IsFalse(NativeAvifBridge.IsAvifAnimated(IntPtr.Zero));
        Assert.IsFalse(NativeAvifBridge.AvifHasAlpha(IntPtr.Zero));
        Assert.AreEqual(0, NativeAvifBridge.GetAvifCanvasWidth(IntPtr.Zero));
        Assert.AreEqual(0, NativeAvifBridge.GetAvifCanvasHeight(IntPtr.Zero));
        Assert.AreEqual(0, NativeAvifBridge.GetAvifLoopDurationMs(IntPtr.Zero));
        Assert.AreEqual(0, NativeAvifBridge.DecodeNextAvifFrame(IntPtr.Zero, IntPtr.Zero));
        NativeAvifBridge.ResetAvifAnimation(IntPtr.Zero);
        NativeAvifBridge.CloseAvifAnimation(IntPtr.Zero);
    }

    [TestMethod]
    public void Opening_garbage_as_an_animation_returns_a_null_handle()
    {
        using (var anim = new Animation(Enumerable.Range(0, 2048).Select(i => (byte)(i * 31 + 7)).ToArray()))
            Assert.AreEqual(IntPtr.Zero, anim.Handle);
        Assert.AreEqual(IntPtr.Zero, NativeAvifBridge.OpenAvifAnimation(IntPtr.Zero, 0));
    }

    // ---- Files that bend the rules: a fixture with one box altered -----------------------------------------

    /// <summary>The fixture's bytes, with <paramref name="patch"/> written <paramref name="offset"/> bytes after the
    /// first <paramref name="boxType"/> name.</summary>
    private static byte[] Altered(string file, string boxType, int offset, params byte[] patch)
    {
        byte[] bytes = File.ReadAllBytes(Fixture(file));
        int at = bytes.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(boxType));
        Assert.IsTrue(at > 0, boxType);
        patch.CopyTo(bytes, at + offset);
        return bytes;
    }

    /// <summary>GPAC 0.8 writes alpha images that point at item 0 instead of the primary image.</summary>
    [TestMethod]
    public void Alpha_that_points_at_item_zero_belongs_to_the_primary_image()
    {
        const string file = "colors-animated-12bpc-keyframes-0-2-3.avif";
        byte[] altered = Altered(file, "auxl", 8, 0, 0); // auxl: type, from (2), count (2), to (2)

        using var expected = NativeHeifWrapper.DecodePrimaryImage(Fixture(file));
        using var img = NativeHeifWrapper.DecodePrimaryImageFromMemory(altered, out bool animated);
        Assert.IsNotNull(img);
        Assert.IsTrue(animated);
        Assert.IsTrue(img.StraightAlpha);
        CollectionAssert.AreEqual(expected.Pixels.ToArray(), img.Pixels.ToArray());

        using var anim = new Animation(altered);
        Assert.IsTrue(NativeAvifBridge.AvifHasAlpha(anim.Handle));
        Assert.IsTrue(anim.Next().durationMs > 0);
    }

    /// <summary>A pure image sequence (common for .heics) has no still image: its first frame stands in.</summary>
    [TestMethod]
    public void Sequence_without_a_primary_image_gives_its_first_frame()
    {
        byte[] altered = Altered("animated_rgb_once.avif", "meta", 0, "free"u8.ToArray());

        using var fromMemory = NativeHeifWrapper.DecodePrimaryImageFromMemory(altered, out bool animated);
        using var fromFile = NativeHeifWrapper.DecodePrimaryImage(Save(altered, "no_primary.avif"), out bool fileAnimated);
        Assert.IsTrue(animated && fileAnimated);
        foreach (var img in new[] { fromMemory, fromFile })
        {
            Assert.AreEqual((32, 32), (img.Width, img.Height));
            Assert.AreEqual((32, 32), (img.PrimaryImageWidth, img.PrimaryImageHeight));
            AssertPixel(img.Pixels, 32, 16, 16, Red);
        }
    }

    /// <summary>Trusting the declared size would read past the decoded pixels.</summary>
    [TestMethod]
    public void Thumbnail_smaller_than_its_declared_size_keeps_its_real_size()
    {
        byte[] altered = Altered("with_thumbnail.heic", "clap", 4, 0, 0, 4, 0); // clap: type, width numerator (4)
        using var img = NativeHeifWrapper.DecodeThumbnail(Save(altered, "thumbnail_size.heic"), embeddedOnly: true);
        Assert.AreEqual((64, 32), (img.Width, img.Height));
        Assert.AreEqual(64 * 32 * 4, img.Pixels.Length);
        AssertPixel(img.Pixels, 64, 32, 16, Blue);
    }

    /// <summary>Canon and Sony HIF previews decode larger than their stated size; the padding is right and below.</summary>
    [TestMethod]
    public void Image_larger_than_its_declared_size_is_cropped_to_the_top_left()
    {
        byte[] altered = Altered("quadrants.heic", "ispe", 8, 0, 0, 0, 48, 0, 0, 0, 40); // ispe: type, version, w, h
        using var img = NativeHeifWrapper.DecodePrimaryImage(Save(altered, "padded.heic"));
        Assert.AreEqual((48, 40), (img.Width, img.Height));
        AssertPixel(img.Pixels, 48, 16, 16, Red);
        AssertPixel(img.Pixels, 48, 44, 16, Green);
        AssertPixel(img.Pixels, 48, 16, 38, Blue);
    }

    /// <summary>Its pixels need just over 2 GB. A C++ exception here would end the AOT app.</summary>
    [TestMethod]
    public void Image_over_2gb_fails_with_an_error()
    {
        var error = Assert.ThrowsExactly<Exception>(() => NativeHeifWrapper.DecodePrimaryImage(Fixture("over_2gb.avif")));
        StringAssert.Contains(error.Message, nameof(HeifError.ImageDecodeError));
    }

    [TestMethod]
    public void Image_smaller_than_its_declared_size_is_rejected()
    {
        byte[] altered = Altered("quadrants.heic", "ispe", 8, 0, 0, 0, 80, 0, 0, 0, 48);
        Assert.ThrowsExactly<Exception>(() => NativeHeifWrapper.DecodePrimaryImage(Save(altered, "too_small.heic")));
    }

    // ---- Bad input returns an error, never crashes the process --------------------------------------------

    [TestMethod]
    public void Missing_file_is_a_read_error()
    {
        string missing = Path.Combine(Dir, "does_not_exist.heic");
        Assert.AreEqual(HeifError.FileReadError, NativeHeifBridge.ExtractPrimaryImageAndAnimationStatus(missing, out _, out _));
        Assert.AreEqual(HeifError.FileReadError, NativeHeifBridge.ExtractThumbnail(missing, out _));
        Assert.AreEqual(HeifError.FileReadError, NativeHeifBridge.ExtractEmbeddedThumbnail(missing, out _));
    }

    /// <summary>Broken inputs: empty, random bytes, a bare ftyp box, and valid files cut short.</summary>
    private static Dictionary<string, byte[]> Malformed()
    {
        byte[] heic = File.ReadAllBytes(Fixture("quadrants.heic"));
        byte[] avif = File.ReadAllBytes(Fixture("animated_rgb.avif"));
        return new()
        {
            ["empty"] = [],
            ["random_bytes"] = Enumerable.Range(0, 4096).Select(i => (byte)(i * 31 + 7)).ToArray(),
            ["ftyp_only"] = [0, 0, 0, 24, .. "ftypheic"u8, 0, 0, 0, 0, .. "mif1heic"u8],
            ["heic_header_only"] = heic[..64],
            ["heic_cut_in_half"] = heic[..(heic.Length / 2)],
            ["heic_last_byte_missing"] = heic[..^1],
            ["avif_cut_in_half"] = avif[..(avif.Length / 2)],
        };
    }

    [TestMethod]
    public void Malformed_files_return_an_error()
    {
        foreach (var (name, bytes) in Malformed())
        {
            string path = Save(bytes, name + ".heic");
            Assert.AreNotEqual(HeifError.Ok, NativeHeifBridge.ExtractPrimaryImageAndAnimationStatus(path, out _, out _), name);
            Assert.AreNotEqual(HeifError.Ok, NativeHeifBridge.ExtractThumbnail(path, out _), name);
            Assert.AreNotEqual(HeifError.Ok, NativeHeifBridge.ExtractEmbeddedThumbnail(path, out _), name);
        }
    }

    [TestMethod]
    public void Malformed_memory_returns_null()
    {
        foreach (var (name, bytes) in Malformed())
            Assert.IsNull(NativeHeifWrapper.DecodePrimaryImageFromMemory(bytes, out _), name);
    }

    [TestMethod]
    public void Malformed_animation_data_never_yields_frames()
    {
        foreach (var (name, bytes) in Malformed().Where(m => m.Value.Length > 0))
        {
            using var anim = new Animation(bytes);
            if (anim.Handle != IntPtr.Zero)
                Assert.AreEqual(0, anim.Next().durationMs, name);
        }
    }

    [TestMethod]
    public void Wrapper_throws_on_a_decoder_error() =>
        Assert.ThrowsExactly<Exception>(() => NativeHeifWrapper.DecodePrimaryImage(Save("not heif"u8.ToArray(), "text.heic")));
}
