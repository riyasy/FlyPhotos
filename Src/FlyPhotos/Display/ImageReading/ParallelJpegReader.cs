#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Interop;

namespace FlyPhotos.Display.ImageReading;

/// <summary>Decodes independent bands of a baseline 4:4:4 JPEG with a restart at every MCU row.</summary>
internal static unsafe class ParallelJpegReader
{
    private const int McuHeight = 8;
    private const int RestartCycle = 8;
    private const int MaxHeaderBytes = 1 << 20;
    private const int ScanBlockBytes = 1 << 20;
    private const byte MarkerPrefix = 0xff, FirstRestartMarker = 0xd0, EndOfImage = 0xd9;

    public static bool TryFill(string path, TileLevel level, ColorTransform? color, CancellationToken ct)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is < 4 or > int.MaxValue) return false;
        var length = (int)file.Length;
        using var map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
        using var view = map.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
        byte* address = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
        try
        {
            var source = address + view.PointerOffset;
            var data = new ReadOnlySpan<byte>(source, length);
            if (!TryReadHeader(data, level.Width, level.Height, out int heightOffset, out int scanStart))
                return false;

            int[] offsets = new int[(level.Height + McuHeight - 1) / McuHeight + 1];
            if (!TryIndex(data, scanStart, offsets, ct)) return false;

            LargeImageReader.FillRowsInParallel(level, color, ct, (y, count, pixels) =>
                DecodeBand(source, offsets, heightOffset, level.Width, level.Height, y, count, pixels));
            return true;
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static bool TryReadHeader(ReadOnlySpan<byte> data, int width, int height, out int heightOffset, out int scanStart)
    {
        heightOffset = 0;
        scanStart = 0;
        if (data[0] != MarkerPrefix || data[1] != 0xd8) return false;
        int interval = 0;
        ReadOnlySpan<byte> components = default;
        for (int pos = 2; pos <= data.Length - 4 && pos < MaxHeaderBytes;)
        {
            if (data[pos] != MarkerPrefix) return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 2)..]);
            if (length < 2 || length > data.Length - pos - 2) return false;
            var segment = data.Slice(pos + 4, length - 2);
            switch (data[pos + 1])
            {
                case 0xc0: // SOF0: 8-bit baseline, three components with one block each per MCU.
                    if (heightOffset != 0 || segment.Length != 15 || segment[0] != 8 || segment[5] != 3 ||
                        BinaryPrimitives.ReadUInt16BigEndian(segment[1..]) != height ||
                        BinaryPrimitives.ReadUInt16BigEndian(segment[3..]) != width ||
                        segment[7] != 0x11 || segment[10] != 0x11 || segment[13] != 0x11)
                        return false;
                    heightOffset = pos + 5;
                    components = segment[6..];
                    break;
                case 0xdd: // DRI: number of MCUs between restart markers.
                    if (segment.Length != 2) return false;
                    interval = BinaryPrimitives.ReadUInt16BigEndian(segment);
                    break;
                case 0xda: // SOS: all three components in a single baseline scan.
                    scanStart = pos + 2 + length;
                    return heightOffset != 0 && interval == (width + 7) / 8 &&
                           segment.Length == 10 && segment[0] == 3 &&
                           segment[1] == components[0] && segment[3] == components[3] && segment[5] == components[6] &&
                           segment[7] == 0 && segment[8] == 63 && segment[9] == 0;
                case 0xc4 or 0xdb or 0xfe: // Huffman tables, quantization tables, comment.
                case >= 0xe0 and <= 0xef: // APP metadata, including the color profile and JPEG color space.
                    break;
                default:
                    return false;
            }
            pos += 2 + length;
        }
        return false;
    }

    private static bool TryIndex(ReadOnlySpan<byte> data, int scanStart, int[] offsets, CancellationToken ct)
    {
        offsets[0] = scanStart;
        int next = 1;
        int pos = scanStart;
        while (pos < data.Length - 1)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(ScanBlockBytes, data.Length - 1 - pos);
            int distance = data.Slice(pos, count).IndexOf(MarkerPrefix);
            if (distance < 0)
            {
                pos += count;
                continue;
            }

            pos += distance;
            byte marker = data[pos + 1];
            if (marker == EndOfImage)
            {
                offsets[^1] = pos + 2;
                return next == offsets.Length - 1 && pos > offsets[next - 1];
            }
            if (marker != 0)
            {
                if (next >= offsets.Length - 1 || marker != FirstRestartMarker + (next - 1) % RestartCycle ||
                    pos == offsets[next - 1])
                    return false;
                offsets[next++] = pos + 2;
            }
            pos += 2;
        }
        return false;
    }

    private static void DecodeBand(byte* source, int[] offsets, int heightOffset, int width, int height, int y, int rows,
        Span<byte> pixels)
    {
        // Start on an RST cycle boundary so the re-framed scan keeps its original RST0–RST7 numbering.
        int first = y / (McuHeight * RestartCycle) * RestartCycle;
        int end = (y + rows + McuHeight - 1) / McuHeight;
        int bandHeight = Math.Min(height, end * McuHeight) - first * McuHeight;
        int headerLength = offsets[0];
        int scanLength = offsets[end] - 2 - offsets[first];
        int length = checked(headerLength + scanLength + 2);
        byte* storage = (byte*)NativeMemory.Alloc((nuint)length);
        try
        {
            var jpeg = new Span<byte>(storage, length);
            new ReadOnlySpan<byte>(source, headerLength).CopyTo(jpeg);
            BinaryPrimitives.WriteUInt16BigEndian(jpeg[heightOffset..], (ushort)bandHeight);
            new ReadOnlySpan<byte>(source + offsets[first], scanLength).CopyTo(jpeg[headerLength..]);
            jpeg[^2] = MarkerPrefix;
            jpeg[^1] = EndOfImage;
            NativeWic.DecodeJpegBand(jpeg, width, y - first * McuHeight, rows, pixels);
        }
        finally
        {
            NativeMemory.Free(storage);
        }
    }
}
