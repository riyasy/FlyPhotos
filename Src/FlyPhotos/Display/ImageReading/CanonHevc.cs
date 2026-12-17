#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// The HEVC images a Canon HDR PQ CR3 stores instead of JPEGs: PRVW (about 1620x1080) and, in track 1, the full-size
/// large preview as a grid of tiles. Each is rewrapped as an in-memory HEIF, so libheif decodes it and crops the grid.
/// </summary>
internal static class CanonHevc
{
    /// <summary>A HEIF holding the image, the full image's size and the file's clockwise rotation.</summary>
    public sealed record Image(byte[] Heif, int FullWidth, int FullHeight, int Rotation);

    private static readonly byte[] CanonUuid = Convert.FromHexString("85C0B687820F11E08111F4CE462B6A48");
    private static readonly byte[] PrvwUuid = Convert.FromHexString("EAF42B5E1C984B88B9FBB7DC406E4D16");

    // How the image's coded bitstream is described: the boxes after CISZ that HEIF reuses as item properties.
    internal sealed record Coding(int TileWidth, int TileHeight, byte[] Properties);

    /// <summary>
    /// PRVW, or with <paramref name="largest"/> the full-size large preview when the file has one. Null when the file
    /// has no HEVC image (a JPEG CR3).
    /// </summary>
    public static Image? Read(string path, bool largest)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1, FileOptions.RandomAccess);
        byte[]? moov = null;
        (long Offset, long Size) prvw = default;
        Span<byte> header = stackalloc byte[24];
        for (long at = 0; at + 8 <= file.Length && (moov == null || prvw.Size == 0);)
        {
            file.Position = at;
            if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < 8) break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size == 1) size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
            if (size < 8 || at + size > file.Length) break;
            if (header[4..8].SequenceEqual("moov"u8)) moov = ReadAt(file, at, size);
            else if (header[4..8].SequenceEqual("uuid"u8) && header[8..24].SequenceEqual(PrvwUuid)) prvw = (at, size);
            at += size;
        }
        if (moov == null) return null;

        int rotation = Rotation(moov);
        var grid = TrackGrid(moov);
        if (largest && grid is var (coding, rows, cols, width, height, sampleAt, sampleSize))
        {
            if (sampleSize > int.MaxValue) throw new InvalidDataException("CR3 sample too large");
            file.Position = sampleAt;
            return new Image(WrapAsHeif(coding, rows, cols, width, height, file, (int)sampleSize), width, height, rotation);
        }
        if (prvw.Size == 0) return null;
        var box = ReadAt(file, prvw.Offset, prvw.Size);
        if (Prvw(box) is not { } p) return null;
        using var data = new MemoryStream(box, p.DataOffset, p.DataLength, writable: false);
        return new Image(WrapAsHeif(p.Coding, 1, 1, p.Width, p.Height, data, p.DataLength),
            grid?.Width ?? p.Width, grid?.Height ?? p.Height, rotation);
    }

    private static byte[] ReadAt(FileStream file, long offset, long size)
    {
        if (size > int.MaxValue) throw new InvalidDataException("CR3 box too large");
        var bytes = new byte[size];
        file.Position = offset;
        file.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>The PRVW image in the PRVW uuid box: its visible size, coding and where its bitstream is in the box;
    /// null for a JPEG one.</summary>
    internal static (int Width, int Height, Coding Coding, int DataOffset, int DataLength)? Prvw(byte[] uuidBox)
    {
        var prvwBox = Find(uuidBox.AsSpan(24 + 8), "PRVW"); // past the uuid header and an 8-byte prefix
        if (prvwBox.Length < 24) return null;
        int width = BinaryPrimitives.ReadUInt16BigEndian(prvwBox[14..]);
        int height = BinaryPrimitives.ReadUInt16BigEndian(prvwBox[16..]);
        var items = prvwBox[24..];
        if (Describe(items) is not { } coding) return null;
        var imgd = Find(items, "IMGD");
        if (imgd.Length <= 8) return null;
        uuidBox.AsSpan().Overlaps(imgd, out int at);
        return (width, height, coding, at + 8, imgd.Length - 8);
    }

    /// <summary>Track 1's grid: coding, layout, output size and where its one sample is; null when it has none.</summary>
    private static (Coding Coding, int Rows, int Cols, int Width, int Height, long Offset, long Size)? TrackGrid(byte[] moov)
    {
        var stbl = Descend(moov.AsSpan(8), "trak", "mdia", "minf", "stbl");
        var craw = Find(Body(Find(stbl, "stsd"), 8), "CRAW");
        if (craw.Length < 90) return null;
        var hevc = Find(craw[90..], "HEVC"); // CRAW's sample-entry fields come first
        if (hevc.Length < 12) return null;
        var items = hevc[12..];
        var grid = Body(Find(items, "GRID"));
        if (grid.Length < 16 || Describe(items) is not { } coding) return null;
        var stsz = Body(Find(stbl, "stsz"));
        var co64 = Body(Find(stbl, "co64"));
        if (stsz.Length < 12 || co64.Length < 16) return null;
        // One sample: the shared size, else the table's first entry.
        long size = BinaryPrimitives.ReadUInt32BigEndian(stsz[4..]);
        if (size == 0 && stsz.Length >= 16) size = BinaryPrimitives.ReadUInt32BigEndian(stsz[12..]);
        long offset = (long)BinaryPrimitives.ReadUInt64BigEndian(co64[8..]);
        return (coding, grid[10] + 1, grid[11] + 1, BinaryPrimitives.ReadUInt16BigEndian(grid[12..]),
            BinaryPrimitives.ReadUInt16BigEndian(grid[14..]), offset, size);
    }

    // hvcC, colr and pixi become the HEIF item's properties as they are. The tile size is the SPS's: libheif rejects a
    // tile whose decoded size differs, and CISZ can give the visible size (R5 Mark II PRVW: 1664x1080, coded 1088).
    private static Coding? Describe(ReadOnlySpan<byte> items)
    {
        var cisz = Body(Find(items, "CISZ"));
        var hvcC = Find(items, "hvcC");
        if (cisz.Length < 12 || hvcC.IsEmpty) return null;
        byte[] properties = [.. hvcC, .. Find(items, "colr"), .. Find(items, "pixi")];
        var (width, height) = SpsSize(Body(hvcC)) ?? ((int)BinaryPrimitives.ReadUInt32BigEndian(cisz[4..]),
            (int)BinaryPrimitives.ReadUInt32BigEndian(cisz[8..]));
        return new Coding(width, height, properties);
    }

    /// <summary>The decoded picture size in the hvcC's SPS (H.265 7.3.2.2), conformance window applied; null when
    /// there is no SPS or it is cut short.</summary>
    internal static (int Width, int Height)? SpsSize(ReadOnlySpan<byte> hvcC)
    {
        if (hvcC.Length < 23) return null;
        int at = 23;
        for (int arrays = hvcC[22]; arrays > 0 && at + 3 <= hvcC.Length; arrays--)
        {
            int type = hvcC[at] & 0x3F, count = BinaryPrimitives.ReadUInt16BigEndian(hvcC[(at + 1)..]);
            at += 3;
            for (; count > 0 && at + 2 <= hvcC.Length; count--)
            {
                int length = BinaryPrimitives.ReadUInt16BigEndian(hvcC[at..]);
                if (at + 2 + length > hvcC.Length) return null;
                if (type == 33 && length > 2) return ReadSps(hvcC.Slice(at + 4, length - 2)); // past the NAL header
                at += 2 + length;
            }
        }
        return null;
    }

    private static (int Width, int Height)? ReadSps(ReadOnlySpan<byte> nal)
    {
        // RBSP: drop the emulation-prevention 03 of each 00 00 03.
        var rbsp = new List<byte>(nal.Length);
        for (int i = 0, zeros = 0; i < nal.Length; i++)
        {
            if (zeros >= 2 && nal[i] == 3) { zeros = 0; continue; }
            zeros = nal[i] == 0 ? zeros + 1 : 0;
            rbsp.Add(nal[i]);
        }
        int bit = 0;
        uint U(int n)
        {
            uint v = 0;
            for (; n > 0; n--, bit++)
            {
                if (bit >> 3 >= rbsp.Count) throw new EndOfStreamException();
                v = v << 1 | (uint)(rbsp[bit >> 3] >> (7 - (bit & 7)) & 1);
            }
            return v;
        }
        uint Ue()
        {
            int zeros = 0;
            while (U(1) == 0) if (++zeros > 31) throw new InvalidDataException();
            return (1u << zeros) - 1 + U(zeros);
        }
        try
        {
            U(4);
            int subLayers = (int)U(3);
            U(1);
            U(88 - 32); U(32); U(8); // general profile (88 bits) and level
            var profile = new bool[subLayers];
            var level = new bool[subLayers];
            for (int i = 0; i < subLayers; i++) { profile[i] = U(1) == 1; level[i] = U(1) == 1; }
            if (subLayers > 0) U(2 * (8 - subLayers));
            for (int i = 0; i < subLayers; i++)
            {
                if (profile[i]) { U(56); U(32); }
                if (level[i]) U(8);
            }
            Ue();
            uint chroma = Ue();
            if (chroma == 3 && U(1) == 1) chroma = 0; // separate colour planes: no subsampling
            int width = (int)Ue(), height = (int)Ue();
            if (U(1) == 1)
            {
                int subW = chroma is 1 or 2 ? 2 : 1, subH = chroma == 1 ? 2 : 1;
                width -= subW * (int)(Ue() + Ue());
                height -= subH * (int)(Ue() + Ue());
            }
            return width > 0 && height > 0 ? (width, height) : null;
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The tiles of a bitstream stored as [u32 length][length-prefixed NAL units], one run per tile.</summary>
    internal static List<(int Offset, int Length)> Tiles(ReadOnlySpan<byte> data)
    {
        var tiles = new List<(int, int)>();
        for (int at = 0; at + 4 <= data.Length;)
        {
            long length = BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
            if (length == 0 || at + 4 + length > data.Length) throw new InvalidDataException("Bad HEVC tile length");
            tiles.Add((at + 4, (int)length));
            at += 4 + (int)length;
        }
        return tiles;
    }

    /// <summary>
    /// A HEIF whose primary item is a <paramref name="rows"/> x <paramref name="cols"/> grid of HEVC tiles, cropped to
    /// <paramref name="width"/> x <paramref name="height"/>. A single image is a 1x1 grid: libheif crops it too.
    /// The sample (see <see cref="Tiles"/>) is read from <paramref name="sample"/> straight into the HEIF's mdat.
    /// </summary>
    internal static byte[] WrapAsHeif(Coding coding, int rows, int cols, int width, int height, Stream sample,
        int sampleLength)
    {
        int n = rows * cols, gridId = n + 1;
        byte[] gridData = [0, 0, (byte)(rows - 1), (byte)(cols - 1), .. U16(width), .. U16(height)];
        byte[] full0 = [0, 0, 0, 0];

        var ftyp = Box("ftyp", [.. "heic"u8, .. U32(0), .. "mif1"u8, .. "heic"u8]);
        var hdlr = Box("hdlr", [.. full0, .. U32(0), .. "pict"u8, .. new byte[12], 0]);
        var pitm = Box("pitm", [.. full0, .. U16(gridId)]);
        var infes = Enumerable.Range(1, gridId).SelectMany(id =>
            Box("infe", [2, 0, 0, 0, .. U16(id), .. U16(0), .. (id == gridId ? "grid"u8 : "hvc1"u8), 0]));
        var iinf = Box("iinf", [.. full0, .. U16(gridId), .. infes]);
        var iref = Box("iref", [.. full0, .. Box("dimg", [.. U16(gridId), .. U16(n),
            .. Enumerable.Range(1, n).SelectMany(U16)])]);
        // Properties 1..4: hvcC, colr, pixi as stored (whichever exist), then the tile and grid sizes.
        var ipco = Box("ipco", [.. coding.Properties, .. Box("ispe", [.. full0, .. U32(coding.TileWidth), .. U32(coding.TileHeight)]),
            .. Box("ispe", [.. full0, .. U32(width), .. U32(height)])]);
        int stored = CountBoxes(coding.Properties), tileSize = stored + 1, gridSize = stored + 2;
        byte[] Associations(int id) => id == gridId
            ? [.. U16(id), (byte)stored, .. Enumerable.Range(2, stored - 1).Select(i => (byte)i), (byte)gridSize]
            : [.. U16(id), (byte)(stored + 1), 0x81, .. Enumerable.Range(2, stored - 1).Select(i => (byte)i), (byte)tileSize];
        var ipma = Box("ipma", [.. full0, .. U32((uint)gridId), .. Enumerable.Range(1, gridId).SelectMany(Associations)]);
        var iprp = Box("iprp", [.. ipco, .. ipma]);

        // Each tile's extent skips its 4-byte length prefix in the sample; the grid descriptor follows the sample.
        byte[] Meta(uint sampleStart, List<(int Offset, int Length)> tiles)
        {
            var extents = new List<byte>();
            foreach (var (id, at, length) in tiles.Select((t, i) => (i + 1, sampleStart + (uint)t.Offset, t.Length))
                         .Append((gridId, sampleStart + (uint)sampleLength, gridData.Length)))
                extents.AddRange((byte[])[.. U16(id), .. U16(0), .. U16(1), .. U32(at), .. U32((uint)length)]);
            var iloc = Box("iloc", [.. full0, 0x44, 0x00, .. U16(gridId), .. extents]);
            return Box("meta", [.. full0, .. hdlr, .. pitm, .. iloc, .. iinf, .. iref, .. iprp]);
        }

        // meta's size depends only on the tile count, so the sample can be read in place before its extents are known.
        int metaLength = Meta(0, [.. Enumerable.Repeat((0, 0), n)]).Length;
        int sampleStart = ftyp.Length + metaLength + 8;
        long mdatLength = 8L + sampleLength + gridData.Length;
        var heif = new byte[checked(sampleStart + mdatLength - 8)];
        var data = heif.AsSpan(sampleStart, sampleLength);
        sample.ReadExactly(data);
        var tiles = Tiles(data);
        if (tiles.Count != n) throw new InvalidDataException($"{tiles.Count} tiles for a {rows}x{cols} grid");

        ftyp.CopyTo(heif, 0);
        Meta((uint)sampleStart, tiles).CopyTo(heif, ftyp.Length);
        BinaryPrimitives.WriteUInt32BigEndian(heif.AsSpan(sampleStart - 8), checked((uint)mdatLength));
        "mdat"u8.CopyTo(heif.AsSpan(sampleStart - 4));
        gridData.CopyTo(heif, sampleStart + sampleLength);
        return heif;
    }

    /// <summary>The clockwise rotation in CMT1, the EXIF IFD0 Canon keeps in its moov uuid box; 0 when absent.</summary>
    internal static int Rotation(byte[] moov)
    {
        var canon = Find(moov.AsSpan(8), "uuid", CanonUuid);
        byte[] tiff = canon.Length > 24 ? Body(Find(canon[24..], "CMT1")).ToArray() : [];
        if (tiff.Length < 8) return 0;
        bool le = tiff[0] == (byte)'I';
        uint U32At(int i) => le ? BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(i)) : BinaryPrimitives.ReadUInt32BigEndian(tiff.AsSpan(i));
        int U16At(int i) => le ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(i)) : BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(i));
        long ifd = U32At(4);
        if (ifd + 2 > tiff.Length) return 0;
        int count = U16At((int)ifd);
        for (int i = 0; i < count && ifd + 2 + 12 * (i + 1) <= tiff.Length; i++)
        {
            int entry = (int)ifd + 2 + 12 * i;
            if (U16At(entry) != 0x0112) continue;
            return U16At(entry + 8) switch { 6 => 90, 3 => 180, 8 => 270, _ => 0 };
        }
        return 0;
    }

    /// <summary>The first box of <paramref name="type"/> (and uuid, when given) in a run of boxes, header included;
    /// empty when there is none.</summary>
    internal static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> boxes, string type, byte[]? uuid = null)
    {
        while (boxes.Length >= 8)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(boxes);
            if (size < 8 || size > boxes.Length) return default;
            var box = boxes[..(int)size];
            if (Ascii.Equals(box[4..8], type) &&
                (uuid == null || (box.Length >= 24 && box[8..24].SequenceEqual(uuid))))
                return box;
            boxes = boxes[(int)size..];
        }
        return default;
    }

    // Descends through the first box of each type in turn; empty when one is missing.
    private static ReadOnlySpan<byte> Descend(ReadOnlySpan<byte> boxes, params string[] types)
    {
        foreach (var type in types) boxes = Body(Find(boxes, type));
        return boxes;
    }

    // A box's contents after its header and the given number of leading bytes; empty when too short.
    private static ReadOnlySpan<byte> Body(ReadOnlySpan<byte> box, int skip = 0) =>
        box.Length >= 8 + skip ? box[(8 + skip)..] : default;

    private static int CountBoxes(ReadOnlySpan<byte> boxes)
    {
        int count = 0;
        for (; boxes.Length >= 8; count++) boxes = boxes[(int)BinaryPrimitives.ReadUInt32BigEndian(boxes)..];
        return count;
    }

    internal static byte[] Box(string type, byte[] body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4));
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] U16(int v) => [(byte)(v >> 8), (byte)v];
    private static byte[] U32(long v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
}
