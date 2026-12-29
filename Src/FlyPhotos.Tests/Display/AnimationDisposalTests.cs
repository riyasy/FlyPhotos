using System.Buffers.Binary;
using FlyPhotos.Display.Animators;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Tests.Display.Harness;
using ImageMagick;
using Microsoft.Graphics.Canvas;
using static FlyPhotos.Tests.Display.Harness.PngBytes;

namespace FlyPhotos.Tests.Display;

/// <summary>
/// Disposal, sizing, fallback, and colour-failure tests for GIF, APNG, and WebP animators on 8x1 100 ms animations:
/// '.' transparent, 'b' blue background, 'D' red dot, 'g' green. Disposal cases play two loops to test wrap-around.
/// </summary>
[TestClass]
public sealed class AnimationDisposalTests
{
    private const int Keep = 1, Background = 2, Previous = 3; // GIF's numbers; APNG's are one lower
    private static readonly CanvasRenderTarget Ctrl = new(TestGpu.Device, 1, 1, 96);

    private sealed record Frame(int X, int Width, char Pixel, int Disposal);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task A_dot_moving_over_a_background_leaves_no_trail(bool gif) => Plays(gif,
        [new(0, 8, 'b', Keep), new(0, 2, 'D', Previous), new(2, 2, 'D', Previous), new(4, 2, 'D', Previous), new(6, 2, 'D', Previous)],
        ["bbbbbbbb", "DDbbbbbb", "bbDDbbbb", "bbbbDDbb", "bbbbbbDD"]);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task Frames_that_all_restore_leave_nothing_behind(bool gif) => Plays(gif,
        [new(0, 8, 'b', Previous), new(0, 2, 'D', Previous), new(2, 2, 'D', Previous)],
        ["bbbbbbbb", "DD......", "..DD...."]);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task Restoring_after_a_cleared_frame_keeps_it_cleared(bool gif) => Plays(gif,
        [new(0, 8, 'b', Keep), new(0, 2, 'D', Background), new(4, 2, 'D', Previous), new(6, 2, 'D', Keep)],
        ["bbbbbbbb", "DDbbbbbb", "..bbDDbb", "..bbbbDD"]);

    private static readonly Frame[] SmallFirstFrame = [new(2, 2, 'D', Keep), new(6, 2, 'D', Keep)];

    [TestMethod]
    public Task A_gif_plays_at_its_own_size_when_the_first_frame_is_smaller() =>
        Plays(true, SmallFirstFrame, ["..DD....", "..DD..DD"]);

    [TestMethod]
    public async Task The_preview_and_the_first_frame_have_the_gifs_own_size_too()
    {
        AppConfig.Settings = new AppSettings();
        var path = Path.Combine(Path.GetTempPath(), $"FlyGif_{Guid.NewGuid():N}.gif");
        await File.WriteAllBytesAsync(path, Gif(SmallFirstFrame));
        try
        {
            using var file = new ImageFile(path);
            var preview = await GifReader.GetResized(Ctrl, file);
            var hq = await GifReader.GetHq(Ctrl, file);
            Assert.AreEqual((8.0, 1.0), (preview.Metadata.FullWidth, preview.Metadata.FullHeight));
            foreach (var bitmap in new[] { preview.Bitmap, hq.Bitmap })
            {
                Assert.AreEqual((8u, 1u), (bitmap.SizeInPixels.Width, bitmap.SizeInPixels.Height));
                Assert.AreEqual("..DD....", TestGpu.Row(bitmap));
            }
            preview.Release();
            hq.Release();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    [DataRow(0, 0)] // broken files
    [DataRow(4, 1)]
    [DataRow(65535, 65535)] // more memory than there is
    public async Task A_gif_with_an_unusable_size_plays_at_its_first_frames(int width, int height)
    {
        var gif = Gif([new(0, 8, 'b', Keep), new(2, 2, 'D', Keep)]);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(6), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(8), (ushort)height);
        using var animator = await GifAnimator.CreateAsync(gif, Ctrl, null);
        await animator.UpdateAsync(TimeSpan.FromMilliseconds(150));
        Assert.AreEqual((8u, 1u), (animator.PixelWidth, animator.PixelHeight));
        Assert.AreEqual("bbDDbbbb", TestGpu.Row(animator.Surface));
    }

    [TestMethod]
    [DataRow(0, 8)] // full-canvas frame 0
    [DataRow(2, 4)] // sub-region frame 0
    public async Task An_apng_hidden_default_image_before_first_fcTL_is_not_played(int x0, int w0)
    {
        // Hidden green default image (IDAT before first fcTL), then red frame 0 and blue frame 1.
        var png = BuildPng(Ihdr(8, 1), Actl(2),
            Chunk("IDAT", Pixels([0, 255, 0], 8)),
            Fctl(0, (uint)w0, 1, (uint)x0, 0, 10, 100, 1, 0), Fdat(1, Pixels([255, 0, 0], w0)),
            Fctl(2, 8, 1, 0, 0, 10, 100, 1, 0), Fdat(3, Pixels([0, 0, 255], 8)),
            Chunk("IEND", []));
        using var animator = await PngAnimator.CreateAsync(png, Ctrl, null);
        string expectedFrame0 = new string('.', x0) + new string('D', w0) + new string('.', 8 - x0 - w0);
        string[] expected = [expectedFrame0, "bbbbbbbb"];
        for (int i = 0; i < 4; i++)
        {
            await animator.UpdateAsync(TimeSpan.FromMilliseconds(i * 100 + 50));
            Assert.AreEqual(expected[i % 2], TestGpu.Row(animator.Surface), $"loop {i / 2 + 1}, frame {i % 2}");
        }
    }

    /// <summary>The caller keeps the still picture up when there is no animator; an empty one would blank it.</summary>
    [TestMethod]
    [DataRow(false)] // no fcTL at all
    [DataRow(true)] // one too short to use
    public async Task An_apng_without_usable_frames_gets_no_animator(bool shortFctl)
    {
        var png = BuildPng(Ihdr(8, 1), Actl(1), Chunk("IDAT", Pixels([0, 255, 0], 8)),
            shortFctl ? Chunk("fcTL", [0, 0, 0, 0]) : [], Chunk("IEND", []));
        await Assert.ThrowsAsync<ArgumentException>(() => PngAnimator.CreateAsync(png, Ctrl, null));
    }

    [TestMethod]
    public async Task An_animated_webp_plays_correctly_through_two_loops()
    {
        var webp = AnimatedWebp([(255, 0, 0), (0, 0, 255), (0, 255, 0)]);
        using var animator = await WebpAnimator.CreateAsync(webp, Ctrl, null);
        Assert.AreEqual((8u, 1u), (animator.PixelWidth, animator.PixelHeight));
        Assert.AreEqual(TimeSpan.FromMilliseconds(300), animator.LoopDuration);

        string[] expected = ["DDDDDDDD", "bbbbbbbb", "gggggggg"];
        for (int i = 0; i < 6; i++)
        {
            await animator.UpdateAsync(TimeSpan.FromMilliseconds(i * 100 + 50));
            Assert.AreEqual(expected[i % 3], TestGpu.Row(animator.Surface), $"loop {i / 3 + 1}, frame {i % 3}");
        }
    }

    [TestMethod]
    public async Task A_webp_without_ANMF_chunks_falls_back_to_WIC_frame_defaults()
    {
        var still = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "Color", "untagged.webp"));
        using var animator = await WebpAnimator.CreateAsync(still, Ctrl, null);
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), animator.LoopDuration);
        await animator.UpdateAsync(TimeSpan.Zero);
        Assert.IsTrue(animator.PixelWidth > 0 && animator.PixelHeight > 0);
    }

    [TestMethod]
    public async Task Lazy_backup_surface_is_allocated_only_when_needed_on_real_formats()
    {
        using var gifNoRestore = await GifAnimator.CreateAsync(Gif([new(0, 8, 'b', Keep), new(0, 2, 'D', Background)]), Ctrl, null);
        using var gifRestore = await GifAnimator.CreateAsync(Gif([new(0, 8, 'b', Keep), new(0, 2, 'D', Previous)]), Ctrl, null);
        using var pngNoRestore = await PngAnimator.CreateAsync(Apng([new(0, 8, 'b', Keep), new(0, 2, 'D', Background)]), Ctrl, null);
        using var pngRestore = await PngAnimator.CreateAsync(Apng([new(0, 8, 'b', Keep), new(0, 2, 'D', Previous)]), Ctrl, null);
        using var webp = await WebpAnimator.CreateAsync(AnimatedWebp([(255, 0, 0), (0, 0, 255)]), Ctrl, null);

        Assert.IsFalse(gifNoRestore.HasBackupSurface);
        Assert.IsTrue(gifRestore.HasBackupSurface);
        Assert.IsFalse(pngNoRestore.HasBackupSurface);
        Assert.IsTrue(pngRestore.HasBackupSurface);
        Assert.IsFalse(webp.HasBackupSurface);
    }

    [TestMethod]
    public async Task Png_blend_source_replaces_without_punching_holes_or_bleeding_old_color()
    {
        // Frame 0: opaque blue 8×1; Frame 1: semi-transparent red 4×1 at x=2 with BLEND_OP_SOURCE (0).
        var png = BuildPng(Ihdr(8, 1, colorType: 6), Actl(2),
            Fctl(0, 8, 1, 0, 0, 10, 100, 0, 1), Chunk("IDAT", Pixels([0, 0, 255, 255], 8)),
            Fctl(1, 4, 1, 2, 0, 10, 100, 0, 0), Fdat(2, Pixels([255, 0, 0, 128], 4)),
            Chunk("IEND", []));
        using var animator = await PngAnimator.CreateAsync(png, Ctrl, null);
        await animator.UpdateAsync(TimeSpan.FromMilliseconds(150));

        var px = TestGpu.Pixels(animator.Surface, 8, 1);

        Assert.AreEqual(255, px[0].B);
        Assert.AreEqual(255, px[7].B);
        Assert.AreEqual(0, px[3].B, "old blue must be cleared before drawing");
        Assert.IsTrue(px[3].A is >= 127 and <= 129 && px[3].R > 0, $"got {px[3]}");
    }

    [TestMethod]
    public async Task A_malformed_gif_with_an_oversized_second_frame_renders_without_throwing()
    {
        // Canvas 4×1, frame 0 is 4×1 (so GifCanvas keeps 4×1), frame 1 is 6×1 (larger than canvas!).
        var gif = Gif([new(0, 4, 'b', Keep), new(0, 6, 'D', Keep)]);
        gif[6] = 4;
        using var animator = await GifAnimator.CreateAsync(gif, Ctrl, null);
        Assert.AreEqual((4u, 1u), (animator.PixelWidth, animator.PixelHeight));
        await animator.UpdateAsync(TimeSpan.FromMilliseconds(50));
        await animator.UpdateAsync(TimeSpan.FromMilliseconds(150));

        var px = TestGpu.Pixels(animator.Surface, 4, 1);
        Assert.IsTrue(px.All(c => c.R > 200 && c.B < 50), "clipped red second frame");
    }

    private sealed unsafe class ThrowingColorTransform : ColorTransform
    {
        public int Calls { get; private set; }
        protected override void ApplyRows(byte* rows, int width, int count, int stride, Layout layout)
        {
            Calls++;
            throw new InvalidOperationException("simulated colour failure");
        }
    }

    [TestMethod]
    [DataRow("gif")]
    [DataRow("png")]
    [DataRow("webp")]
    public async Task A_failing_colour_transform_disables_conversion_after_first_frame_and_keeps_playing(string kind)
    {
        var broken = new ThrowingColorTransform();
        using IAnimator animator = kind switch
        {
            "gif" => await GifAnimator.CreateAsync(Gif([new(0, 8, 'b', Keep), new(0, 8, 'D', Keep)]), Ctrl, broken),
            "png" => await PngAnimator.CreateAsync(Apng([new(0, 8, 'b', Keep), new(0, 8, 'D', Keep)]), Ctrl, broken),
            "webp" => await WebpAnimator.CreateAsync(AnimatedWebp([(0, 0, 255), (255, 0, 0)]), Ctrl, broken),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        await animator.UpdateAsync(TimeSpan.FromMilliseconds(50));
        Assert.AreEqual("bbbbbbbb", TestGpu.Row(animator.Surface), $"{kind} frame 0 unconverted fallback");
        await animator.UpdateAsync(TimeSpan.FromMilliseconds(150));
        Assert.AreEqual("DDDDDDDD", TestGpu.Row(animator.Surface), $"{kind} frame 1 unconverted");
        await animator.UpdateAsync(TimeSpan.FromMilliseconds(250));
        Assert.AreEqual("bbbbbbbb", TestGpu.Row(animator.Surface), $"{kind} loop 2 frame 0");
        Assert.AreEqual(1, broken.Calls, $"{kind}: conversion must stop retrying after first failure");
    }

    private static byte[] AnimatedWebp((byte R, byte G, byte B)[] colors)
    {
        using var frames = new MagickImageCollection();
        foreach (var (r, g, b) in colors)
        {
            var frame = new MagickImage(MagickColor.FromRgb(r, g, b), 8, 1);
            frame.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
            frames.Add(frame);
        }
        return WebpFallbackTests.AnimatedWebp(frames);
    }

    private static async Task Plays(bool gif, Frame[] frames, string[] expected)
    {
        using IAnimator animator = gif
            ? await GifAnimator.CreateAsync(Gif(frames), Ctrl, null)
            : await PngAnimator.CreateAsync(Apng(frames), Ctrl, null);
        for (int i = 0; i < 2 * frames.Length; i++)
        {
            await animator.UpdateAsync(TimeSpan.FromMilliseconds(i * 100 + 50));
            Assert.AreEqual(expected[i % frames.Length], TestGpu.Row(animator.Surface), $"loop {i / frames.Length + 1}, frame {i % frames.Length}");
        }
    }

    private static byte[] Gif(Frame[] frames)
    {
        // Palette: 0 transparent, 1 the background's blue, 2 the dot's red.
        List<byte> f = [.. "GIF89a"u8, 8, 0, 1, 0, 0x91, 0, 0, 0, 0, 0, 0, 0, 255, 255, 0, 0, 255, 255, 255];
        foreach (var (x, width, pixel, disposal) in frames)
        {
            f.AddRange([0x21, 0xF9, 4, (byte)(disposal << 2), 10, 0, 0, 0]);
            f.AddRange([0x2C, (byte)x, 0, 0, 0, (byte)width, 0, 1, 0, 0]);
            // LZW without compression: a clear code (4) before every pixel keeps the codes at 3 bits; 5 ends.
            ulong bits = 0;
            int n = 0;
            void Put(int code) { bits |= (ulong)code << n; n += 3; }
            for (int i = 0; i < width; i++) { Put(4); Put(pixel == 'b' ? 1 : 2); }
            Put(5);
            var data = BitConverter.GetBytes(bits)[..((n + 7) / 8)];
            f.AddRange([2, (byte)data.Length, .. data, 0]);
        }
        f.Add(0x3B);
        return [.. f];
    }

    private static byte[] Apng(Frame[] frames)
    {
        var chunks = new List<byte[]> { Ihdr(8, 1), Actl(frames.Length) };
        uint seq = 0;
        for (int i = 0; i < frames.Length; i++)
        {
            var (x, width, pixel, disposal) = frames[i];
            chunks.Add(Fctl(seq++, (uint)width, 1, (uint)x, 0, 10, 100, (byte)(disposal - 1), 1));
            var packed = Pixels(pixel == 'b' ? [0, 0, 255] : [255, 0, 0], width);
            chunks.Add(i == 0 ? Chunk("IDAT", packed) : Fdat(seq++, packed));
        }
        chunks.Add(Chunk("IEND", []));
        return BuildPng([.. chunks]);
    }
}
