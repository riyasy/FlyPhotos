using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

/// <summary>The HEVC images of a Canon HDR PQ CR3: parsing and HEIF wrapping, then the real files under FLY_CR3_DIR.</summary>
[TestClass]
public sealed class CanonHevcTests
{
    [TestMethod]
    public void Tiles_splits_runs_of_length_and_bytes()
    {
        byte[] data = [0, 0, 0, 2, 0xA, 0xB, 0, 0, 0, 1, 0xC];
        var tiles = CanonHevc.Tiles(data);
        CollectionAssert.AreEqual(new[] { (4, 2), (10, 1) }, tiles);
    }

    [TestMethod]
    public void Tiles_rejects_a_length_past_the_end() =>
        Assert.ThrowsExactly<InvalidDataException>(() => CanonHevc.Tiles([0, 0, 0, 5, 1, 2]));

    [TestMethod]
    public void WrapAsHeif_makes_the_grid_the_primary_item_over_the_tiles()
    {
        byte[] properties = [.. Box("hvcC", [1, 2, 3]), .. Box("colr", [4]), .. Box("pixi", [5])];
        var coding = new CanonHevc.Coding(2752, 1856, properties);
        var tiles = Enumerable.Range(1, 4).Select(i => Enumerable.Repeat((byte)i, i * 10).ToArray()).ToList();
        // The sample as stored: each tile behind its big-endian u32 length.
        byte[] sample = [.. tiles.SelectMany(t => (byte[])[0, 0, 0, (byte)t.Length, .. t])];

        var heif = CanonHevc.WrapAsHeif(coding, 2, 2, 5472, 3648, new MemoryStream(sample), sample.Length);

        var meta = CanonHevc.Find(heif, "meta")[12..].ToArray();
        Assert.AreEqual(5, BinaryPrimitives.ReadUInt16BigEndian(CanonHevc.Find(meta, "pitm")[12..]));
        var iinf = CanonHevc.Find(meta, "iinf")[14..].ToArray();
        Assert.AreEqual("grid", Encoding.ASCII.GetString(Items(iinf).Last()[16..20]));

        // iloc v0, 4-byte offsets and lengths: each tile's extent holds that tile, the grid's its descriptor.
        var iloc = CanonHevc.Find(meta, "iloc")[16..].ToArray();
        for (int item = 0; item < 5; item++)
        {
            var entry = iloc.AsSpan(item * 14);
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[6..]), length = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[10..]);
            var expected = item < 4 ? tiles[item].ToArray() : [0, 0, 1, 1, 0x15, 0x60, 0x0E, 0x40];
            CollectionAssert.AreEqual(expected, heif.AsSpan(offset, length).ToArray(), $"item {item + 1}");
        }

        var ipco = CanonHevc.Find(CanonHevc.Find(meta, "iprp")[8..], "ipco")[8..].ToArray();
        Assert.AreEqual(5, Items(ipco).Count, "hvcC, colr, pixi, tile ispe, grid ispe");
    }

    [TestMethod]
    public void Rotation_reads_the_orientation_in_CMT1()
    {
        // A little-endian TIFF with one IFD0 entry: Orientation (0x112), SHORT, 6 = 90° clockwise.
        byte[] tiff = [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
        byte[] uuid = Convert.FromHexString("85C0B687820F11E08111F4CE462B6A48");
        var moov = Box("moov", Box("uuid", [.. uuid, .. Box("CMT1", tiff)]));
        Assert.AreEqual(90, CanonHevc.Rotation(moov));
        Assert.AreEqual(0, CanonHevc.Rotation(Box("moov", Box("mvhd", [0]))));
    }

    /// <summary>The tile size is the SPS's coded size, not CISZ: an R5 Mark II PRVW's CISZ says 1664x1080, its SPS 1088,
    /// and libheif fails on the mismatch. PRVW hvcC bodies from raw.pixls.us R5m2 RAW.CR3 and AJKC0638.CR3.</summary>
    [TestMethod]
    [DataRow("0104080000009D200000000096F000FCFEFAFA00000F03A00001001640010C01FFFF0408000003009D200000030000967024A1000100654201010408000003009D20000003000096B00340801104D95EEDBE411264EB2511441A6C9D64A2290926BAF5FFEBFAFD7FEBF5445104935D7AFFF5FD7EBFF5FAC8A4924D75EBFFD7F5FAFFD7EA88A224935D7AFFF5FD7EBFF5FAC894448C2440240EE10082A2000100074401C072B01490", 1664, 1088)]
    [DataRow("0124080000009D200000000078F000FCFEFAFA00000F03A00001001640010C01FFFF2408000003009D200000030000787024A1000100654201012408000003009D20000003000078B00330801104D95EADBE411264EB2511441A6C9D64A2290926BAF5FFEBFAFD7FEBF5445104935D7AFFF5FD7EBFF5FAC8A4924D75EBFFD7F5FAFFD7EA88A224935D7AFFF5FD7EBFF5FAC894448C2440240EE10082A2000100074401C073C05240", 1632, 1088)]
    public void The_tile_size_comes_from_the_sps(string hvcC, int width, int height)
    {
        var full = Convert.FromHexString(hvcC);
        Assert.AreEqual((width, height), CanonHevc.SpsSize(full));
        Assert.IsNull(CanonHevc.SpsSize(full[..40]), "hvcC cut short");
        // An SPS whose own length says 10 bytes: the parser runs out inside the profile.
        int sps = full.AsSpan().IndexOf(new byte[] { 0xA1, 0x00, 0x01 }) + 3;
        byte[] shortSps = [.. full[..sps], 0, 10, .. full[(sps + 2)..(sps + 12)]];
        Assert.IsNull(CanonHevc.SpsSize(shortSps), "SPS cut short");
    }

    /// <summary>
    /// With RAW decoding off, an HDR PQ CR3 shows its HEVC images and is never developed: the PRVW scaled as the
    /// preview, the full-size large preview as the HQ (LibRaw and Rawler). Prints the develops' times beside them.
    /// Inconclusive when FLY_CR3_DIR is not set.
    /// </summary>
    [TestMethod]
    public async Task An_hdr_cr3_shows_its_hevc_images()
    {
        string? dir = Environment.GetEnvironmentVariable("FLY_CR3_DIR");
        if (dir is null) Assert.Inconclusive("FLY_CR3_DIR not set");

        AppConfig.Settings = new AppSettings { DecodeRawData = false };
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        int hdr = 0;
        foreach (var path in Directory.GetFiles(dir, "*.cr3"))
        {
            string name = Path.GetFileName(path);
            if (CanonHevc.Read(path, largest: false) is null)
            {
                Console.WriteLine($"{name}: no HEVC image");
                continue;
            }
            hdr++;
            var sw = Stopwatch.StartNew();
            var preview = (await Decoders.LibRawEmbedded.Execute(ctrl, new ImageFile(path), CancellationToken.None)).Item;
            long previewMs = sw.ElapsedMilliseconds;
            Assert.IsNotNull(preview, name);
            var p = preview.Bitmap.SizeInPixels;
            var metadata = preview.Metadata;
            preview.Release();

            sw.Restart();
            var hq = (StaticHqDisplayItem?)(await Decoders.LibRawHq.Execute(ctrl, new ImageFile(path), CancellationToken.None)).Item;
            long hqMs = sw.ElapsedMilliseconds;
            Assert.IsNotNull(hq, name);
            var h = hq.Bitmap.SizeInPixels;
            hq.Release();

            sw.Restart();
            var rawler = (StaticHqDisplayItem?)(await Decoders.Rawler.Execute(ctrl, new ImageFile(path), CancellationToken.None)).Item;
            long rawlerMs = sw.ElapsedMilliseconds;
            Assert.IsNotNull(rawler, name);
            var r = rawler.Bitmap.SizeInPixels;
            rawler.Release();

            sw.Restart();
            var developed = (await Decoders.LibRawDeveloped.Execute(ctrl, new ImageFile(path), CancellationToken.None)).Item;
            long developMs = sw.ElapsedMilliseconds;
            developed?.Release();

            // The full develop "Decode RAW data" on runs, for comparison.
            AppConfig.Settings.DecodeRawData = true;
            sw.Restart();
            var full = (StaticHqDisplayItem?)(await Decoders.LibRawHq.Execute(ctrl, new ImageFile(path), CancellationToken.None)).Item;
            long fullMs = sw.ElapsedMilliseconds;
            var f = full!.Bitmap.SizeInPixels;
            full.Release();
            AppConfig.Settings.DecodeRawData = false;

            Console.WriteLine($"{name}: preview {p.Width}x{p.Height} in {previewMs} ms (half develop {developMs} ms), " +
                              $"HQ {h.Width}x{h.Height} in {hqMs} ms, Rawler HQ in {rawlerMs} ms " +
                              $"(full develop {f.Width}x{f.Height} in {fullMs} ms)");
            Assert.AreEqual(WicFrame.PreviewMaxSize, Math.Max(p.Width, p.Height), name);
            Assert.AreEqual(((double)h.Width, (double)h.Height), (metadata.FullWidth, metadata.FullHeight), $"{name}: HQ is the full size");
            Assert.AreEqual(h, r, $"{name}: Rawler's HQ is the same large preview");
        }
        if (hdr == 0) Assert.Inconclusive("No HDR PQ CR3 in FLY_CR3_DIR");
    }

    /// <summary>WIC, the RAW fallback, decodes these CR3s in full, colour management off and on. Inconclusive when
    /// FLY_CR3_DIR is not set.</summary>
    [TestMethod]
    public async Task Wic_decodes_a_cr3_in_full()
    {
        string? dir = Environment.GetEnvironmentVariable("FLY_CR3_DIR");
        if (dir is null) Assert.Inconclusive("FLY_CR3_DIR not set");

        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        foreach (bool color in new[] { false, true })
        foreach (var path in Directory.GetFiles(dir, "*.cr3"))
        {
            AppConfig.Settings = new AppSettings { DecodeRawData = true, ColorManagement = color };
            using var image = new ImageFile(path);
            var hq = (await WicReader.GetHq(ctrl, image, isRaw: true)).Item!;
            var size = hq.Bitmap.SizeInPixels;
            hq.Release();
            Assert.IsTrue(size.Width > 5000, $"{Path.GetFileName(path)}, colour {color}: {size.Width}x{size.Height}");
        }
    }

    private static byte[] Box(string type, byte[] body) => CanonHevc.Box(type, body);

    private static List<byte[]> Items(byte[] boxes)
    {
        var items = new List<byte[]>();
        for (int at = 0; at + 8 <= boxes.Length;)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(boxes.AsSpan(at));
            items.Add(boxes[at..(at + size)]);
            at += size;
        }
        return items;
    }
}
