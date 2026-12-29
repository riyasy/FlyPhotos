using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FlyPhotos.Infra.Utils;

namespace FlyPhotos.Tests.Display.Harness;

/// <summary>Builds PNG and animated PNG files chunk by chunk, for shapes no encoder writes.</summary>
internal static class PngBytes
{
    public static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static byte[] BuildPng(params byte[][] chunks) => [.. Signature, .. chunks.SelectMany(c => c)];

    /// <summary>8 bits per channel; colour type 2 is RGB, 6 is RGBA.</summary>
    public static byte[] Ihdr(uint w, uint h, byte colorType = 2) =>
        Chunk("IHDR", [.. U32(w), .. U32(h), 8, colorType, 0, 0, 0]);

    public static byte[] Actl(int frames) => Chunk("acTL", [.. U32((uint)frames), .. U32(0)]);

    public static byte[] Fctl(uint seq, uint w, uint h, uint x, uint y, ushort num, ushort den, byte dispose, byte blend) =>
        Chunk("fcTL", [.. U32(seq), .. U32(w), .. U32(h), .. U32(x), .. U32(y),
            (byte)(num >> 8), (byte)num, (byte)(den >> 8), (byte)den, dispose, blend]);

    public static byte[] Fdat(uint seq, byte[] data) => Chunk("fdAT", [.. U32(seq), .. data]);

    /// <summary>A solid image's compressed rows, for IDAT or fdAT; <paramref name="pixel"/> is RGB or RGBA.</summary>
    public static byte[] Pixels(byte[] pixel, int w, int h = 1)
    {
        byte[] row = [0, .. Enumerable.Repeat(pixel, w).SelectMany(p => p)];
        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            for (int y = 0; y < h; y++) z.Write(row);
        return packed.ToArray();
    }

    public static byte[] Chunk(string type, byte[] data)
    {
        byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
        return [.. U32((uint)data.Length), .. typed, .. U32(Crc32.Compute(typed))];
    }

    public static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }
}
