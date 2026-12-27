using System.Buffers.Binary;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using FlyPhotos.Tests.Display.Harness;
using ImageMagick;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

[TestClass]
public sealed class PreviewPolicyTests
{
    private static PreviewCost Eval(PreviewDecoder decoder, int w, int h, DdsHeaderInfo? dds = null) =>
        decoder.Cost.Evaluate(new ImageProbe(new ImageSize(w, h), dds));

    // --- Tier classification ---

    [TestMethod]
    public void Embedded_and_vector_steps_are_always_light_except_dng_wic_embedded()
    {
        foreach (var d in new[] { Decoders.WicEmbedded, Decoders.HeifEmbeddedOnly, Decoders.LibRawEmbedded,
            Decoders.PsdEmbedded, Decoders.SvgResized, Decoders.PdfResized, Decoders.IcoPreview })
        {
            Assert.IsTrue(d.Cost.IsInstant, d.Name);
            Assert.AreEqual(PreviewCost.Light, Eval(d, 45_000, 30_000), d.Name);
        }

        // DNG WIC thumbnail can return the full-size image (ProRAW / stitched DNG).
        Assert.IsFalse(Decoders.WicEmbeddedDng.Cost.IsInstant);
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.WicEmbeddedDng, 8_000, 6_000));
        Assert.AreEqual(PreviewCost.Skip, Eval(Decoders.WicEmbeddedDng, 16_000, 10_000));
    }

    [TestMethod]
    public void Jpeg_and_jxr_streaming_thresholds_separate_light_heavy_and_skip()
    {
        // Tier 1: <= 40 MP Light, 40-300 MP Heavy, > 300 MP or > 65,535 px Skip.
        Assert.AreEqual(PreviewCost.Light, Eval(Decoders.MagicScalerStreaming, 10_000, 2_500));  // 25 MP panorama
        Assert.AreEqual(PreviewCost.Light, Eval(Decoders.MagicScalerStreaming, 8_000, 5_000));   // 40 MP
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.MagicScalerStreaming, 10_000, 10_000)); // 100 MP
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.MagicScalerStreaming, 24_000, 10_000)); // 240 MP
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.MagicScalerStreaming, 60_000, 3_000));  // 180 MP wide panorama
        Assert.AreEqual(PreviewCost.Skip, Eval(Decoders.MagicScalerStreaming, 45_000, 30_000));  // 1350 MP (100.jpg)
        Assert.AreEqual(PreviewCost.Skip, Eval(Decoders.MagicScalerStreaming, 65_536, 10));      // > 65,535 px side
        Assert.AreEqual(ImageFormat.JpegXr, ImageFormats.FromExtension(".jxr"));
    }

    [TestMethod]
    public void Full_decode_formats_classify_by_megapixels_and_max_side()
    {
        // Tier 2A: <= 16 MP Light, 16-100 MP Heavy, > 100 MP or > 65,535 px Skip.
        foreach (var decoder in new[] { Decoders.WicResized, Decoders.MagicScalerFull, Decoders.JxlResized })
        {
            Assert.AreEqual(PreviewCost.Light, Eval(decoder, 4_000, 3_000), $"{decoder} 12 MP");
            Assert.AreEqual(PreviewCost.Heavy, Eval(decoder, 2_000, 25_000), $"{decoder} 50 MP tall screenshot");
            Assert.AreEqual(PreviewCost.Heavy, Eval(decoder, 10_000, 8_000), $"{decoder} 80 MP");
            Assert.AreEqual(PreviewCost.Skip, Eval(decoder, 16_384, 16_384), $"{decoder} 268 MP");
            Assert.AreEqual(PreviewCost.Skip, Eval(decoder, 65_536, 10), $"{decoder} > 65k side");
        }
    }

    [TestMethod]
    public void Heif_uses_lower_light_cap_for_multithreaded_decode_and_skips_over_100mp()
    {
        Assert.AreEqual(PreviewCost.Light, Eval(Decoders.HeifResized, 2_000, 2_000));   // 4 MP
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.HeifResized, 4_000, 3_000));   // 12 MP
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.HeifResized, 10_000, 8_000));  // 80 MP
        Assert.AreEqual(PreviewCost.Skip, Eval(Decoders.HeifResized, 12_000, 10_000));  // 120 MP
    }

    [TestMethod]
    public void Magick_is_never_light_and_skips_above_50mp_or_16384px()
    {
        Assert.IsTrue(Decoders.MagickResized.Cost.IsNeverLight);
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.MagickResized, 2_000, 2_000));
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.MagickResized, 8_000, 6_000));  // 48 MP
        Assert.AreEqual(PreviewCost.Skip, Eval(Decoders.MagickResized, 10_000, 8_000));  // 80 MP fallback blocked
        Assert.AreEqual(PreviewCost.Skip, Eval(Decoders.MagickResized, 16_385, 100));    // > 16384 px
    }

    [TestMethod]
    public void LibRaw_develop_is_never_light_and_skips_above_150mp()
    {
        Assert.IsTrue(Decoders.LibRawDeveloped.Cost.IsNeverLight);
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.LibRawDeveloped, 9_500, 6_300));  // 60 MP
        Assert.AreEqual(PreviewCost.Skip, Eval(Decoders.LibRawDeveloped, 18_000, 12_000)); // 216 MP
    }

    [TestMethod]
    public void Dds_classification_uses_mipmaps_and_file_size()
    {
        var smallMip = new DdsHeaderInfo(new(4_096, 4_096), MipMapCount: 13, FileBytes: 21L * 1024 * 1024);
        Assert.IsTrue(smallMip.HasSmallMip());
        Assert.AreEqual(PreviewCost.Light, Eval(Decoders.DdsResized, 4_096, 4_096, smallMip));

        var mediumMip = new DdsHeaderInfo(new(8_192, 8_192), MipMapCount: 14, FileBytes: 85L * 1024 * 1024);
        Assert.AreEqual(PreviewCost.Heavy, Eval(Decoders.DdsResized, 8_192, 8_192, mediumMip));

        var hugeFile = new DdsHeaderInfo(new(16_384, 16_384), MipMapCount: 15, FileBytes: 1_400L * 1024 * 1024);
        Assert.AreEqual(PreviewCost.Skip, Eval(Decoders.DdsResized, 16_384, 16_384, hugeFile));

        var noMip = new DdsHeaderInfo(new(16_384, 16_384), MipMapCount: 1, FileBytes: 134L * 1024 * 1024);
        Assert.IsFalse(noMip.HasSmallMip());
        Assert.AreEqual(PreviewCost.Skip, Eval(Decoders.DdsResized, 16_384, 16_384, noMip));
    }

    // --- DDS header parsing ---

    [TestMethod]
    public void Dds_header_parses_dimensions_and_mip_count_from_128_bytes()
    {
        var bytes = MakeDdsHeader(width: 4096, height: 2048, mipCount: 12, hasMipFlag: true);
        Assert.IsTrue(DdsHeader.TryParse(bytes, 16_000_000, out var info));
        Assert.AreEqual(new ImageSize(4096, 2048), info.Size);
        Assert.AreEqual(12u, info.MipMapCount);
        Assert.AreEqual(1024, info.PickedMipMaxSide(800));
        Assert.IsTrue(info.HasSmallMip(800));

        var noMips = MakeDdsHeader(width: 4096, height: 4096, mipCount: 99, hasMipFlag: false);
        Assert.IsTrue(DdsHeader.TryParse(noMips, 16_000_000, out var noMipInfo));
        Assert.AreEqual(1u, noMipInfo.MipMapCount);
        Assert.IsFalse(noMipInfo.HasSmallMip(800));

        Assert.IsFalse(DdsHeader.TryParse(bytes.AsSpan(0, 64), 64, out _));
        bytes[0] = (byte)'X';
        Assert.IsFalse(DdsHeader.TryParse(bytes, 16_000_000, out _));
    }

    // --- End-to-end ImagePipeline tests ---

    [TestMethod]
    public async Task Oversized_png_and_jpeg_without_thumbnail_defer_to_hq_without_resizing()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyPolicy_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var hugePng = Path.Combine(dir, "huge.png");
            File.WriteAllBytes(hugePng, MakePngWithDimensions(20_000, 10_000)); // 200 MP > 100 MP

            var hugeJpg = Path.Combine(dir, "huge.jpg");
            File.WriteAllBytes(hugeJpg, MakeJpegWithDimensions(30_000, 15_000)); // 450 MP > 300 MP

            var pngSteps = new List<string>();
            using (var file = new ImageFile(hugePng))
            {
                var (outcome, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light, onAttempt: pngSteps.Add);
                Assert.AreEqual(PreviewOutcomeKind.DeferredToHq, outcome.Kind);
                Assert.AreEqual(new ImageSize(20_000, 10_000), outcome.Size);
                Assert.AreEqual(0, pngSteps.Count, "no pixel resize step should run");
            }

            var jpgSteps = new List<string>();
            using (var file = new ImageFile(hugeJpg))
            {
                var (outcome, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light, onAttempt: jpgSteps.Add);
                Assert.AreEqual(PreviewOutcomeKind.DeferredToHq, outcome.Kind);
                Assert.AreEqual(new ImageSize(30_000, 15_000), outcome.Size);
                CollectionAssert.AreEqual(new[] { "WicEmbedded" }, jpgSteps, "only embedded thumb check runs");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Misnamed_png_as_heic_switches_format_and_applies_png_policy()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyMisnamed_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var small = Path.Combine(dir, "small.heic");
            using (var img = new MagickImage(MagickColors.Red, 200, 100))
            {
                img.Format = MagickFormat.Png;
                img.Write(small);
            }
            using (var file = new ImageFile(small))
            {
                var steps = new List<string>();
                var (outcome, format) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light, onAttempt: steps.Add);
                Assert.AreEqual(PreviewOutcomeKind.Loaded, outcome.Kind);
                Assert.IsNotNull(outcome.Item);
                outcome.Item.Release();
                Assert.AreEqual(ImageFormat.Png, format);
                CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly", "WicResized" }, steps);
            }

            var huge = Path.Combine(dir, "huge.heic");
            File.WriteAllBytes(huge, MakePngWithDimensions(20_000, 10_000));
            using (var file = new ImageFile(huge))
            {
                var steps = new List<string>();
                var (outcome, format) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light, onAttempt: steps.Add);
                Assert.AreEqual(PreviewOutcomeKind.DeferredToHq, outcome.Kind);
                Assert.AreEqual(new ImageSize(20_000, 10_000), outcome.Size);
                Assert.AreEqual(ImageFormat.Png, format);
                CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly" }, steps, "WicResized skipped after header check");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    [DataRow(".avif")]
    [DataRow(".heic")]
    public async Task Avif_libheif_cannot_open_still_reaches_magick_whatever_its_extension(string extension)
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var path = Path.Combine(Path.GetTempPath(), "FlyBrokenAvif_" + Guid.NewGuid().ToString("N") + extension);
        try
        {
            // An AVIF header with nothing readable after it.
            var bytes = new byte[4096];
            byte[] ftyp = [0, 0, 0, 0x18, .. "ftypavif"u8, 0, 0, 0, 0, .. "avifmif1"u8];
            ftyp.CopyTo(bytes, 0);
            File.WriteAllBytes(path, bytes);

            using var file = new ImageFile(path);
            var (outcome, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light);
            Assert.AreEqual(PreviewOutcomeKind.NeedsHeavy, outcome.Kind, "MagickResized is left to the heavy lane");
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task NeedsHeavy_carries_start_index_and_heavy_pass_resumes_without_retrying_light_steps()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyResume_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var bigJpg = Path.Combine(dir, "big.jpg");
            File.WriteAllBytes(bigJpg, MakeJpegWithDimensions(12_000, 8_000));

            PreviewHint hint;
            var lightSteps = new List<string>();
            using (var file = new ImageFile(bigJpg))
            {
                var (outcome, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light, onAttempt: lightSteps.Add);
                Assert.AreEqual(PreviewOutcomeKind.NeedsHeavy, outcome.Kind);
                hint = outcome.Hint;
                Assert.AreEqual(1, hint.StartIndex, "Light pass should record the index of the first heavy step");
                CollectionAssert.AreEqual(new[] { "WicEmbedded" }, lightSteps);
            }

            var heavySteps = new List<string>();
            using (var file = new ImageFile(bigJpg))
            {
                await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Heavy, hint: hint,
                    onAttempt: heavySteps.Add);
                Assert.IsFalse(heavySteps.Contains("WicEmbedded"), "Heavy pass must not retry steps before StartIndex");
                CollectionAssert.AreEqual(new[] { "MagicScalerResized" }, heavySteps);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Heavy_pass_runs_light_fallback_after_earlier_heavy_step()
    {
        AppConfig.Settings = new AppSettings();
        if (!CodecDiscovery.Support.LibRaw(".dng") || !CodecDiscovery.Support.Wic(".dng"))
            Assert.Inconclusive("LibRaw and WIC .dng support required.");

        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyRawFallback_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var fakeDng = Path.Combine(dir, "small.dng");
            using (var img = new MagickImage(MagickColors.Teal, 32, 32))
            {
                img.Format = MagickFormat.Tiff;
                img.Write(fakeDng);
            }

            PreviewHint hint;
            var lightSteps = new List<string>();
            using (var file = new ImageFile(fakeDng))
            {
                var (outcome, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light, onAttempt: lightSteps.Add);
                Assert.AreEqual(PreviewOutcomeKind.NeedsHeavy, outcome.Kind);
                hint = outcome.Hint;
                Assert.IsTrue(hint.StartIndex > 0, "Light pass should stop at LibRawDeveloped");
                Assert.IsFalse(lightSteps.Contains("MagicScalerResized"));
            }

            var heavySteps = new List<string>();
            using (var file = new ImageFile(fakeDng))
            {
                var (outcome, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Heavy, hint: hint,
                    onAttempt: heavySteps.Add);
                CollectionAssert.Contains(heavySteps, "LibRawDeveloped");
                CollectionAssert.Contains(heavySteps, "MagicScalerResized");
                outcome.Item?.Release();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Cancelled_normal_jxl_hq_returns_cancelled_without_error_screen()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "Color", "p3-v4.jxl");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var outcome = await ImagePipeline.LoadHqAsync(ctrl, path, ct: cts.Token);
        Assert.AreEqual(HqOutcomeKind.Cancelled, outcome.Kind);
        Assert.IsFalse(outcome.IsOversized);
        Assert.IsNull(outcome.Item);
    }

    [TestMethod]
    public async Task Misnamed_heic_with_embedded_thumbnail_as_webp_shows_preview_first_on_first_open()
    {
        AppConfig.Settings = new AppSettings { OpenExitZoom = false };
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var src = Path.Combine(AppContext.BaseDirectory, "TestData", "Heif", "with_thumbnail.heic");
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyFirstMisnamed_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var misnamed = Path.Combine(dir, "thumb_heic_as.webp");
            File.Copy(src, misnamed);

            var steps = new List<string>();
            var outcome = await ImagePipeline.LoadFirstPhotoAsync(ctrl, misnamed, steps.Add);
            try
            {
                Assert.AreEqual(FirstLoadKind.PreviewLoaded, outcome.Kind);
                Assert.IsInstanceOfType<PreviewDisplayItem>(outcome.Item);
                CollectionAssert.AreEqual(new[] { "Webp", "HeifEmbeddedOnly" }, steps);
            }
            finally { outcome.Item?.Release(); }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Oversized_image_whose_primary_reader_throws_never_runs_another_full_decode()
    {
        AppConfig.Settings = new AppSettings();
        using var gpu = new CanvasDevice();
        int max = gpu.MaximumBitmapSizeInPixels;
        if (max > 65536) Assert.Inconclusive($"Device limit {max} px too large to test cheaply");
        using var ctrl = new CanvasRenderTarget(gpu, 1, 1, 96);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyNoMagickOversized_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var path = Path.Combine(dir, "oversized.png");
            File.WriteAllBytes(path, MakePngWithDimensions((uint)(max + 16), 16));

            // A throwing stand-in, then each real fallback: none may start a full decode the GPU can't hold.
            var throwingPrimary = new HqDecoder
            {
                Name = "ThrowingPrimary",
                Execute = (_, _, _) => throw new InvalidDataException("simulated >2 GB decode failure")
            };
            var identity = ImageIdentity.FromPath(path, CodecDiscovery.Support);

            foreach (var fallback in new[] { Decoders.MagickHq, Decoders.LibRawHq, Decoders.Rawler, Decoders.WicRawHq })
            {
                var plan = new FormatPlan([], [], [throwingPrimary, fallback], [Decoders.LargeWic]);
                var steps = new List<string>();
                using var file = new ImageFile(path);
                var outcome = await ImagePipeline.RunStandardHqWithPlanForTestAsync(ctrl, file, identity, plan,
                    allowLarge: false, onAttempt: steps.Add);
                Assert.AreEqual(HqOutcomeKind.DeferredOversized, outcome.Kind, fallback.Name);
                Assert.IsTrue(outcome.IsOversized, fallback.Name);
                CollectionAssert.AreEqual(new[] { "ThrowingPrimary" }, steps, fallback.Name);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Oversized_file_without_thumbnail_defers_to_tiled_on_first_open_without_a_full_decode()
    {
        AppConfig.Settings = new AppSettings { OpenExitZoom = false };
        using var gpu = new CanvasDevice();
        int max = gpu.MaximumBitmapSizeInPixels;
        if (max > 65536) Assert.Inconclusive($"Device limit {max} px too large to test cheaply");
        using var ctrl = new CanvasRenderTarget(gpu, 1, 1, 96);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyWideAvif_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            foreach (var (name, format, thumbnailStep) in new[]
                     {
                         ("wide.psd", MagickFormat.Psd, "PsdEmbedded"), ("wide.avif", MagickFormat.Avif, "HeifEmbeddedOnly")
                     })
            {
                var path = Path.Combine(dir, name);
                using (var img = new MagickImage(MagickColors.Coral, (uint)(max + 16), 64) { Format = format })
                    img.Write(path);

                var steps = new List<string>();
                var outcome = await ImagePipeline.LoadFirstPhotoAsync(ctrl, path, steps.Add);
                CollectionAssert.AreEqual(new[] { thumbnailStep }, steps, $"{name}: {string.Join(" -> ", steps)}");
                Assert.AreEqual(FirstLoadKind.DeferToTiledHq, outcome.Kind, name);
                Assert.IsTrue(outcome.IsOversized, name);
            }

            var damaged = Path.Combine(dir, "damaged_thumbnail.psd");
            File.WriteAllBytes(damaged, PsdThumbnailTests.MakePsd(max + 16, 64, thumbnail: new byte[200]));
            var damagedSteps = new List<string>();
            var damagedOutcome = await ImagePipeline.LoadFirstPhotoAsync(ctrl, damaged, damagedSteps.Add);
            CollectionAssert.AreEqual(new[] { "PsdEmbedded" }, damagedSteps, string.Join(" -> ", damagedSteps));
            Assert.AreEqual(FirstLoadKind.DeferToTiledHq, damagedOutcome.Kind);

            // OpenExitZoom = true skips Step A; the header probe still avoids AvifHq and Step C only checks HeifEmbeddedOnly.
            AppConfig.Settings = new AppSettings { OpenExitZoom = true };
            var oezSteps = new List<string>();
            var oezOutcome = await ImagePipeline.LoadFirstPhotoAsync(ctrl, Path.Combine(dir, "wide.avif"), oezSteps.Add);
            CollectionAssert.AreEqual(new[] { "HeifEmbeddedOnly" }, oezSteps, string.Join(" -> ", oezSteps));
            Assert.AreEqual(FirstLoadKind.DeferToTiledHq, oezOutcome.Kind);
            Assert.IsTrue(oezOutcome.IsOversized);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Psd_without_a_usable_thumbnail_reports_its_size()
    {
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyPsdSize_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var plain = Path.Combine(dir, "plain.psd");
            var damaged = Path.Combine(dir, "damaged.psd");
            File.WriteAllBytes(plain, PsdThumbnailTests.MakePsd(120, 80));
            File.WriteAllBytes(damaged, PsdThumbnailTests.MakePsd(120, 80, thumbnail: new byte[200]));

            foreach (var path in new[] { plain, damaged })
            {
                var result = await PsdReader.GetEmbedded(ctrl, path);
                Assert.AreEqual(PreviewStepStatus.NoThumbnail, result.Status, path);
                Assert.AreEqual(new ImageSize(120, 80), result.DiscoveredSize, path);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>A PSD without a stored thumbnail is decoded in the heavy lane; a shrunk Magick preview keeps its transparency.</summary>
    [TestMethod]
    [DataRow(".psd")]
    [DataRow(".tga")]
    public async Task Magick_preview_is_heavy_shrunk_and_transparent(string extension)
    {
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var path = Path.Combine(Path.GetTempPath(), "FlyMagickPreview_" + Guid.NewGuid().ToString("N") + extension);
        try
        {
            // Left half opaque blue, right half red but fully transparent: the red must not show.
            using (var img = new MagickImage(new MagickColor("#FF000000"), 1200, 900))
            using (var left = new MagickImage(MagickColors.Blue, 600, 900))
            {
                img.Composite(left, 0, 0, CompositeOperator.Copy);
                img.Write(path);
            }

            using var file = new ImageFile(path);
            var (light, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light);
            Assert.AreEqual(PreviewOutcomeKind.NeedsHeavy, light.Kind);

            var steps = new List<string>();
            var (heavy, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Heavy, light.Hint, steps.Add);
            CollectionAssert.AreEqual(new[] { "MagickResized" }, steps);
            var item = heavy.Item!;
            try
            {
                Assert.AreEqual((800u, 600u), (item.Bitmap.SizeInPixels.Width, item.Bitmap.SizeInPixels.Height));
                Assert.AreEqual((1200.0, 900.0), (item.Metadata!.FullWidth, item.Metadata.FullHeight));
                var pixels = item.Bitmap.GetPixelColors(0, 300, 800, 1);
                Assert.AreEqual(Windows.UI.Color.FromArgb(255, 0, 0, 255), pixels[100]);
                Assert.AreEqual(Windows.UI.Color.FromArgb(0, 0, 0, 0), pixels[700]);
            }
            finally { item.Release(); }
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Oversized_jpeg_named_psd_gets_a_jpeg_preview_on_first_open()
    {
        AppConfig.Settings = new AppSettings { OpenExitZoom = false };
        using var gpu = new CanvasDevice();
        int max = gpu.MaximumBitmapSizeInPixels;
        if (max > 65536) Assert.Inconclusive($"Device limit {max} px too large to test cheaply");
        using var ctrl = new CanvasRenderTarget(gpu, 1, 1, 96);
        var path = Path.Combine(Path.GetTempPath(), "FlyJpegAsPsd_" + Guid.NewGuid().ToString("N") + ".psd");
        try
        {
            using (var img = new MagickImage(MagickColors.Coral, (uint)(max + 16), 64) { Format = MagickFormat.Jpeg })
                img.Write(path);

            var outcome = await ImagePipeline.LoadFirstPhotoAsync(ctrl, path);
            try
            {
                Assert.AreEqual(FirstLoadKind.PreviewLoaded, outcome.Kind);
                Assert.IsTrue(outcome.IsOversized);
            }
            finally { outcome.Item?.Release(); }
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Oversized_check_never_asks_Magick_about_camera_raw()
    {
        // WIC can't read a PSD, so only Magick can tell its size.
        var path = Path.Combine(Path.GetTempPath(), "FlyRawNoMagick_" + Guid.NewGuid().ToString("N") + ".psd");
        try
        {
            using (var img = new MagickImage(MagickColors.Coral, 120, 80) { Format = MagickFormat.Psd })
                img.Write(path);
            using var file = new ImageFile(path);

            var (_, asRaw) = await ImageHeaderProbe.IsOversizedAsync(file, ImageFormat.Raw, default, maxSize: 64);
            Assert.IsFalse(asRaw.HasValidSize);

            var (oversized, _) = await ImageHeaderProbe.IsOversizedAsync(file, ImageFormat.Psd, default, maxSize: 64);
            Assert.IsTrue(oversized);
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }
    [TestMethod]
    public async Task Misnamed_files_sharing_WicHq_chain_still_decode_in_hq_and_first_open()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlySameChain_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var jpgInMpo = Path.Combine(dir, "photo.mpo");
            var jpgInBmp = Path.Combine(dir, "photo.bmp");
            var bmpInJpg = Path.Combine(dir, "bitmap.jpg");
            using (var img = new MagickImage(MagickColors.Coral, 64, 48))
            {
                img.Format = MagickFormat.Jpeg;
                img.Write(jpgInMpo);
                img.Write(jpgInBmp);
                img.Format = MagickFormat.Bmp;
                img.Write(bmpInJpg);
            }

            foreach (var path in new[] { jpgInMpo, jpgInBmp, bmpInJpg })
            {
                var hq = await ImagePipeline.LoadHqAsync(ctrl, path);
                try
                {
                    Assert.AreEqual(HqOutcomeKind.Loaded, hq.Kind, path);
                    Assert.IsInstanceOfType<StaticHqDisplayItem>(hq.Item, path);
                    Assert.AreEqual(64u, hq.Item.Bitmap.SizeInPixels.Width, path);
                }
                finally { hq.Item?.Release(); }

                var first = await ImagePipeline.LoadFirstPhotoAsync(ctrl, path);
                try
                {
                    Assert.AreEqual(FirstLoadKind.HqLoaded, first.Kind, path);
                    Assert.IsInstanceOfType<StaticHqDisplayItem>(first.Item, path);
                }
                finally { first.Item?.Release(); }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Misnamed_png_as_jpg_applies_png_size_policy_in_light_lane()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyMisnamedJpg_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // 200 MP PNG named .jpg -> switches to Png and defers to HQ with 0 resize steps.
            var huge = Path.Combine(dir, "huge_png_as.jpg");
            File.WriteAllBytes(huge, MakePngWithDimensions(20_000, 10_000));
            using (var file = new ImageFile(huge))
            {
                var steps = new List<string>();
                var (outcome, format) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light, onAttempt: steps.Add);
                Assert.AreEqual(PreviewOutcomeKind.DeferredToHq, outcome.Kind);
                Assert.AreEqual(new ImageSize(20_000, 10_000), outcome.Size);
                Assert.AreEqual(ImageFormat.Png, format);
                Assert.AreEqual(0, steps.Count, $"Expected 0 resize steps, ran: {string.Join("->", steps)}");
            }

            // 30 MP PNG named .jpg -> switches to Png (>16 MP FullDecode Light cap) -> NeedsHeavy.
            var medium = Path.Combine(dir, "medium_png_as.jpg");
            File.WriteAllBytes(medium, MakePngWithDimensions(6_000, 5_000));
            using (var file = new ImageFile(medium))
            {
                var steps = new List<string>();
                var (outcome, format) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light, onAttempt: steps.Add);
                Assert.AreEqual(PreviewOutcomeKind.NeedsHeavy, outcome.Kind);
                Assert.AreEqual(new ImageSize(6_000, 5_000), outcome.Hint.Size);
                Assert.AreEqual(ImageFormat.Png, format);
                Assert.AreEqual(0, steps.Count);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Animated_gif_apng_and_webp_misnamed_as_jpg_animate_in_hq()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var gifSrc = Path.Combine(AppContext.BaseDirectory, "TestData", "Color", "p3-v4-anim.gif");
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyAnimJpg_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var gifAsJpg = Path.Combine(dir, "anim_gif_as.jpg");
            File.Copy(gifSrc, gifAsJpg);

            var apngAsJpg = Path.Combine(dir, "anim_apng_as.jpg");
            await File.WriteAllBytesAsync(apngAsJpg, MakeMinimalApng());

            var webpAsJpg = Path.Combine(dir, "anim_webp_as.jpg");
            await File.WriteAllBytesAsync(webpAsJpg, WebpFallbackTests.AnimatedWebp(gifSrc));

            foreach (var (path, expectedFormat, expectedStep) in new[]
            {
                (gifAsJpg, ImageFormat.Gif, "Gif"),
                (apngAsJpg, ImageFormat.Png, "Png"),
                (webpAsJpg, ImageFormat.Webp, "Webp")
            })
            {
                var steps = new List<string>();
                using var file = new ImageFile(path);
                var (outcome, format) = await ImagePipeline.DecodeHqWithTraceAsync(ctrl, file, onAttempt: steps.Add);
                try
                {
                    Assert.AreEqual(HqOutcomeKind.Loaded, outcome.Kind, path);
                    Assert.AreEqual(expectedFormat, format, path);
                    Assert.IsInstanceOfType<AnimatedHqDisplayItem>(outcome.Item, path);
                    CollectionAssert.AreEqual(new[] { expectedStep }, steps, path);
                }
                finally { outcome.Item?.Release(); }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Strict_path_decoders_open_zero_ImageFile_streams_on_normal_heic_and_jxl()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);

        var heic = Path.Combine(AppContext.BaseDirectory, "TestData", "Heif", "with_thumbnail.heic");
        var jxl = Path.Combine(AppContext.BaseDirectory, "TestData", "Color", "p3-v4.jxl");

        foreach (var path in new[] { heic, jxl })
        {
            using (var f = new ImageFile(path))
            {
                var (pv, _) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, f, PreviewCost.Light);
                pv.Item?.Release();
                Assert.AreEqual(PreviewOutcomeKind.Loaded, pv.Kind, path);
                Assert.AreEqual(0, f.StreamOpenCount, $"Preview of {path} must not open an ImageFile stream");
            }
            using (var f = new ImageFile(path))
            {
                var (hq, _) = await ImagePipeline.DecodeHqWithTraceAsync(ctrl, f);
                hq.Item?.Release();
                Assert.AreEqual(HqOutcomeKind.Loaded, hq.Kind, path);
                Assert.AreEqual(0, f.StreamOpenCount, $"HQ of {path} must not open an ImageFile stream");
            }
        }
    }

    [TestMethod]
    public async Task Misnamed_png_with_raw_extension_switches_to_png_after_strict_raw_failure()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);

        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyRawMisnamed_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var path = Path.Combine(dir, "actually_png.nef");
            await File.WriteAllBytesAsync(path, MakePngWithDimensions(4, 4));

            var steps = new List<string>();
            using var f = new ImageFile(path);
            var (pv, pvFormat) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, f, PreviewCost.Light, onAttempt: steps.Add);
            pv.Item?.Release();
            Assert.AreEqual(PreviewOutcomeKind.Loaded, pv.Kind);
            Assert.AreEqual(ImageFormat.Png, pvFormat);
            Assert.IsFalse(steps.Contains("WicEmbedded"), $"WicEmbedded should not run before switching to Png: {string.Join(" -> ", steps)}");

            var hqSteps = new List<string>();
            using var f2 = new ImageFile(path);
            var (hq, hqFormat) = await ImagePipeline.DecodeHqWithTraceAsync(ctrl, f2, onAttempt: hqSteps.Add);
            hq.Item?.Release();
            Assert.AreEqual(HqOutcomeKind.Loaded, hq.Kind);
            Assert.AreEqual(ImageFormat.Png, hqFormat);
            Assert.IsTrue(hqSteps.Contains("Png"), $"Expected Png in HQ steps: {string.Join(" -> ", hqSteps)}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Format_corrected_without_a_second_pass_is_the_one_reported()
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        var path = Path.Combine(Path.GetTempPath(), "FlyBmpAsPng_" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            using (var img = new MagickImage(MagickColors.Red, 20, 10))
            {
                img.Format = MagickFormat.Bmp;
                img.Write(path);
            }

            // PNG and BMP have the same preview decoders, so the pass goes on as BMP.
            using var file = new ImageFile(path);
            var (outcome, format) = await ImagePipeline.DecodePreviewWithTraceAsync(ctrl, file, PreviewCost.Light);
            outcome.Item?.Release();
            Assert.AreEqual(PreviewOutcomeKind.Loaded, outcome.Kind);
            Assert.AreEqual(ImageFormat.Bmp, format);
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    [TestMethod]
    public void Only_a_raw_develop_runs_without_reading_the_size_first()
    {
        // A decoder without a header probe runs at any size, so a forgotten one must not go unnoticed.
        var unprobed = typeof(Decoders).GetFields().Select(f => f.GetValue(null)).OfType<PreviewDecoder>()
            .Where(d => !d.Cost.IsInstant && d.HeaderProbe == null).ToArray();
        CollectionAssert.AreEqual(new[] { Decoders.LibRawDeveloped }, unprobed);
    }

    [TestMethod]
    public void Strict_path_decoders_never_sniff_before_running()
    {
        foreach (var d in new[] { Decoders.HeifEmbeddedOnly, Decoders.HeifResized, Decoders.DdsResized,
            Decoders.JxlResized, Decoders.PsdEmbedded, Decoders.SvgResized, Decoders.PdfResized,
            Decoders.LibRawEmbedded, Decoders.LibRawDeveloped })
        {
            Assert.IsFalse(d.AcceptsAnyFormat, $"{d.Name} is strict and must not sniff upfront");
        }

        foreach (var d in new[] { Decoders.HeifHq, Decoders.AvifHq, Decoders.DdsHq, Decoders.JxlHq,
            Decoders.SvgHq, Decoders.PdfHq, Decoders.Gif, Decoders.Webp,
            Decoders.Tiff, Decoders.Rawler, Decoders.LibRawHq, Decoders.LargeHeif, Decoders.LargeJxl })
        {
            Assert.IsFalse(d.AcceptsAnyFormat, $"{d.Name} is strict and must not sniff upfront");
        }
    }

    [TestMethod]
    public async Task Oversized_dng_first_open_skips_non_instant_WicEmbeddedDng_and_defers_to_tiled_hq()
    {
        AppConfig.Settings = new AppSettings { OpenExitZoom = false };
        using var gpu = new CanvasDevice(forceSoftwareRenderer: false);
        using var ctrl = new CanvasRenderTarget(gpu, 1, 1, 96);
        uint over = (uint)gpu.MaximumBitmapSizeInPixels + 1;

        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyOversizedDng_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // Minimal uncompressed TIFF-header DNG over the GPU limit with no embedded preview.
            var path = Path.Combine(dir, "oversized_no_thumb.dng");
            await File.WriteAllBytesAsync(path, MakeMinimalTiffHeader(over, 2_000));

            var steps = new List<string>();
            var outcome = await ImagePipeline.LoadFirstPhotoAsync(ctrl, path, onAttempt: steps.Add);
            outcome.Item?.Release();

            Assert.AreEqual(FirstLoadKind.DeferToTiledHq, outcome.Kind, $"Steps: {string.Join(" -> ", steps)}");
            Assert.IsTrue(outcome.IsOversized);
            Assert.IsFalse(steps.Contains("WicEmbedded"),
                $"WicEmbeddedDng must not decode an oversized DNG: {string.Join(" -> ", steps)}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static byte[] MakeMinimalTiffHeader(uint width, uint height)
    {
        // Little-endian classic TIFF ("II", 42) with 1 IFD at offset 8: 7 minimal tags so WIC parses dimensions.
        const int entryCount = 7;
        var buf = new byte[8 + 2 + entryCount * 12 + 4];
        buf[0] = (byte)'I'; buf[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8), entryCount);

        int o = 10;
        void Tag(ushort id, ushort type, uint count, uint value)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o), id);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o + 2), type);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(o + 4), count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(o + 8), value);
            o += 12;
        }
        Tag(256, 4, 1, width);       // ImageWidth (LONG)
        Tag(257, 4, 1, height);      // ImageLength (LONG)
        Tag(258, 3, 1, 8);           // BitsPerSample (SHORT = 8)
        Tag(259, 3, 1, 1);           // Compression (SHORT = None)
        Tag(262, 3, 1, 1);           // PhotometricInterpretation (SHORT = BlackIsZero)
        Tag(273, 4, 1, (uint)buf.Length); // StripOffsets
        Tag(278, 4, 1, height);      // RowsPerStrip
        return buf;
    }

    private static byte[] MakeDdsHeader(uint width, uint height, uint mipCount, bool hasMipFlag)
    {
        var buf = new byte[DdsHeader.HeaderSize];
        "DDS "u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), 124);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), hasMipFlag ? 0x20000u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28), mipCount);
        return buf;
    }

    private static byte[] MakePngWithDimensions(uint width, uint height)
    {
        using var img = new MagickImage(MagickColors.Blue, 1, 1);
        img.Format = MagickFormat.Png;
        var bytes = img.ToByteArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), height);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29), Crc32(bytes.AsSpan(12, 17)));
        return bytes;
    }

    private static byte[] MakeJpegWithDimensions(ushort width, ushort height)
    {
        using var img = new MagickImage(MagickColors.Green, 1, 1);
        img.Format = MagickFormat.Jpeg;
        var bytes = img.ToByteArray();
        for (int i = 2; i + 8 < bytes.Length;)
        {
            if (bytes[i] != 0xFF) { i++; continue; }
            byte marker = bytes[i + 1];
            if (marker is 0xC0 or 0xC2)
            {
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i + 5), height);
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i + 7), width);
                return bytes;
            }
            if (marker is 0xD8 or 0xD9) { i += 2; continue; }
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i + 2));
            i += 2 + segLen;
        }
        Assert.Fail("SOF marker not found in generated JPEG");
        return bytes;
    }

    private static byte[] MakeMinimalApng()
    {
        // Insert an acTL chunk (2 frames, infinite loop) right after IHDR of a valid 1x1 PNG.
        var png = MakePngWithDimensions(1, 1);
        const int afterIhdr = 8 + 4 + 4 + 13 + 4; // sig + IHDR chunk (33 bytes)
        var acTlData = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(acTlData.AsSpan(0), 2); // num_frames
        BinaryPrimitives.WriteUInt32BigEndian(acTlData.AsSpan(4), 0); // num_plays
        var acTlChunk = MakePngChunk("acTL"u8, acTlData);

        var result = new byte[png.Length + acTlChunk.Length];
        Buffer.BlockCopy(png, 0, result, 0, afterIhdr);
        Buffer.BlockCopy(acTlChunk, 0, result, afterIhdr, acTlChunk.Length);
        Buffer.BlockCopy(png, afterIhdr, result, afterIhdr + acTlChunk.Length, png.Length - afterIhdr);
        return result;
    }

    private static byte[] MakePngChunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0), (uint)data.Length);
        type.CopyTo(chunk.AsSpan(4));
        data.CopyTo(chunk.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc32(chunk.AsSpan(4, 4 + data.Length)));
        return chunk;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
