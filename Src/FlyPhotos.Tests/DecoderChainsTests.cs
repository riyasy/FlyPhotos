using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Display.State;

namespace FlyPhotos.Tests;

[TestClass]
public sealed class DecoderChainsTests
{
    private static HashSet<string> Set(params string[] e) => new(e, StringComparer.OrdinalIgnoreCase);

    private static readonly CodecSupport Codecs = new(
        wic: Set(".jpg", ".png", ".gif", ".webp", ".bmp", ".tif", ".heic", ".nef", ".dng", ".jxl", ".dds"),
        wicRaw: Set(".nef", ".dng"),
        magick: Set(".jpg", ".png", ".webp", ".heic", ".avif", ".psd", ".nef", ".dng", ".jxl", ".tga", ".dds"),
        rawler: Set(".nef"),
        libRaw: Set(".nef", ".dng"));

    private static readonly ReadOptions Defaults = new(false, new[] { RawDecoder.LibRaw, RawDecoder.Rawler, RawDecoder.WIC });

    private static FormatPlan Plan(string ext, ReadOptions? options = null, CodecSupport? codecs = null)
    {
        var c = codecs ?? Codecs;
        return FormatRegistry.For(ImageIdentity.FromExtension(ext, c), options ?? Defaults, c);
    }

    private static string[] Names(PreviewDecoder[] steps) => steps.Select(s => s.Name).ToArray();
    private static string[] Names(HqDecoder[] steps) => steps.Select(s => s.Name).ToArray();
    private static string[] FirstOpenNames(FormatPlan plan) =>
        plan.FirstOpenEmbedded.Select(s => s.Name).Concat(plan.Hq.Select(s => s.Name)).ToArray();

    [TestMethod]
    public void Heic_full_image_tries_libheif_then_wic_then_magick() =>
        CollectionAssert.AreEqual(new[] { "HeifHq", "WicHq", "MagickHq" }, Names(Plan(".heic").Hq));

    [TestMethod]
    public void Avif_skips_codecs_that_cannot_read_it() =>
        CollectionAssert.AreEqual(new[] { "AvifHq", "MagickHq" }, Names(Plan(".avif").Hq));

    [TestMethod]
    public void First_photo_uses_embedded_preview_unless_open_exit_zoom()
    {
        CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly", "HeifHq", "WicHq", "MagickHq" }, FirstOpenNames(Plan(".heic")));
        CollectionAssert.AreEqual(new[] { "HeifHq", "WicHq", "MagickHq" },
            FirstOpenNames(Plan(".heic", Defaults with { SkipEmbedded = true })));
    }

    [TestMethod]
    public void First_heif_photo_never_generates_a_preview_but_the_strip_does()
    {
        CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly", "AvifHq", "MagickHq" }, FirstOpenNames(Plan(".avif")));
        CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly", "HeifResized", "WicResized", "MagickResized" }, Names(Plan(".heic").Preview));
    }

    [TestMethod]
    public void Window_positions_come_nearest_first_with_the_one_before_winning_a_tie()
    {
        CollectionAssert.AreEqual(new[] { 3, 2, 4, 1, 5, 0 }, KeyWindow.NearestFirst(6, 3, 300).ToList());
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, KeyWindow.NearestFirst(6, 0, 2).ToList(), "clamped at the start");
        CollectionAssert.AreEqual(new[] { 5, 4 }, KeyWindow.NearestFirst(6, 5, 1).ToList(), "clamped at the end");
        Assert.AreEqual(0, KeyWindow.NearestFirst(6, -1, 300).Count(), "no centre");
    }

    [TestMethod]
    public void Preview_chains_put_embedded_decoders_before_resizes_and_fallbacks()
    {
        CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly", "HeifResized", "WicResized", "MagickResized" }, Names(Plan(".heic").Preview));
        CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly", "HeifResized", "MagickResized" }, Names(Plan(".avif").Preview));
        var avifWithWic = new CodecSupport(Set(".avif"), Set(), Set(".avif"), Set(), Set());
        CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly", "HeifResized", "WicResized", "MagickResized" }, Names(Plan(".avif", codecs: avifWithWic).Preview));
        CollectionAssert.AreEqual(new[] { "JxlResized", "MagickResized" }, Names(Plan(".jxl").Preview));
        CollectionAssert.AreEqual(new[] { "WicEmbedded", "MagicScalerResized", "MagickResized" }, Names(Plan(".jpg").Preview));
        CollectionAssert.AreEqual(new[] { "WicEmbedded", "WicResized" }, Names(Plan(".tif").Preview));
        CollectionAssert.AreEqual(new[] { "MagickResized" }, Names(Plan(".tga").Preview));
    }

    [TestMethod]
    public void Raw_decoders_follow_the_user_priority()
    {
        CollectionAssert.AreEqual(new[] { "LibRawHq", "Rawler", "WicRawHq" }, Names(Plan(".nef").Hq));
        CollectionAssert.AreEqual(new[] { "WicRawHq", "Rawler", "LibRawHq" },
            Names(Plan(".nef", Defaults with { RawOrder = new[] { RawDecoder.WIC, RawDecoder.Rawler, RawDecoder.LibRaw } }).Hq));
    }

    [TestMethod]
    [DataRow(RawDecoder.LibRaw, RawDecoder.Rawler, RawDecoder.WIC)]
    [DataRow(RawDecoder.LibRaw, RawDecoder.WIC, RawDecoder.Rawler)]
    [DataRow(RawDecoder.Rawler, RawDecoder.LibRaw, RawDecoder.WIC)]
    [DataRow(RawDecoder.Rawler, RawDecoder.WIC, RawDecoder.LibRaw)]
    [DataRow(RawDecoder.WIC, RawDecoder.LibRaw, RawDecoder.Rawler)]
    [DataRow(RawDecoder.WIC, RawDecoder.Rawler, RawDecoder.LibRaw)]
    public void Raw_never_uses_Magick_and_MagicScaler_only_last(RawDecoder first, RawDecoder second, RawDecoder third)
    {
        var options = Defaults with { RawOrder = new[] { first, second, third } };
        var plan = Plan(".NEF", options);

        foreach (var list in new[] { Names(plan.FirstOpenEmbedded), Names(plan.Preview), Names(plan.Hq), Names(plan.Tiled) })
        {
            Assert.IsFalse(list.Any(n => n.StartsWith("Magick") || n == "LargeMagick"), string.Join(", ", list));
            int scaler = Array.IndexOf(list, "MagicScalerResized");
            Assert.IsTrue(scaler < 0 || scaler == list.Length - 1, string.Join(", ", list));
        }

        CollectionAssert.AreEqual(new[] { "LargeWic" }, Names(plan.Tiled));
        CollectionAssert.AreEqual(Names(plan.Hq), FirstOpenNames(Plan(".NEF", options with { SkipEmbedded = true })));
    }

    [TestMethod]
    public void Any_raw_decoder_makes_an_extension_raw_and_plain_wic_is_the_hq_fallback()
    {
        var codecs = new CodecSupport(Set(".nef", ".dng"), Set(".nef"), Set(".nef", ".dng", ".raw"),
            Set(".raw"), Set(".dng"));
        foreach (var extension in new[] { ".nef", ".dng", ".raw" })
            Assert.AreEqual(ImageFormat.Raw, ImageFormats.FromExtension(extension, codecs), extension);

        var options = Defaults with { RawOrder = Array.Empty<RawDecoder>() };
        CollectionAssert.AreEqual(new[] { "WicHq" }, Names(Plan(".dng", options, codecs).Hq));
    }

    [TestMethod]
    public void A_raw_codec_registering_a_known_extension_does_not_take_it_over()
    {
        var codecs = new CodecSupport(Set(".tif", ".jpg"), Set(".tif", ".jpg"), Set(), Set(), Set());
        Assert.AreEqual(ImageFormat.Tiff, ImageFormats.FromExtension(".tif", codecs));
        Assert.AreEqual(ImageFormat.Jpeg, ImageFormats.FromExtension(".jpg", codecs));
    }

    [TestMethod]
    public void Raw_preview_tries_embedded_previews_then_developing_then_a_full_wic_decode() =>
        CollectionAssert.AreEqual(new[] { "LibRawEmbedded", "WicEmbedded", "LibRawDeveloped", "MagicScalerResized" },
            Names(Plan(".nef").Preview));

    [TestMethod]
    public void Raw_only_wic_reads_still_gets_a_preview()
    {
        var codecs = new CodecSupport(Set(".x3f"), Set(".x3f"), Set(), Set(), Set());
        CollectionAssert.AreEqual(new[] { "WicEmbedded", "MagicScalerResized" },
            Names(Plan(".x3f", Defaults, codecs).Preview));
    }

    [TestMethod]
    public void First_raw_photo_shows_an_embedded_jpeg_then_the_raw_decoders() =>
        CollectionAssert.AreEqual(new[] { "LibRawEmbedded", "WicEmbedded", "LibRawHq", "Rawler", "WicRawHq" },
            FirstOpenNames(Plan(".nef")));

    [TestMethod]
    public void Imagemagick_is_never_tried_for_raw()
    {
        var plan = Plan(".nef");
        Assert.IsFalse(Names(plan.Preview).Any(n => n.StartsWith("Magick")));
        Assert.IsFalse(Names(plan.Hq).Any(n => n.StartsWith("Magick")));
        Assert.IsFalse(Names(plan.Tiled).Any(n => n.Contains("Magick")));
    }

    [TestMethod]
    public void Jpeg_aliases_get_the_same_chain() =>
        CollectionAssert.AreEqual(Names(Plan(".jpg").Hq),
            Names(FormatRegistry.For(new ImageIdentity(ImageFormat.Jpeg, ".jpeg", ".jpg"), Defaults, Codecs).Hq));

    [TestMethod]
    public void Dedicated_readers_for_animated_and_multi_page_formats()
    {
        CollectionAssert.AreEqual(new[] { "Gif" }, FirstOpenNames(Plan(".gif")));
        CollectionAssert.AreEqual(new[] { "Tiff" }, Names(Plan(".tiff").Hq));
        CollectionAssert.AreEqual(new[] { "WicEmbedded", "WicResized" }, Names(Plan(".tif").Preview));
    }

    [TestMethod]
    public void Webp_falls_back_to_magick_when_the_windows_codec_fails()
    {
        CollectionAssert.AreEqual(new[] { "Webp", "MagickHq" }, Names(Plan(".webp").Hq));
        CollectionAssert.AreEqual(new[] { "WicResized", "MagickResized" }, Names(Plan(".webp").Preview));
    }

    [TestMethod]
    public void Bmp_full_image_uses_the_generic_chain_but_preview_uses_wic_resize()
    {
        CollectionAssert.AreEqual(new[] { "WicHq" }, Names(Plan(".bmp").Hq));
        CollectionAssert.AreEqual(new[] { "WicResized" }, Names(Plan(".bmp").Preview));
    }

    [TestMethod]
    public void Oversized_images_try_libheif_only_for_heif_then_wic_then_magick()
    {
        CollectionAssert.AreEqual(new[] { "LargeHeif", "LargeWic", "LargeMagick" }, Names(Plan(".heic").Tiled));
        CollectionAssert.AreEqual(new[] { "LargeWic", "LargeMagick" }, Names(Plan(".jpg").Tiled));
        CollectionAssert.AreEqual(new[] { "LargeMagick" }, Names(Plan(".psd").Tiled));
    }

    [TestMethod]
    public void Dds_uses_only_directxtex()
    {
        var plan = Plan(".dds");
        CollectionAssert.AreEqual(new[] { "DdsHq" }, Names(plan.Hq));
        CollectionAssert.AreEqual(new[] { "DdsHq" }, FirstOpenNames(plan));
        CollectionAssert.AreEqual(new[] { "DdsResized" }, Names(plan.Preview));
        Assert.AreEqual(0, plan.Tiled.Length);
    }

    [TestMethod]
    public void Jxl_uses_libjxl_whatever_windows_codec_is_installed()
    {
        var plan = Plan(".jxl");
        CollectionAssert.AreEqual(new[] { "JxlHq", "MagickHq" }, Names(plan.Hq));
        CollectionAssert.AreEqual(new[] { "JxlHq", "MagickHq" }, FirstOpenNames(plan));
        CollectionAssert.AreEqual(new[] { "JxlResized", "MagickResized" }, Names(Plan(".JXL").Preview));
        CollectionAssert.AreEqual(new[] { "LargeJxl" }, Names(plan.Tiled));
    }

    [TestMethod]
    public void Pdf_uses_only_windows_data_pdf()
    {
        var plan = Plan(".pdf");
        CollectionAssert.AreEqual(new[] { "PdfHq" }, Names(plan.Hq));
        CollectionAssert.AreEqual(new[] { "PdfHq" }, FirstOpenNames(plan));
        CollectionAssert.AreEqual(new[] { "PdfResized" }, Names(plan.Preview));
        Assert.AreEqual(0, plan.Tiled.Length);
    }

    [TestMethod]
    public void Raw_check_covers_every_raw_codec() =>
        Assert.IsTrue(Codecs.Raw(".nef") && !Codecs.Raw(".jpg"));

    [TestMethod]
    public void Unsupported_extension_gets_an_empty_chain() =>
        Assert.AreEqual(0, Plan(".xyz").Hq.Length);

    [TestMethod]
    public void Mislabelled_avif_retries_with_the_avif_chain()
    {
        var actual = ImageFormats.Detect([0, 0, 0, 0x20, .."ftypavif"u8, 0, 0, 0, 0])!.Value;
        var switched = ImageIdentity.FromExtension(".webp", Codecs).WithDetectedFormat(actual);
        CollectionAssert.AreEqual(new[] { "AvifHq", "MagickHq" },
            Names(FormatRegistry.For(switched, Defaults, Codecs).Hq));
    }
}
