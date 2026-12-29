using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FlyPhotos.Display.Animators;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Utils;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests.Display;

/// <summary>
/// What GIF and APNG frames leave behind for the next one, on 8x1 animations of 100 ms frames: '.' transparent,
/// 'b' background, 'D' dot. Every case plays twice, since the second loop starts from the last frame's leftovers.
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
                Assert.AreEqual("..DD....", Row(bitmap));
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
        Assert.AreEqual("bbDDbbbb", Row(animator.Surface));
    }

    [TestMethod]
    [DataRow(0, 8)] // full-canvas frame 0
    [DataRow(2, 4)] // sub-region frame 0
    public async Task An_apng_hidden_default_image_before_first_fcTL_is_not_played(int x0, int w0)
    {
        // Hidden green default image (IDAT before first fcTL), then red frame 0 and blue frame 1.
        var png = ApngWithHiddenDefault(x0, w0);
        using var animator = await PngAnimator.CreateAsync(png, Ctrl, null);
        string expectedFrame0 = new string('.', x0) + new string('D', w0) + new string('.', 8 - x0 - w0);
        string[] expected = [expectedFrame0, "bbbbbbbb"];
        for (int i = 0; i < 4; i++)
        {
            await animator.UpdateAsync(TimeSpan.FromMilliseconds(i * 100 + 50));
            Assert.AreEqual(expected[i % 2], Row(animator.Surface), $"loop {i / 2 + 1}, frame {i % 2}");
        }
    }

    private static async Task Plays(bool gif, Frame[] frames, string[] expected)
    {
        using IAnimator animator = gif
            ? await GifAnimator.CreateAsync(Gif(frames), Ctrl, null)
            : await PngAnimator.CreateAsync(Apng(frames), Ctrl, null);
        for (int i = 0; i < 2 * frames.Length; i++)
        {
            await animator.UpdateAsync(TimeSpan.FromMilliseconds(i * 100 + 50));
            Assert.AreEqual(expected[i % frames.Length], Row(animator.Surface), $"loop {i / frames.Length + 1}, frame {i % frames.Length}");
        }
    }

    private static string Row(ICanvasImage image)
    {
        using var target = new CanvasRenderTarget(TestGpu.Device, 8, 1, 96);
        using (var ds = target.CreateDrawingSession()) ds.DrawImage(image);
        return string.Concat(target.GetPixelColors(0, 0, 8, 1).Select(c =>
            c.A == 0 ? '.' : c.G > c.R && c.G > c.B ? 'g' : c.B > c.R ? 'b' : 'D'));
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
        List<byte> f = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        void Chunk(string type, byte[] data)
        {
            byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
            f.AddRange([.. U32((uint)data.Length), .. typed, .. U32(Crc32.Compute(typed))]);
        }

        Chunk("IHDR", [.. U32(8), .. U32(1), 8, 2, 0, 0, 0]);
        Chunk("acTL", [.. U32((uint)frames.Length), .. U32(0)]);
        uint seq = 0;
        for (int i = 0; i < frames.Length; i++)
        {
            var (x, width, pixel, disposal) = frames[i];
            Chunk("fcTL", [.. U32(seq++), .. U32((uint)width), .. U32(1), .. U32((uint)x), .. U32(0),
                0, 10, 0, 100, (byte)(disposal - 1), 1]);
            byte[] rgb = pixel == 'b' ? [0, 0, 255] : [255, 0, 0];
            using var packed = new MemoryStream();
            using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
                z.Write([0, .. Enumerable.Repeat(rgb, width).SelectMany(p => p)]);
            if (i == 0) Chunk("IDAT", packed.ToArray());
            else Chunk("fdAT", [.. U32(seq++), .. packed.ToArray()]);
        }
        Chunk("IEND", []);
        return [.. f];

        static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
    }

    private static byte[] ApngWithHiddenDefault(int x0, int w0)
    {
        List<byte> f = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        void Chunk(string type, byte[] data)
        {
            byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
            f.AddRange([.. U32((uint)data.Length), .. typed, .. U32(Crc32.Compute(typed))]);
        }
        static byte[] ZlibRow(byte[] rgb, int width)
        {
            using var packed = new MemoryStream();
            using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
                z.Write([0, .. Enumerable.Repeat(rgb, width).SelectMany(p => p)]);
            return packed.ToArray();
        }

        Chunk("IHDR", [.. U32(8), .. U32(1), 8, 2, 0, 0, 0]);
        Chunk("acTL", [.. U32(2), .. U32(0)]);
        // IDAT BEFORE first fcTL: hidden green static fallback image.
        Chunk("IDAT", ZlibRow([0, 255, 0], 8));
        Chunk("fcTL", [.. U32(0), .. U32((uint)w0), .. U32(1), .. U32((uint)x0), .. U32(0), 0, 10, 0, 100, 1, 0]);
        Chunk("fdAT", [.. U32(1), .. ZlibRow([255, 0, 0], w0)]);
        Chunk("fcTL", [.. U32(2), .. U32(8), .. U32(1), .. U32(0), .. U32(0), 0, 10, 0, 100, 1, 0]);
        Chunk("fdAT", [.. U32(3), .. ZlibRow([0, 0, 255], 8)]);
        Chunk("IEND", []);
        return [.. f];

        static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
    }
}
