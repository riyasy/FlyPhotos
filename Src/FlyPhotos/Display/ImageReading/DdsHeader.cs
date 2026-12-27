#nullable enable
using System;
using System.Buffers.Binary;

namespace FlyPhotos.Display.ImageReading;

/// <summary>Parsed 128-byte DDS header plus file length on disk, read without loading pixel data.</summary>
internal readonly record struct DdsHeaderInfo(ImageSize Size, uint MipMapCount, long FileBytes)
{
    /// <summary>The longest side of the mip level DirectXTex's PickMip chooses for <paramref name="targetMax"/>.</summary>
    public int PickedMipMaxSide(int targetMax = (int)WicFrame.PreviewMaxSize)
    {
        int max = Size.MaxSide;
        if (MipMapCount <= 1 || max <= targetMax) return max;
        int picked = max;
        int count = (int)Math.Min(MipMapCount, 31u);
        for (int i = 1; i < count; i++)
        {
            int side = Math.Max(1, max >> i);
            if (side < targetMax) break;
            picked = side;
        }
        return picked;
    }

    /// <summary>True when a stored mip level avoids decompressing and resizing the full top level.</summary>
    public bool HasSmallMip(int targetMax = (int)WicFrame.PreviewMaxSize) =>
        MipMapCount > 1 && PickedMipMaxSide(targetMax) <= targetMax * 2;
}

/// <summary>Header-only DDS parser for size, mipmap count, and file length.</summary>
internal static class DdsHeader
{
    public const int HeaderSize = 128;
    private const uint DdsHeaderStructSize = 124;
    private const uint DdsdMipMapCount = 0x20000;

    public static bool TryParse(ReadOnlySpan<byte> header, long fileBytes, out DdsHeaderInfo info)
    {
        info = default;
        if (header.Length < HeaderSize || !header.StartsWith("DDS "u8)) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != DdsHeaderStructSize) return false;

        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        uint height = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        if (width == 0 || height == 0 || width > int.MaxValue || height > int.MaxValue) return false;

        uint mipCount = (flags & DdsdMipMapCount) != 0
            ? Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(header[28..]))
            : 1u;
        info = new DdsHeaderInfo(new ImageSize((int)width, (int)height), mipCount, Math.Max(0, fileBytes));
        return true;
    }
}
