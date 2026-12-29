#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Windows.Foundation;

namespace FlyPhotos.Display.Animators;

/// <summary>
/// Pure RIFF/WebP binary parser extracting VP8X canvas dimensions and ANMF frame metadata.
/// Holds no GPU or WIC state and never throws on malformed or truncated input.
/// </summary>
internal static class WebpParser
{
    public sealed class WebpData
    {
        public uint CanvasWidth { get; init; }
        public uint CanvasHeight { get; init; }
        public required PatchFrame[] Frames { get; init; }
    }

    /// <summary>
    /// Walks RIFF/WEBP chunks for VP8X and ANMF. Returns null when <paramref name="data"/> is not a WebP container.
    /// </summary>
    public static WebpData? Parse(byte[]? data)
    {
        if (data == null || data.Length < 12) return null;
        if (!data.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !data.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            return null;

        var frames = new List<PatchFrame>();
        uint canvasW = 0, canvasH = 0;

        int offset = 12;
        while (offset + 8 <= data.Length)
        {
            var chunkTag = data.AsSpan(offset, 4);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
            int dataOffset = offset + 8;

            if (chunkTag.SequenceEqual("VP8X"u8) && chunkSize >= 10 && dataOffset + 10 <= data.Length)
            {
                canvasW = ReadUInt24LE(data, dataOffset + 4) + 1;
                canvasH = ReadUInt24LE(data, dataOffset + 7) + 1;
            }
            else if (chunkTag.SequenceEqual("ANMF"u8) && chunkSize >= 16 && dataOffset + 16 <= data.Length)
            {
                // WebP spec: X/Y stored as pixel/2; W/H stored as pixel-1; durations < 10 ms clamp to 100 ms.
                uint x = ReadUInt24LE(data, dataOffset) * 2;
                uint y = ReadUInt24LE(data, dataOffset + 3) * 2;
                uint w = ReadUInt24LE(data, dataOffset + 6) + 1;
                uint h = ReadUInt24LE(data, dataOffset + 9) + 1;
                uint durMs = ReadUInt24LE(data, dataOffset + 12);
                byte flags = data[dataOffset + 15];

                frames.Add(new PatchFrame(
                    new Rect(x, y, w, h),
                    TimeSpan.FromMilliseconds(durMs < 10 ? 100.0 : durMs),
                    (flags & 0x01) != 0 ? AfterFrame.Clear : AfterFrame.Keep,
                    Blend: (flags & 0x02) == 0));
            }

            // RIFF chunks are padded to even byte offsets; long prevents uint overflow on huge sizes.
            long nextOffset = dataOffset + (((long)chunkSize + 1) & ~1L);
            if (nextOffset > data.Length) break;
            offset = (int)nextOffset;
        }

        return new WebpData
        {
            CanvasWidth = canvasW,
            CanvasHeight = canvasH,
            Frames = frames.ToArray()
        };
    }

    private static uint ReadUInt24LE(byte[] d, int o) =>
        (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16));
}
