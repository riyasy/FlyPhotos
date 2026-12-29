using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using FlyPhotos.Display.Animators;
using FlyPhotos.Infra.Utils;
using Windows.Foundation;
using static FlyPhotos.Tests.Display.Harness.PngBytes;

namespace FlyPhotos.Tests.Display;

/// <summary>Pure unit tests for <see cref="PngParser"/> — no GPU, no WIC.</summary>
[TestClass]
public sealed class PngParserTests
{
    [TestMethod]
    public void Invalid_signature_or_short_input_throws()
    {
        Assert.Throws<ArgumentException>(() => PngParser.Parse([]));
        Assert.Throws<ArgumentException>(() => PngParser.Parse([1, 2, 3, 4]));
        Assert.Throws<ArgumentException>(() => PngParser.Parse([0, 0, 0, 0, 0, 0, 0, 0]));
    }

    [TestMethod]
    public void Missing_or_short_IHDR_throws()
    {
        Assert.Throws<ArgumentException>(() => PngParser.Parse(BuildPng(Chunk("IEND", []))));
        Assert.Throws<ArgumentException>(() => PngParser.Parse(BuildPng(Chunk("IHDR", [1, 2, 3]), Chunk("IEND", []))));
    }

    [TestMethod]
    public void Fctl_before_IDAT_attaches_IDAT_to_frame_0_and_strips_fdAT_sequence()
    {
        byte[] plte = [255, 0, 0, 0, 255, 0];
        byte[] idat0 = [10, 20, 30];
        byte[] fdat1 = [40, 50, 60, 70];
        var bytes = BuildPng(
            Ihdr(16, 12),
            Chunk("PLTE", plte),
            Actl(2),
            Fctl(0, 16, 12, 0, 0, 10, 100, 0, 1),
            Chunk("IDAT", idat0),
            Fctl(1, 8, 6, 4, 2, 25, 100, PngParser.DisposeBackground, PngParser.BlendSource),
            Fdat(2, fdat1),
            Chunk("IEND", []));

        var data = PngParser.Parse(bytes);

        Assert.AreEqual(16u, data.CanvasWidth);
        Assert.AreEqual(12u, data.CanvasHeight);
        Assert.AreEqual(1, data.GlobalChunks.Length);
        Assert.AreEqual("PLTE", data.GlobalChunks[0].Type);
        CollectionAssert.AreEqual(plte, data.GlobalChunks[0].Data.ToArray());
        Assert.IsTrue(MemoryMarshal.TryGetArray(data.GlobalChunks[0].Data, out var plteSeg) && ReferenceEquals(plteSeg.Array, bytes),
            "global chunk must slice caller array without copying");

        Assert.AreEqual(2, data.Frames.Length);
        Assert.AreEqual(new Rect(0, 0, 16, 12), data.Frames[0].Frame.Bounds);
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), data.Frames[0].Frame.Delay);
        Assert.AreEqual(AfterFrame.Keep, data.Frames[0].Frame.After);
        Assert.IsTrue(data.Frames[0].Frame.Blend);
        Assert.AreEqual(1, data.Frames[0].DataChunks.Length);
        Assert.AreEqual("IDAT", data.Frames[0].DataChunks[0].Type);
        CollectionAssert.AreEqual(idat0, data.Frames[0].DataChunks[0].Data.ToArray());
        Assert.IsTrue(MemoryMarshal.TryGetArray(data.Frames[0].DataChunks[0].Data, out var idatSeg) && ReferenceEquals(idatSeg.Array, bytes),
            "IDAT chunk must slice caller array");

        Assert.AreEqual(new Rect(4, 2, 8, 6), data.Frames[1].Frame.Bounds);
        Assert.AreEqual(TimeSpan.FromMilliseconds(250), data.Frames[1].Frame.Delay);
        Assert.AreEqual(AfterFrame.Clear, data.Frames[1].Frame.After);
        Assert.IsFalse(data.Frames[1].Frame.Blend);
        Assert.AreEqual("IDAT", data.Frames[1].DataChunks[0].Type);
        CollectionAssert.AreEqual(fdat1, data.Frames[1].DataChunks[0].Data.ToArray());
        Assert.IsTrue(MemoryMarshal.TryGetArray(data.Frames[1].DataChunks[0].Data, out var fdatSeg) && ReferenceEquals(fdatSeg.Array, bytes),
            "converted fdAT chunk must slice caller array");
    }

    [TestMethod]
    public void Idat_before_first_fcTL_is_ignored_as_hidden_default_image()
    {
        byte[] hiddenDefault = [0xAA, 0xBB];
        byte[] frame0 = [0x11, 0x22];
        var bytes = BuildPng(
            Ihdr(8, 8),
            Actl(1),
            Chunk("IDAT", hiddenDefault),
            Fctl(0, 8, 8, 0, 0, 10, 100, 0, 1),
            Fdat(1, frame0),
            Chunk("IEND", []));

        var data = PngParser.Parse(bytes);

        Assert.AreEqual(1, data.Frames.Length);
        Assert.AreEqual(1, data.Frames[0].DataChunks.Length);
        CollectionAssert.AreEqual(frame0, data.Frames[0].DataChunks[0].Data.ToArray());
    }

    [TestMethod]
    public void Out_of_order_fcTL_chunks_are_sorted_by_sequence_number()
    {
        var bytes = BuildPng(
            Ihdr(8, 8),
            Fctl(5, 4, 4, 4, 0, 20, 100, 0, 1),
            Fdat(6, [0x22]),
            Fctl(0, 4, 4, 0, 0, 10, 100, 0, 1),
            Fdat(1, [0x11]),
            Chunk("IEND", []));

        var data = PngParser.Parse(bytes);

        Assert.AreEqual(2, data.Frames.Length);
        Assert.AreEqual(0.0, data.Frames[0].Frame.Bounds.X);
        CollectionAssert.AreEqual(new byte[] { 0x11 }, data.Frames[0].DataChunks[0].Data.ToArray());
        Assert.AreEqual(4.0, data.Frames[1].Frame.Bounds.X);
        CollectionAssert.AreEqual(new byte[] { 0x22 }, data.Frames[1].DataChunks[0].Data.ToArray());
    }

    [TestMethod]
    public void Frames_with_equal_sequence_numbers_keep_the_files_order()
    {
        // Over 16 frames: List.Sort is only stable below that.
        var frames = Enumerable.Range(0, 40).SelectMany(i =>
            new[] { Fctl(0, 4, 4, (uint)i, 0, 10, 100, 0, 1), Fdat(0, [(byte)i]) });

        var data = PngParser.Parse(BuildPng([Ihdr(64, 4), .. frames, Chunk("IEND", [])]));

        CollectionAssert.AreEqual(Enumerable.Range(0, 40).ToArray(), data.Frames.Select(f => (int)f.Frame.Bounds.X).ToArray());
        CollectionAssert.AreEqual(Enumerable.Range(0, 40).ToArray(), data.Frames.Select(f => (int)f.DataChunks[0].Data.Span[0]).ToArray());
    }

    [TestMethod]
    [DataRow((ushort)10, (ushort)100, 100.0)]
    [DataRow((ushort)10, (ushort)0, 100.0)]
    [DataRow((ushort)0, (ushort)100, 100.0)]
    [DataRow((ushort)1, (ushort)1000, 1.0)]
    [DataRow((ushort)1, (ushort)3, 1000.0 / 3.0)]
    public void Delay_fraction_rules_match_apng_spec(ushort num, ushort den, double expectedMs)
    {
        var bytes = BuildPng(Ihdr(4, 4), Fctl(0, 4, 4, 0, 0, num, den, 0, 1), Chunk("IDAT", [1]), Chunk("IEND", []));
        var data = PngParser.Parse(bytes);
        Assert.AreEqual(TimeSpan.FromMilliseconds(expectedMs), data.Frames[0].Frame.Delay);
    }

    [TestMethod]
    public void Dispose_op_maps_to_AfterFrame()
    {
        foreach (var (op, expected) in new (byte, AfterFrame)[]
        {
            (0, AfterFrame.Keep), (1, AfterFrame.Clear), (2, AfterFrame.Restore),
            (3, AfterFrame.Keep), (255, AfterFrame.Keep)
        })
        {
            var bytes = BuildPng(Ihdr(4, 4), Fctl(0, 4, 4, 0, 0, 10, 100, op, 1), Chunk("IDAT", [1]), Chunk("IEND", []));
            Assert.AreEqual(expected, PngParser.Parse(bytes).Frames[0].Frame.After, $"op={op}");
        }
    }

    [TestMethod]
    [DataRow((byte)0, false)]
    [DataRow((byte)1, true)]
    [DataRow((byte)2, true)]
    [DataRow((byte)255, true)]
    public void Blend_op_maps_to_bool(byte op, bool expected)
    {
        var bytes = BuildPng(Ihdr(4, 4), Fctl(0, 4, 4, 0, 0, 10, 100, 0, op), Chunk("IDAT", [1]), Chunk("IEND", []));
        Assert.AreEqual(expected, PngParser.Parse(bytes).Frames[0].Frame.Blend);
    }

    [TestMethod]
    public void Truncated_fcTL_fdAT_and_trailing_chunk_do_not_throw()
    {
        var bytes = BuildPng(
            Ihdr(8, 8),
            Chunk("fcTL", [1, 2, 3]), // < 26 bytes: skipped
            Fctl(0, 8, 8, 0, 0, 10, 100, 0, 1),
            Chunk("fdAT", [1, 2]), // < 4 bytes: skipped
            Fdat(1, [0x99]));
        // Append a trailing chunk whose declared length exceeds EOF.
        byte[] truncated = [.. bytes, .. U32(9999), .. "tEXt"u8, (byte)'a', (byte)'b'];

        var data = PngParser.Parse(truncated);

        Assert.AreEqual(1, data.Frames.Length);
        Assert.AreEqual(1, data.Frames[0].DataChunks.Length);
        CollectionAssert.AreEqual(new byte[] { 0x99 }, data.Frames[0].DataChunks[0].Data.ToArray());
    }

    [TestMethod]
    public void AssembleFramePng_writes_valid_png_with_updated_ihdr_valid_crcs_and_reuses_stream()
    {
        byte[] ihdrPayload = [.. U32(32), .. U32(24), 8, 6, 0, 0, 0];
        var globals = new[] { new PngParser.PngChunk("gAMA", new byte[] { 0, 0, 0xB1, 0x8F }) };
        var largeData = new[] { new PngParser.PngChunk("IDAT", new byte[128]) };
        var smallData = new[] { new PngParser.PngChunk("IDAT", new byte[] { 1, 2, 3 }) };

        using var ms = new MemoryStream();
        var ihdrBuf = (byte[])ihdrPayload.Clone();

        PngParser.AssembleFramePng(ms, ihdrBuf, globals, largeData, 16, 12);
        int capAfterLarge = ms.Capacity;
        long lenAfterLarge = ms.Length;

        PngParser.AssembleFramePng(ms, ihdrBuf, globals, smallData, 5, 7);
        Assert.AreEqual(capAfterLarge, ms.Capacity, "reused stream capacity should not grow for smaller frame");
        Assert.IsTrue(ms.Length < lenAfterLarge);

        var assembled = ms.ToArray();
        Assert.IsTrue(assembled.AsSpan(0, 8).SequenceEqual(Signature));

        var chunks = new List<(string Type, byte[] Data)>();
        int pos = 8;
        while (pos < assembled.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(assembled.AsSpan(pos));
            string type = Encoding.ASCII.GetString(assembled, pos + 4, 4);
            uint expectedCrc = Crc32.Compute(assembled.AsSpan(pos + 4, 4 + (int)len));
            uint actualCrc = BinaryPrimitives.ReadUInt32BigEndian(assembled.AsSpan(pos + 8 + (int)len));
            Assert.AreEqual(expectedCrc, actualCrc, $"CRC mismatch on {type}");
            chunks.Add((type, assembled[(pos + 8)..(pos + 8 + (int)len)]));
            pos += 12 + (int)len;
        }

        CollectionAssert.AreEqual(new[] { "IHDR", "gAMA", "IDAT", "IEND" }, chunks.Select(c => c.Type).ToArray());
        Assert.AreEqual(5u, BinaryPrimitives.ReadUInt32BigEndian(chunks[0].Data.AsSpan(0, 4)));
        Assert.AreEqual(7u, BinaryPrimitives.ReadUInt32BigEndian(chunks[0].Data.AsSpan(4, 4)));
        CollectionAssert.AreEqual(ihdrPayload[8..], chunks[0].Data[8..]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, chunks[2].Data);
    }
}
