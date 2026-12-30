using System.Buffers.Binary;
using System.IO.Compression;
using FlyPhotos.Display.ExifReading;
using FlyPhotos.Display.ImageReading;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Exif.Makernotes;
using MetadataExtractor.Formats.FileSystem;
using MetadataExtractor.Formats.FileType;
using ExifReader = FlyPhotos.Display.ExifReading.ExifReader;

namespace FlyPhotos.Tests;

/// <summary>
/// The info panel's metadata read: TIFF-based files without loading them whole, and EXIF inside JPEG XL.
/// The sweep compares every file under FLY_EXIF_SWEEP_DIR with MetadataExtractor's own entry point;
/// inconclusive when the variable is not set.
/// </summary>
[TestClass]
public sealed class ExifReaderTests
{
    // Little-endian TIFF directory with one tag, Make = "Fly".
    private static readonly byte[] Ifd = [1, 0, 0x0F, 1, 2, 0, 4, 0, 0, 0, (byte)'F', (byte)'l', (byte)'y', 0, 0, 0, 0, 0];
    private static readonly byte[] Tiff = [0x49, 0x49, 42, 0, 8, 0, 0, 0, .. Ifd];
    private static readonly byte[] Exif = [0, 0, 0, 0, .. Tiff];

    private static readonly byte[] Start = [0, 0, 0, 12, .. "JXL "u8, 0x0D, 0x0A, 0x87, 0x0A, .. Box("ftyp", [.. "jxl "u8, 0, 0, 0, 0, .. "jxl "u8])];
    private static readonly byte[] Pixels = Box("jxlc", new byte[1000]);

    [TestMethod]
    public void Jxl_exif_is_found_wherever_and_however_it_is_stored()
    {
        Assert.AreEqual("Fly", JxlMake(Pixels, Box("Exif", Exif)), "after the pixels");
        Assert.AreEqual("Fly", JxlMake(Box("Exif", Exif), Pixels), "before the pixels");
        Assert.AreEqual("Fly", JxlMake(Pixels, Box("brob", [.. "Exif"u8, .. Pack(Exif)])), "Brotli");
        Assert.AreEqual("Fly", JxlMake(Box("Exif", [0, 0, 0, 6, .. "Exif\0\0"u8, .. Tiff])), "TIFF header at an offset");
        Assert.AreEqual("Fly", JxlMake(Pixels, [0, 0, 0, 0, .. "Exif"u8, .. Exif]), "box to the end of the file");
        Assert.AreEqual("Fly", JxlMake([0, 0, 0, 1, .. "jxlc"u8, .. Big(1016), .. new byte[1000]], Box("Exif", Exif)), "64-bit box size");
    }

    [TestMethod]
    public void Jxl_without_usable_exif_gives_nothing()
    {
        Assert.IsNull(JxlMake(Pixels), "no metadata");
        Assert.IsNull(JxlMake([0, 0, 0, 3, .. "Exif"u8, .. Exif]), "box smaller than its header");
        Assert.IsNull(JxlMake([0, 0, 0, 1, .. "Exif"u8, .. Big(-1), .. Exif]), "negative size");
        Assert.IsNull(JxlMake(Box("Exif", [0xFF, 0xFF, 0xFF, 0xFF, .. Tiff])), "offset past the end");
        Assert.IsNull(JxlMake(Box("brob", [.. "Exif"u8, .. Enumerable.Repeat((byte)0xAB, 300)])), "Brotli garbage");
        Assert.IsEmpty(JxlExifReader.Read(new MemoryStream([0xFF, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12])), "bare codestream");
        Assert.IsEmpty(JxlExifReader.Read(new MemoryStream()), "empty file");
    }

    [TestMethod]
    public void A_jxl_box_that_unpacks_too_large_is_dropped()
        => Assert.IsNull(JxlMake(Box("brob", [.. "Exif"u8, .. Pack([.. Exif, .. new byte[17 * 1024 * 1024]])])));

    [TestMethod]
    public void Damaged_xmp_in_a_jxl_keeps_the_exif()
        => Assert.AreEqual("Fly", JxlMake(Box("xml ", [.. Enumerable.Range(1, 200).Select(i => (byte)(i * 37))]), Box("Exif", Exif)));

    [TestMethod]
    public void An_unusable_exif_box_in_a_jxl_does_not_hide_a_good_one()
    {
        Assert.AreEqual("Fly", JxlMake(Box("Exif", [0xFF, 0xFF, 0xFF, 0xFF, .. Tiff]), Box("Exif", Exif)), "offset past the end");
        Assert.AreEqual("Fly", JxlMake(Box("Exif", [0, 0, 0, 0]), Box("Exif", Exif)), "no TIFF");
        Assert.AreEqual("Fly", JxlMake(Box("brob", "Exif"u8.ToArray()), Box("Exif", Exif)), "empty Brotli");
    }

    [TestMethod]
    public void A_damaged_file_still_gives_its_name_and_size()
    {
        byte[] cutTiff = [0x49, 0x49, 42, 0];
        byte[] cutPng = [0x89, .. "PNG\r\n"u8, 0x1A, 0x0A, 0, 0, 0, 13, .. "IH"u8];
        foreach (var (extension, content) in new[] { (".tif", cutTiff), (".png", cutPng), (".jpg", []) })
            WithFile(extension, content, path =>
                Assert.IsInstanceOfType<FileMetadataDirectory>(ExifReader.ReadDirectories(path).Single(), extension));
    }

    [TestMethod]
    public void A_tiff_with_its_tags_at_the_end_is_not_read_into_memory()
    {
        const int pixels = 4 * 1024 * 1024;
        byte[] header = [0x49, 0x49, 42, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 8 + pixels);
        WithFile(".tif", [.. header, .. new byte[pixels], .. Ifd], path =>
        {
            ExifReader.ReadDirectories(path); // first use allocates the library's tables
            var before = GC.GetAllocatedBytesForCurrentThread();
            var directories = ExifReader.ReadDirectories(path);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.AreEqual("Fly", Make(directories));
            Assert.IsLessThan(1024 * 1024, allocated);
        });
    }

    [TestMethod]
    public void A_file_no_reader_knows_still_gives_its_name_and_size()
        => WithFile(".svg", "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(),
            path => Assert.IsInstanceOfType<FileMetadataDirectory>(ExifReader.ReadDirectories(path).Single()));

    [TestMethod]
    public void A_cancelled_read_stops_and_the_next_one_works()
    {
        // 400 blocks of 255 bytes: the library hops through a GIF with two small reads per block.
        byte[] gif = [.. "GIF89a"u8, 1, 0, 1, 0, 0, 0, 0, 0x21, 0xFE,
            .. Enumerable.Repeat((byte[])[255, .. new byte[255]], 400).SelectMany(b => b), 0, 0x3B];
        WithFile(".gif", gif, path =>
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() => ExifReader.ReadDirectories(path, cancelled.Token));
            Assert.Throws<OperationCanceledException>(() => ExifReader.ReadAsync(path, cancelled.Token).GetAwaiter().GetResult());

            var data = ExifReader.ReadAsync(path, CancellationToken.None).GetAwaiter().GetResult();
            Assert.AreEqual(Path.GetFileName(path), data.Summary[0].Value);
        });
    }

    [TestMethod]
    public void A_file_that_is_gone_gives_an_empty_panel()
    {
        foreach (var extension in new[] { ".jpg", ".dds" })
        {
            var gone = Path.Combine(Path.GetTempPath(), "FlyExifGone_" + Guid.NewGuid().ToString("N") + extension);
            Assert.IsEmpty(ExifReader.ReadAsync(gone, CancellationToken.None).GetAwaiter().GetResult().Summary, extension);
        }
    }

    [TestMethod]
    public void A_tag_the_library_cannot_format_does_not_empty_show_all()
    {
        // 16 is a noise reduction flag the library doesn't know, and its description throws (TG-5, TG-6, TG-7).
        var olympus = new OlympusCameraSettingsMakernoteDirectory();
        olympus.Set(OlympusCameraSettingsMakernoteDirectory.TagNoiseReduction, (ushort)16);
        olympus.Set(OlympusCameraSettingsMakernoteDirectory.TagMeteringMode, (ushort)2);
        Assert.Throws<ArgumentOutOfRangeException>(() => olympus.GetDescription(OlympusCameraSettingsMakernoteDirectory.TagNoiseReduction));

        var fields = ExifReader.BuildAll([olympus]).Single().Fields;

        Assert.AreEqual("Metering Mode", fields.Single().Label);
    }

    [TestMethod]
    public void Sweep_gives_the_same_tags_as_the_library()
    {
        var dir = Environment.GetEnvironmentVariable("FLY_EXIF_SWEEP_DIR");
        if (dir == null) Assert.Inconclusive("FLY_EXIF_SWEEP_DIR not set");

        int same = 0, alsoFailed = 0, unknown = 0, jxlWithExif = 0;
        var wrong = new List<string>();
        Parallel.ForEach(System.IO.Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories),
            new ParallelOptions { MaxDegreeOfParallelism = 3 }, path =>
        {
            List<string>? expected = null, actual = null;
            var unsupported = false;
            try { expected = Tags(ImageMetadataReader.ReadMetadata(path)); }
            catch (ImageProcessingException ex) { unsupported = ex.Message.Contains("could not be determined"); }
            catch (Exception) { }
            IReadOnlyList<MetadataExtractor.Directory> read = [];
            try { read = ExifReader.ReadDirectories(path); actual = Tags(read); }
            catch (Exception) { }

            lock (wrong)
            {
                if (unsupported && actual != null) { unknown++; if (read.OfType<ExifIfd0Directory>().Any()) jxlWithExif++; }
                else if (expected == null && read is [FileMetadataDirectory]) alsoFailed++;
                else if (expected != null && actual != null && expected.SequenceEqual(actual)) same++;
                else wrong.Add(path);
            }
        });

        Console.WriteLine($"{same} the same, {alsoFailed} the library fails on, {unknown} the library doesn't know ({jxlWithExif} of them now with EXIF)");
        Assert.IsEmpty(wrong, string.Join("\n", wrong.Take(20)));
        Assert.IsGreaterThan(0, same);
    }

    private static List<string> Tags(IEnumerable<MetadataExtractor.Directory> directories)
        => directories.SelectMany(d => d.Tags.Select(t => $"{d.Name}/{t.Name}={Describe(t)}")).ToList();

    private static string? Describe(Tag tag)
    {
        try { return tag.Description; }
        catch (Exception ex) { return $"threw {ex.GetType().Name}"; }
    }

    private static string? Make(IEnumerable<MetadataExtractor.Directory> directories)
        => directories.OfType<ExifIfd0Directory>().FirstOrDefault()?.GetDescription(ExifDirectoryBase.TagMake);

    private static string? JxlMake(params byte[][] boxes)
        => Make(JxlExifReader.Read(new MemoryStream([.. Start, .. boxes.SelectMany(b => b)])));

    private static byte[] Box(string type, byte[] content) => CanonHevc.Box(type, content);

    private static byte[] Big(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Pack(byte[] content)
    {
        using var packed = new MemoryStream();
        using (var brotli = new BrotliStream(packed, CompressionLevel.Fastest, leaveOpen: true)) brotli.Write(content);
        return packed.ToArray();
    }

    private static void WithFile(string extension, byte[] content, Action<string> test)
    {
        var path = Path.Combine(Path.GetTempPath(), "FlyExifTest_" + Guid.NewGuid().ToString("N") + extension);
        File.WriteAllBytes(path, content);
        try { test(path); }
        finally { File.Delete(path); }
    }
}
