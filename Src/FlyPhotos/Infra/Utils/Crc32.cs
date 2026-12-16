using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FlyPhotos.Infra.Utils;

public static class Crc32
{
    // Slicing-by-8 tables (8 x 256 entries, 8 KiB) to break the 1-byte loop-carried dependency chain.
    private static readonly uint[] Tables = BuildTables();

    private static uint[] BuildTables()
    {
        const uint poly = 0xEDB88320;
        var tables = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++) c = (c & 1) == 1 ? (c >> 1) ^ poly : c >> 1;
            tables[i] = c;
        }
        for (int t = 1; t < 8; t++)
        {
            int prev = (t - 1) * 256, curr = t * 256;
            for (int i = 0; i < 256; i++)
            {
                uint c = tables[prev + i];
                tables[curr + i] = (c >> 8) ^ tables[c & 0xFF];
            }
        }
        return tables;
    }

    /// <summary>Computes the CRC-32 checksum of <paramref name="d" />.</summary>
    public static uint Compute(byte[] d) => Compute(d.AsSpan());

    /// <summary>
    ///     Computes the CRC-32 checksum of <paramref name="d" /> without allocating.
    /// </summary>
    public static uint Compute(ReadOnlySpan<byte> d)
    {
        uint crc = 0xFFFFFFFF;
        ref uint t = ref MemoryMarshal.GetArrayDataReference(Tables);
        ref byte p = ref MemoryMarshal.GetReference(d);
        int i = 0, len = d.Length;

        if (BitConverter.IsLittleEndian)
        {
            // Slicing-by-8: process 8 bytes per step with 8 independent table lookups so the CPU pipelines them.
            int vecEnd = len - 7;
            for (; i < vecEnd; i += 8)
            {
                uint one = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, i)) ^ crc;
                uint two = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, i + 4));
                crc = Unsafe.Add(ref t, 7 * 256 + (one & 0xFF))
                    ^ Unsafe.Add(ref t, 6 * 256 + ((one >> 8) & 0xFF))
                    ^ Unsafe.Add(ref t, 5 * 256 + ((one >> 16) & 0xFF))
                    ^ Unsafe.Add(ref t, 4 * 256 + (one >> 24))
                    ^ Unsafe.Add(ref t, 3 * 256 + (two & 0xFF))
                    ^ Unsafe.Add(ref t, 2 * 256 + ((two >> 8) & 0xFF))
                    ^ Unsafe.Add(ref t, 1 * 256 + ((two >> 16) & 0xFF))
                    ^ Unsafe.Add(ref t, two >> 24);
            }
        }

        // Standard 1-byte-at-a-time tail for the remaining 0..7 bytes.
        for (; i < len; i++)
            crc = (crc >> 8) ^ Unsafe.Add(ref t, (crc ^ Unsafe.Add(ref p, i)) & 0xFF);
        return ~crc;
    }
}