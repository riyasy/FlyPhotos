using System.Buffers.Binary;
using System.Text;
using FlyPhotos.Display.Animators;
using Windows.Foundation;

namespace FlyPhotos.Tests.Display;

/// <summary>Pure unit tests for <see cref="WebpParser"/> — no GPU, no WIC.</summary>
[TestClass]
public sealed class WebpParserTests
{
    [TestMethod]
    public void Invalid_or_short_header_returns_null()
    {
        Assert.IsNull(WebpParser.Parse(null));
        Assert.IsNull(WebpParser.Parse([]));
        Assert.IsNull(WebpParser.Parse("RIFF1234"u8.ToArray()));
        Assert.IsNull(WebpParser.Parse("XXXX1234WEBP"u8.ToArray()));
        Assert.IsNull(WebpParser.Parse("RIFF1234AVI "u8.ToArray()));
    }

    [TestMethod]
    public void Parses_VP8X_skips_ANIM_and_decodes_ANMF_frames()
    {
        var bytes = BuildWebp(
            Vp8x(320, 240),
            Chunk("ANIM", [0xFF, 0xFF, 0xFF, 0xFF, 0, 0]),
            Anmf(x: 10, y: 20, w: 100, h: 50, durMs: 40, flags: 0x00, payload: [1, 2, 3]), // odd payload -> padded
            Anmf(x: 4, y: 6, w: 30, h: 15, durMs: 250, flags: 0x03, payload: [4, 5]));

        var data = WebpParser.Parse(bytes);

        Assert.IsNotNull(data);
        Assert.AreEqual(320u, data.CanvasWidth);
        Assert.AreEqual(240u, data.CanvasHeight);
        Assert.AreEqual(2, data.Frames.Length);

        Assert.AreEqual(new Rect(10, 20, 100, 50), data.Frames[0].Bounds);
        Assert.AreEqual(TimeSpan.FromMilliseconds(40), data.Frames[0].Delay);
        Assert.AreEqual(AfterFrame.Keep, data.Frames[0].After);
        Assert.IsTrue(data.Frames[0].Blend);

        Assert.AreEqual(new Rect(4, 6, 30, 15), data.Frames[1].Bounds);
        Assert.AreEqual(TimeSpan.FromMilliseconds(250), data.Frames[1].Delay);
        Assert.AreEqual(AfterFrame.Clear, data.Frames[1].After);
        Assert.IsFalse(data.Frames[1].Blend);
    }

    [TestMethod]
    [DataRow(0u, 100.0)]
    [DataRow(9u, 100.0)]
    [DataRow(10u, 10.0)]
    [DataRow(250u, 250.0)]
    public void Delay_clamps_strictly_below_10ms_to_100ms(uint rawMs, double expectedMs)
    {
        var bytes = BuildWebp(Vp8x(8, 8), Anmf(0, 0, 8, 8, rawMs, 0));
        var data = WebpParser.Parse(bytes)!;
        Assert.AreEqual(TimeSpan.FromMilliseconds(expectedMs), data.Frames[0].Delay);
    }

    [TestMethod]
    public void Anmf_flags_cover_all_blend_and_dispose_combinations()
    {
        foreach (var (flags, after, blend) in new (byte, AfterFrame, bool)[]
        {
            (0x00, AfterFrame.Keep, true),
            (0x01, AfterFrame.Clear, true),
            (0x02, AfterFrame.Keep, false),
            (0x03, AfterFrame.Clear, false),
        })
        {
            var bytes = BuildWebp(Vp8x(8, 8), Anmf(0, 0, 8, 8, 50, flags));
            var frame = WebpParser.Parse(bytes)!.Frames[0];
            Assert.AreEqual(after, frame.After, $"flags=0x{flags:X2}");
            Assert.AreEqual(blend, frame.Blend, $"flags=0x{flags:X2}");
        }
    }

    [TestMethod]
    public void Still_webp_without_ANMF_returns_empty_frames()
    {
        var bytes = BuildWebp(Chunk("VP8L", [0x2F, 0, 0, 0, 0]));
        var data = WebpParser.Parse(bytes);
        Assert.IsNotNull(data);
        Assert.AreEqual(0u, data.CanvasWidth);
        Assert.AreEqual(0, data.Frames.Length);
    }

    [TestMethod]
    public void Short_declared_chunk_sizes_and_huge_sizes_do_not_overflow_or_read_next_chunk()
    {
        // VP8X claiming 4 bytes, ANMF claiming 8 bytes, followed by a valid ANMF, then a 0xFFFFFFFF chunk.
        var body = new List<byte>("WEBP"u8.ToArray());
        body.AddRange(Chunk("VP8X", [0, 0, 0, 0]));
        body.AddRange(Chunk("ANMF", [0, 0, 0, 0, 0, 0, 0, 0]));
        body.AddRange(Anmf(2, 4, 6, 8, 80, 0));
        body.AddRange("JUNK"u8);
        body.AddRange(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
        body.AddRange(new byte[] { 1, 2, 3, 4 });

        var riff = new List<byte>("RIFF"u8.ToArray());
        riff.AddRange(U32((uint)body.Count));
        riff.AddRange(body);

        var data = WebpParser.Parse(riff.ToArray());
        Assert.IsNotNull(data);
        Assert.AreEqual(0u, data.CanvasWidth);
        Assert.AreEqual(1, data.Frames.Length);
        Assert.AreEqual(new Rect(2, 4, 6, 8), data.Frames[0].Bounds);
    }

    [TestMethod]
    public void Truncated_trailing_ANMF_keeps_previously_parsed_frames()
    {
        var valid = BuildWebp(Vp8x(16, 16), Anmf(0, 0, 16, 16, 50, 0));
        byte[] withTruncated = [.. valid, .. "ANMF"u8, .. U32(20), 1, 2, 3, 4, 5];

        var data = WebpParser.Parse(withTruncated);
        Assert.IsNotNull(data);
        Assert.AreEqual(1, data.Frames.Length);
    }

    private static byte[] BuildWebp(params byte[][] chunks)
    {
        var body = new List<byte>("WEBP"u8.ToArray());
        foreach (var c in chunks) body.AddRange(c);
        var riff = new List<byte>("RIFF"u8.ToArray());
        riff.AddRange(U32((uint)body.Count));
        riff.AddRange(body);
        return riff.ToArray();
    }

    private static byte[] Vp8x(uint w, uint h) =>
        Chunk("VP8X", [0x12, 0, 0, 0, .. U24(w - 1), .. U24(h - 1)]);

    private static byte[] Anmf(uint x, uint y, uint w, uint h, uint durMs, byte flags, byte[]? payload = null)
    {
        var data = new List<byte>();
        data.AddRange(U24(x / 2));
        data.AddRange(U24(y / 2));
        data.AddRange(U24(w - 1));
        data.AddRange(U24(h - 1));
        data.AddRange(U24(durMs));
        data.Add(flags);
        if (payload != null) data.AddRange(payload);
        return Chunk("ANMF", data.ToArray());
    }

    private static byte[] Chunk(string id, byte[] data)
    {
        var c = new List<byte>(Encoding.ASCII.GetBytes(id));
        c.AddRange(U32((uint)data.Length));
        c.AddRange(data);
        if ((data.Length & 1) == 1) c.Add(0);
        return c.ToArray();
    }

    private static byte[] U24(uint v) => [(byte)v, (byte)(v >> 8), (byte)(v >> 16)];

    private static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }
}
