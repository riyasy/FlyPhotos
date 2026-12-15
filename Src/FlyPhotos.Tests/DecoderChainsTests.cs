using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Display.State;
using D = FlyPhotos.Display.ImageReading.DecodeStep;

namespace FlyPhotos.Tests;

[TestClass]
public sealed class DecoderChainsTests
{
    /// <summary>A case-insensitive extension set, as CodecDiscovery builds them.</summary>
    private static HashSet<string> Set(params string[] e) => new(e, StringComparer.OrdinalIgnoreCase);

    /// <summary>A small stand-in for what CodecDiscovery finds on a real machine.</summary>
    private static readonly CodecSupport Codecs = new(
        wic: Set(".jpg", ".png", ".gif", ".webp", ".bmp", ".tif", ".heic", ".nef", ".dng", ".jxl", ".dds"),
        wicRaw: Set(".nef", ".dng"),
        magick: Set(".jpg", ".png", ".webp", ".heic", ".avif", ".psd", ".nef", ".dng", ".jxl", ".tga", ".dds"),
        rawler: Set(".nef"),
        libRaw: Set(".nef", ".dng"));

    /// <summary>The app's default settings: embedded previews on, RAW decoders LibRaw → Rawler → WIC.</summary>
    private static readonly ReadOptions Defaults = new(false, [RawDecoder.LibRaw, RawDecoder.Rawler, RawDecoder.WIC]);

    /// <summary>The chain for a file with this extension, its format taken from the extension.</summary>
    private static List<D> Chain(string ext, Purpose purpose, ReadOptions? options = null) =>
        DecoderChains.For(ImageFormats.FromExtension(ext, Codecs), ext, purpose, options ?? Defaults, Codecs);

    [TestMethod]
    public void Heic_full_image_tries_libheif_then_wic_then_magick() =>
        CollectionAssert.AreEqual(new[] { D.HeifHq, D.WicHq, D.MagickHq }, Chain(".heic", Purpose.Hq));

    [TestMethod]
    public void Avif_skips_codecs_that_cannot_read_it() =>
        CollectionAssert.AreEqual(new[] { D.AvifHq, D.MagickHq }, Chain(".avif", Purpose.Hq));

    [TestMethod]
    public void First_photo_uses_embedded_preview_unless_open_exit_zoom()
    {
        CollectionAssert.AreEqual(new[] { D.HeifEmbeddedOnly, D.HeifHq, D.WicHq, D.MagickHq }, Chain(".heic", Purpose.FirstPreview));
        CollectionAssert.AreEqual(new[] { D.HeifHq, D.WicHq, D.MagickHq },
            Chain(".heic", Purpose.FirstPreview, Defaults with { SkipEmbedded = true }));
    }

    [TestMethod]
    public void First_heif_photo_never_generates_a_preview_but_the_strip_does()
    {
        CollectionAssert.AreEqual(new[] { D.HeifEmbeddedOnly, D.AvifHq, D.MagickHq }, Chain(".avif", Purpose.FirstPreview));
        CollectionAssert.AreEqual(new[] { D.HeifEmbeddedOnly, D.HeifResized, D.MagickResized }, Chain(".heic", Purpose.Preview));
    }

    // The light chain is what background loading runs at full parallelism; a file it can't serve goes to the
    // heavy lane (#276).

    [TestMethod]
    public void Window_positions_come_nearest_first_with_the_one_before_winning_a_tie()
    {
        CollectionAssert.AreEqual(new[] { 3, 2, 4, 1, 5, 0 }, KeyWindow.NearestFirst(6, 3, 300).ToList());
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, KeyWindow.NearestFirst(6, 0, 2).ToList(), "clamped at the start");
        CollectionAssert.AreEqual(new[] { 5, 4 }, KeyWindow.NearestFirst(6, 5, 1).ToList(), "clamped at the end");
        Assert.AreEqual(0, KeyWindow.NearestFirst(6, -1, 300).Count(), "no centre");
    }

    [TestMethod]
    public void Light_preview_of_heif_and_avif_is_the_stored_thumbnail_only()
    {
        CollectionAssert.AreEqual(new[] { D.HeifEmbeddedOnly }, Chain(".heic", Purpose.PreviewLight));
        CollectionAssert.AreEqual(new[] { D.HeifEmbeddedOnly }, Chain(".avif", Purpose.PreviewLight));
    }

    [TestMethod]
    public void Light_preview_stops_before_the_first_full_image_decode()
    {
        // JXL has no thumbnail and no reduced-size decode: only the quick thumbnail attempt is light.
        CollectionAssert.AreEqual(new[] { D.WicEmbedded, D.MagicScalerResized, D.MagickResized }, Chain(".jxl", Purpose.Preview));
        CollectionAssert.AreEqual(new[] { D.WicEmbedded }, Chain(".jxl", Purpose.PreviewLight));
        CollectionAssert.AreEqual(new[] { D.LibRawEmbedded, D.WicEmbedded }, Chain(".nef", Purpose.PreviewLight));
        CollectionAssert.AreEqual(new[] { D.WicEmbedded }, Chain(".tif", Purpose.PreviewLight));
        // ImageMagick only: nothing light at all.
        Assert.AreEqual(0, Chain(".tga", Purpose.PreviewLight).Count);
        // The DNG codec may return the full-size image as the thumbnail (iPhone ProRAW).
        CollectionAssert.AreEqual(new[] { D.LibRawEmbedded }, Chain(".dng", Purpose.PreviewLight));
    }

    [TestMethod]
    public void Light_preview_is_the_whole_chain_when_nothing_in_it_is_heavy()
    {
        foreach (var ext in new[] { ".png", ".gif", ".bmp", ".psd", ".svg", ".ico", ".dds" })
            CollectionAssert.AreEqual(Chain(ext, Purpose.Preview), Chain(ext, Purpose.PreviewLight), ext);
    }

    [TestMethod]
    public void Light_preview_of_jpeg_keeps_its_reduced_size_decode_and_drops_only_the_magick_fallback()
    {
        CollectionAssert.AreEqual(new[] { D.WicEmbedded, D.MagicScalerResized, D.MagickResized }, Chain(".jpg", Purpose.Preview));
        CollectionAssert.AreEqual(new[] { D.WicEmbedded, D.MagicScalerResized }, Chain(".jpg", Purpose.PreviewLight));
    }

    [TestMethod]
    public void Light_preview_is_a_prefix_of_the_preview_chain_without_heavy_steps()
    {
        foreach (var ext in new[] { ".jpg", ".png", ".gif", ".webp", ".bmp", ".tif", ".heic", ".avif", ".psd", ".svg",
                     ".ico", ".dds", ".nef", ".dng", ".jxl", ".tga", ".xyz" })
        {
            var format = ImageFormats.FromExtension(ext, Codecs);
            var full = Chain(ext, Purpose.Preview);
            var light = Chain(ext, Purpose.PreviewLight);

            CollectionAssert.AreEqual(full.Take(light.Count).ToList(), light, ext);
            CollectionAssert.AreEqual(full.Skip(light.Count).ToList(), Chain(ext, Purpose.PreviewHeavy), ext);
            Assert.IsFalse(light.Any(step => DecoderChains.IsHeavy(step, format, ext)), ext);
            // What was cut starts with a heavy step: the light chain doesn't stop early.
            Assert.IsTrue(light.Count == full.Count || DecoderChains.IsHeavy(full[light.Count], format, ext), ext);
        }
    }

    [TestMethod]
    public void Raw_decoders_follow_the_user_priority()
    {
        CollectionAssert.AreEqual(new[] { D.LibRawHq, D.Rawler, D.WicRawHq }, Chain(".nef", Purpose.Hq));
        CollectionAssert.AreEqual(new[] { D.WicRawHq, D.Rawler, D.LibRawHq },
            Chain(".nef", Purpose.Hq, Defaults with { RawOrder =[RawDecoder.WIC, RawDecoder.Rawler, RawDecoder.LibRaw] }));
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
        foreach (var purpose in Enum.GetValues<Purpose>())
        {
            var chain = Chain(".NEF", purpose, options);
            Assert.IsFalse(chain.Any(step => step is D.MagickResized or D.MagickHq or D.LargeMagick),
                $"{purpose}: {string.Join(", ", chain)}");
            int scaler = chain.IndexOf(D.MagicScalerResized);
            Assert.IsTrue(scaler < 0 || scaler == chain.Count - 1, $"{purpose}: {string.Join(", ", chain)}");
        }

        CollectionAssert.AreEqual(new[] { D.LargeWic }, Chain(".NEF", Purpose.Large, options));
        CollectionAssert.AreEqual(Chain(".NEF", Purpose.Hq, options),
            Chain(".NEF", Purpose.FirstPreview, options with { SkipEmbedded = true }));
    }

    [TestMethod]
    public void Any_raw_decoder_makes_an_extension_raw_and_plain_wic_is_the_hq_fallback()
    {
        var codecs = new CodecSupport(Set(".nef", ".dng"), Set(".nef"), Set(".nef", ".dng", ".raw"),
            Set(".raw"), Set(".dng"));
        foreach (var extension in new[] { ".nef", ".dng", ".raw" })
            Assert.AreEqual(ImageFormat.Raw, ImageFormats.FromExtension(extension, codecs), extension);

        var options = Defaults with { RawOrder = Array.Empty<RawDecoder>() };
        CollectionAssert.AreEqual(new[] { D.WicHq },
            DecoderChains.For(ImageFormat.Raw, ".dng", Purpose.Hq, options, codecs));
    }

    [TestMethod]
    public void A_raw_codec_registering_a_known_extension_does_not_take_it_over()
    {
        // A WIC codec whose name contains "raw" counts as RAW for every extension it registers.
        var codecs = new CodecSupport(Set(".tif", ".jpg"), Set(".tif", ".jpg"), Set(), Set(), Set());
        Assert.AreEqual(ImageFormat.Tiff, ImageFormats.FromExtension(".tif", codecs));
        Assert.AreEqual(ImageFormat.Jpeg, ImageFormats.FromExtension(".jpg", codecs));
    }

    [TestMethod]
    public void Raw_preview_tries_embedded_previews_then_developing_then_a_full_wic_decode() =>
        CollectionAssert.AreEqual(new[] { D.LibRawEmbedded, D.WicEmbedded, D.LibRawDeveloped, D.MagicScalerResized },
            Chain(".nef", Purpose.Preview));

    [TestMethod]
    public void Raw_only_wic_reads_still_gets_a_preview()
    {
        // .x3f: only the Microsoft Raw Image Decoder lists it.
        var codecs = new CodecSupport(Set(".x3f"), Set(".x3f"), Set(), Set(), Set());
        CollectionAssert.AreEqual(new[] { D.WicEmbedded, D.MagicScalerResized },
            DecoderChains.For(ImageFormats.FromExtension(".x3f", codecs), ".x3f", Purpose.Preview, Defaults, codecs));
    }

    [TestMethod]
    public void First_raw_photo_shows_an_embedded_jpeg_then_the_raw_decoders() =>
        CollectionAssert.AreEqual(new[] { D.LibRawEmbedded, D.WicEmbedded, D.LibRawHq, D.Rawler, D.WicRawHq },
            Chain(".nef", Purpose.FirstPreview));

    [TestMethod]
    public void Imagemagick_is_never_tried_for_raw()
    {
        // The stand-in Magick set claims .nef: the RAW decoders own it anyway.
        foreach (var purpose in new[] { Purpose.FirstPreview, Purpose.Preview, Purpose.Hq })
            Assert.IsFalse(Chain(".nef", purpose).Any(step => step.ToString().StartsWith("Magick")), purpose.ToString());
    }

    [TestMethod]
    public void Raw_develop_preview_is_heavy() =>
        Assert.IsTrue(DecoderChains.IsHeavy(D.LibRawDeveloped, ImageFormat.Other, ".nef"));

    [TestMethod]
    public void Jpeg_aliases_get_the_same_chain() =>
        CollectionAssert.AreEqual(Chain(".jpg", Purpose.Hq), DecoderChains.For(ImageFormat.Jpeg, ".jpg", Purpose.Hq, Defaults, Codecs));

    [TestMethod]
    public void Dedicated_readers_for_animated_and_multi_page_formats()
    {
        CollectionAssert.AreEqual(new[] { D.Gif }, Chain(".gif", Purpose.FirstPreview));
        CollectionAssert.AreEqual(new[] { D.Tiff }, Chain(".tiff", Purpose.Hq));
        CollectionAssert.AreEqual(new[] { D.WicEmbedded, D.WicResized }, Chain(".tif", Purpose.Preview));
    }

    [TestMethod]
    public void Webp_falls_back_to_magick_when_the_windows_codec_fails()
    {
        CollectionAssert.AreEqual(new[] { D.Webp, D.MagickHq }, Chain(".webp", Purpose.Hq));
        CollectionAssert.AreEqual(new[] { D.WicResized, D.MagickResized }, Chain(".webp", Purpose.Preview));
    }

    [TestMethod]
    public void Bmp_full_image_uses_the_generic_chain_but_preview_uses_wic_resize()
    {
        CollectionAssert.AreEqual(new[] { D.WicHq }, Chain(".bmp", Purpose.Hq));
        CollectionAssert.AreEqual(new[] { D.WicResized }, Chain(".bmp", Purpose.Preview));
    }

    [TestMethod]
    public void Oversized_images_try_libheif_only_for_heif_then_wic_then_magick()
    {
        CollectionAssert.AreEqual(new[] { D.LargeHeif, D.LargeWic, D.LargeMagick }, Chain(".heic", Purpose.Large));
        CollectionAssert.AreEqual(new[] { D.LargeWic, D.LargeMagick }, Chain(".jpg", Purpose.Large));
        CollectionAssert.AreEqual(new[] { D.LargeMagick }, Chain(".psd", Purpose.Large));
    }

    [TestMethod]
    public void Dds_uses_only_directxtex()
    {
        // WIC and Magick both claim .dds in the stand-in codec set; neither is tried.
        CollectionAssert.AreEqual(new[] { D.DdsHq }, Chain(".dds", Purpose.Hq));
        CollectionAssert.AreEqual(new[] { D.DdsHq }, Chain(".dds", Purpose.FirstPreview));
        CollectionAssert.AreEqual(new[] { D.DdsResized }, Chain(".dds", Purpose.Preview));
        Assert.AreEqual(0, Chain(".dds", Purpose.Large).Count);
    }

    [TestMethod]
    public void Pdf_uses_only_windows_data_pdf()
    {
        CollectionAssert.AreEqual(new[] { D.PdfHq }, Chain(".pdf", Purpose.Hq));
        CollectionAssert.AreEqual(new[] { D.PdfHq }, Chain(".pdf", Purpose.FirstPreview));
        CollectionAssert.AreEqual(new[] { D.PdfResized }, Chain(".pdf", Purpose.Preview));
        CollectionAssert.AreEqual(new[] { D.PdfResized }, Chain(".pdf", Purpose.PreviewLight));
        Assert.AreEqual(0, Chain(".pdf", Purpose.Large).Count);
    }

    [TestMethod]
    public void Raw_check_covers_every_raw_codec() =>
        Assert.IsTrue(Codecs.Raw(".nef") && !Codecs.Raw(".jpg"));

    [TestMethod]
    public void Unsupported_extension_gets_an_empty_chain() =>
        Assert.AreEqual(0, Chain(".xyz", Purpose.Hq).Count);

    [TestMethod]
    public void Mislabelled_avif_retries_with_the_avif_chain()
    {
        // What ImageFile does when a .webp's header says AVIF.
        var actual = ImageFormats.Detect([0, 0, 0, 0x20, .."ftypavif"u8, 0, 0, 0, 0])!.Value;
        CollectionAssert.AreEqual(new[] { D.AvifHq, D.MagickHq },
            DecoderChains.For(actual, ImageFormats.ExtensionOf(actual), Purpose.Hq, Defaults, Codecs));
    }
}
