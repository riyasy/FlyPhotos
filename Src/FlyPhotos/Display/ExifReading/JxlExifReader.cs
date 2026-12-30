#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using MetadataExtractor.Formats.Xmp;
using MetadataExtractor.IO;
using NLog;

namespace FlyPhotos.Display.ExifReading;

// MetadataExtractor can't open a JPEG XL, but it can parse the EXIF and XMP inside one. This walks
// the container's boxes to find them, without touching the pixels.
internal static class JxlExifReader
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    // Stops a small Brotli box from unpacking into gigabytes.
    private const int MaxMetadataBytes = 16 * 1024 * 1024;

    private const uint BoxExif = 0x45786966;   // "Exif"
    private const uint BoxXmp = 0x786D6C20;    // "xml "
    private const uint BoxBrotli = 0x62726F62; // "brob": another box, compressed

    private static ReadOnlySpan<byte> Signature => [0, 0, 0, 12, (byte)'J', (byte)'X', (byte)'L', (byte)' ', 0x0D, 0x0A, 0x87, 0x0A];

    /// <summary>Empty when the stream is not a JXL container, or holds no metadata.</summary>
    public static List<MetadataExtractor.Directory> Read(Stream stream)
    {
        var (exif, xmp) = FindMetadata(stream);
        var directories = new List<MetadataExtractor.Directory>();
        if (exif != null)
            directories.AddRange(new MetadataExtractor.Formats.Exif.ExifReader().Extract(new ByteArrayReader(exif), 0));
        if (xmp != null)
        {
            // XmpCore throws several exception types on damaged XMP; the EXIF is still good.
            try { directories.Add(new XmpReader().Extract(xmp)); }
            catch (Exception ex) { Logger.Warn(ex, "Skipped damaged XMP in a JXL"); }
        }
        return directories;
    }

    private static (byte[]? Exif, byte[]? Xmp) FindMetadata(Stream stream)
    {
        byte[]? exif = null, xmp = null;
        Span<byte> buffer = stackalloc byte[12];
        stream.Position = 0;
        if (!Fill(stream, buffer) || !buffer.SequenceEqual(Signature)) return default;

        var length = stream.Length;
        for (var box = 12L; box <= length - 8 && (exif == null || xmp == null);)
        {
            stream.Position = box;
            if (!Fill(stream, buffer[..8])) break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(buffer);
            var type = BinaryPrimitives.ReadUInt32BigEndian(buffer[4..]);
            var header = 8;
            if (size == 1)
            {
                if (!Fill(stream, buffer[..8])) break;
                size = BinaryPrimitives.ReadInt64BigEndian(buffer);
                header = 16;
            }
            // 0 means the box runs to the end of the file; a cut-off file is treated the same way.
            if (size == 0 || size > length - box) size = length - box;
            if (size < header) break;

            var content = size - header;
            var packed = type == BoxBrotli;
            if (packed)
            {
                if (!Fill(stream, buffer[..4])) break;
                type = BinaryPrimitives.ReadUInt32BigEndian(buffer);
                content -= 4;
            }
            if (type == BoxExif) exif ??= TiffPart(ReadContent(stream, content, packed));
            else if (type == BoxXmp) xmp ??= ReadContent(stream, content, packed);
            box += size;
        }
        return (exif, xmp);
    }

    private static byte[]? ReadContent(Stream stream, long size, bool packed)
    {
        if (size is <= 0 or > MaxMetadataBytes) return null;
        var bytes = new byte[size];
        if (!Fill(stream, bytes)) return null;
        return packed ? Unpack(bytes) : bytes;
    }

    private static bool Fill(Stream stream, Span<byte> buffer)
        => stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) == buffer.Length;

    private static byte[]? Unpack(byte[] packed)
    {
        try
        {
            using var brotli = new BrotliStream(new MemoryStream(packed), CompressionMode.Decompress);
            using var result = new MemoryStream();
            var chunk = new byte[16 * 1024];
            for (int read; (read = brotli.Read(chunk)) > 0;)
            {
                if (result.Length + read > MaxMetadataBytes) return null;
                result.Write(chunk, 0, read);
            }
            return result.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            return null;
        }
    }

    // The EXIF box starts with the distance from the end of that field to the TIFF header.
    private static byte[]? TiffPart(byte[]? box)
    {
        if (box is not { Length: >= 12 }) return null;
        var start = 4L + BinaryPrimitives.ReadUInt32BigEndian(box);
        return start <= box.Length - 8 ? box[(int)start..] : null;
    }
}
