#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FlyPhotos.Infra.Utils;
using Windows.Foundation;

namespace FlyPhotos.Display.Animators;

/// <summary>
/// Pure binary chunk parser and frame-PNG assembler for animated PNG (APNG) files.
/// Holds no GPU or WIC state; chunk payloads slice the caller's byte array without copying.
/// </summary>
internal static class PngParser
{
    public const byte DisposeBackground = 1;
    public const byte DisposePrevious = 2;
    public const byte BlendSource = 0;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public readonly record struct PngChunk(string Type, ReadOnlyMemory<byte> Data);

    public sealed record PngFrame(PatchFrame Frame, PngChunk[] DataChunks);

    public sealed class PngAnimationData
    {
        public required PngChunk IhdrChunk { get; init; }
        public required uint CanvasWidth { get; init; }
        public required uint CanvasHeight { get; init; }
        public required PngChunk[] GlobalChunks { get; init; }
        public required PngFrame[] Frames { get; init; }
    }

    private sealed class FrameBuilder(uint sequenceNumber, PatchFrame frame)
    {
        public uint SequenceNumber { get; } = sequenceNumber;
        public PatchFrame Frame { get; } = frame;
        public List<PngChunk> DataChunks { get; } = [];
    }

    /// <summary>
    /// Walks PNG chunks in <paramref name="file"/> and extracts animation frame controls and data slices.
    /// IDAT chunks before the first fcTL belong to a hidden static fallback image and are ignored per APNG spec.
    /// </summary>
    public static PngAnimationData Parse(byte[] file)
    {
        if (file.Length < 8 || !file.AsSpan(0, 8).SequenceEqual(PngSignature))
            throw new ArgumentException("Invalid PNG");

        var global = new List<PngChunk>();
        var frames = new List<FrameBuilder>();
        PngChunk? ihdr = null;

        long pos = 8;
        while (pos + 8 <= file.Length)
        {
            long len = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)pos));
            var type = Encoding.ASCII.GetString(file, (int)pos + 4, 4);
            int start = (int)pos + 8;
            var data = file.AsMemory(start, (int)Math.Min(len, file.Length - start));
            pos = start + len + 4; // input CRC skipped; AssembleFramePng computes fresh CRCs

            var chunk = new PngChunk(type, data);
            if (type == "IHDR")
            {
                ihdr = chunk;
            }
            else if (type == "fcTL")
            {
                if (data.Length >= 26)
                    frames.Add(ParseFrameControl(data.Span));
            }
            else if (type == "fdAT")
            {
                // Strip the 4-byte sequence number so the payload is a valid IDAT chunk.
                if (frames.Count > 0 && data.Length >= 4)
                    frames[^1].DataChunks.Add(new PngChunk("IDAT", data[4..]));
            }
            else if (type == "IDAT")
            {
                if (frames.Count > 0)
                    frames[^1].DataChunks.Add(chunk);
            }
            else if (type == "IEND")
            {
                break;
            }
            else if (type != "acTL")
            {
                global.Add(chunk);
            }
        }

        if (ihdr is not { } validIhdr || validIhdr.Data.Length < 13)
            throw new ArgumentException("PNG missing IHDR chunk");

        // OrderBy, not List.Sort: frames with equal numbers must keep the file's order.
        var resultFrames = frames.OrderBy(static f => f.SequenceNumber)
            .Select(static f => new PngFrame(f.Frame, f.DataChunks.ToArray())).ToArray();

        return new PngAnimationData
        {
            IhdrChunk = validIhdr,
            CanvasWidth = BinaryPrimitives.ReadUInt32BigEndian(validIhdr.Data.Span),
            CanvasHeight = BinaryPrimitives.ReadUInt32BigEndian(validIhdr.Data.Span[4..]),
            GlobalChunks = global.ToArray(),
            Frames = resultFrames
        };
    }

    /// <summary>
    /// Writes a standalone PNG for one frame into caller-owned reusable buffers, so nothing is allocated per frame
    /// once <paramref name="ms"/> has grown to the largest one.
    /// </summary>
    public static void AssembleFramePng(
        MemoryStream ms,
        byte[] ihdrBuffer,
        PngChunk[] globalChunks,
        PngChunk[] frameDataChunks,
        uint width,
        uint height)
    {
        ms.SetLength(0);
        ms.Write(PngSignature);

        BinaryPrimitives.WriteUInt32BigEndian(ihdrBuffer.AsSpan(0, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdrBuffer.AsSpan(4, 4), height);

        WriteChunk(ms, "IHDR", ihdrBuffer);
        foreach (var c in globalChunks) WriteChunk(ms, c.Type, c.Data.Span);
        foreach (var c in frameDataChunks) WriteChunk(ms, c.Type, c.Data.Span);
        WriteChunk(ms, "IEND", ReadOnlySpan<byte>.Empty);
    }

    private static FrameBuilder ParseFrameControl(ReadOnlySpan<byte> d)
    {
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(d);
        uint width = BinaryPrimitives.ReadUInt32BigEndian(d[4..]);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(d[8..]);
        uint xOffset = BinaryPrimitives.ReadUInt32BigEndian(d[12..]);
        uint yOffset = BinaryPrimitives.ReadUInt32BigEndian(d[16..]);
        ushort delayNum = BinaryPrimitives.ReadUInt16BigEndian(d[20..]);
        ushort delayDen = BinaryPrimitives.ReadUInt16BigEndian(d[22..]);
        byte disposeOp = d[24];
        byte blendOp = d[25];

        // APNG spec §4.4: delay = num / (den == 0 ? 100 : den) seconds; num == 0 clamps to 100 ms.
        double delayMs = delayNum == 0
            ? 100.0
            : (double)delayNum / (delayDen == 0 ? 100 : delayDen) * 1000.0;

        var after = disposeOp switch
        {
            DisposeBackground => AfterFrame.Clear,
            DisposePrevious => AfterFrame.Restore,
            _ => AfterFrame.Keep
        };

        var frame = new PatchFrame(
            new Rect(xOffset, yOffset, width, height),
            TimeSpan.FromMilliseconds(delayMs),
            after,
            Blend: blendOp != BlendSource);
        return new FrameBuilder(seq, frame);
    }

    private static void WriteChunk(MemoryStream ms, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(u32, (uint)data.Length);
        ms.Write(u32);

        int start = (int)ms.Position;
        for (int i = 0; i < 4; i++) ms.WriteByte((byte)type[i]);
        ms.Write(data);

        // CRC covers type + data, read back from the stream's buffer so no scratch array is needed.
        uint crc = Crc32.Compute(ms.GetBuffer().AsSpan(start, (int)ms.Position - start));
        BinaryPrimitives.WriteUInt32BigEndian(u32, crc);
        ms.Write(u32);
    }
}
