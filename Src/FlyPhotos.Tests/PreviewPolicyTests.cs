using System.Buffers.Binary;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using FlyPhotos.Tests.Display.Harness;
using ImageMagick;
using Microsoft.Graphics.Canvas;
using D = FlyPhotos.Display.ImageReading.DecodeStep;

namespace FlyPhotos.Tests;

[TestClass]
public sealed class PreviewPolicyTests
{
    // --- Tier classification ---

    [TestMethod]
    public void Embedded_and_vector_steps_are_always_light_except_dng_wic_embedded()
    {
        var huge = new ImageSize(45_000, 30_000);
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.WicEmbedded, ImageFormat.Jpeg, ".jpg", huge));
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.HeifEmbeddedOnly, ImageFormat.Heif, ".heic", huge));
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.LibRawEmbedded, ImageFormat.Raw, ".dng", huge));
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.PsdEmbedded, ImageFormat.Psd, ".psd", huge));
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.SvgResized, ImageFormat.Svg, ".svg", huge));
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.PdfResized, ImageFormat.Pdf, ".pdf", huge));
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.IcoPreview, ImageFormat.Ico, ".ico", huge));

        // DNG WIC thumbnail can return the full-size image (ProRAW / stitched DNG).
        Assert.IsFalse(PreviewPolicy.IsInstantStep(D.WicEmbedded, ImageFormat.Raw, ".dng"));
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.WicEmbedded, ImageFormat.Raw, ".dng", new(8_000, 6_000)));
        Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(D.WicEmbedded, ImageFormat.Raw, ".dng", new(16_000, 10_000)));
    }

    [TestMethod]
    public void Jpeg_and_jxr_streaming_thresholds_separate_light_heavy_and_skip()
    {
        // Tier 1: <= 40 MP Light, 40-300 MP Heavy, > 300 MP or > 65,535 px Skip.
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.MagicScalerResized, ImageFormat.Jpeg, ".jpg", new(10_000, 2_500)));  // 25 MP panorama
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.MagicScalerResized, ImageFormat.Jpeg, ".jpg", new(8_000, 5_000)));   // 40 MP
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.MagicScalerResized, ImageFormat.Jpeg, ".jpg", new(10_000, 10_000))); // 100 MP
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.MagicScalerResized, ImageFormat.Jpeg, ".jpg", new(24_000, 10_000))); // 240 MP
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.MagicScalerResized, ImageFormat.Jpeg, ".jpg", new(60_000, 3_000)));  // 180 MP wide panorama
        Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(D.MagicScalerResized, ImageFormat.Jpeg, ".jpg", new(45_000, 30_000)));  // 1350 MP (100.jpg)
        Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(D.MagicScalerResized, ImageFormat.Jpeg, ".jpg", new(65_536, 10)));      // > 65,535 px side
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.MagicScalerResized, ImageFormat.Other, ".jxr", new(6_000, 4_000)));
    }

    [TestMethod]
    public void Full_decode_formats_classify_by_megapixels_and_max_side()
    {
        // Tier 2A: <= 16 MP Light, 16-100 MP Heavy, > 100 MP or > 65,535 px Skip.
        foreach (var (step, fmt, ext) in new[]
        {
            (D.WicResized, ImageFormat.Png, ".png"),
            (D.WicResized, ImageFormat.Webp, ".webp"),
            (D.WicResized, ImageFormat.Bmp, ".bmp"),
            (D.WicResized, ImageFormat.Tiff, ".tif"),
            (D.MagicScalerResized, ImageFormat.Other, ".jxl"),
        })
        {
            Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(step, fmt, ext, new(4_000, 3_000)), $"{step}/{ext} 12 MP");
            Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(step, fmt, ext, new(2_000, 25_000)), $"{step}/{ext} 50 MP tall screenshot");
            Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(step, fmt, ext, new(10_000, 8_000)), $"{step}/{ext} 80 MP");
            Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(step, fmt, ext, new(16_384, 16_384)), $"{step}/{ext} 268 MP");
            Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(step, fmt, ext, new(65_536, 10)), $"{step}/{ext} > 65k side");
        }
    }

    [TestMethod]
    public void Heif_uses_lower_light_cap_for_multithreaded_decode_and_skips_over_100mp()
    {
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.HeifResized, ImageFormat.Heif, ".heic", new(2_000, 2_000)));   // 4 MP
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.HeifResized, ImageFormat.Avif, ".avif", new(4_000, 3_000)));   // 12 MP
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.HeifResized, ImageFormat.Avif, ".avif", new(10_000, 8_000)));  // 80 MP
        Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(D.HeifResized, ImageFormat.Heif, ".heic", new(12_000, 10_000)));  // 120 MP
    }

    [TestMethod]
    public void Magick_is_never_light_and_skips_above_50mp_or_16384px()
    {
        Assert.IsTrue(PreviewPolicy.IsNeverLight(D.MagickResized));
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.MagickResized, ImageFormat.Other, ".exr", new(2_000, 2_000)));
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.MagickResized, ImageFormat.Avif, ".avif", new(8_000, 6_000)));  // 48 MP
        Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(D.MagickResized, ImageFormat.Avif, ".avif", new(10_000, 8_000))); // 80 MP fallback blocked
        Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(D.MagickResized, ImageFormat.Other, ".tga", new(16_385, 100)));   // > 16384 px
    }

    [TestMethod]
    public void LibRaw_develop_is_never_light_and_skips_above_150mp()
    {
        Assert.IsTrue(PreviewPolicy.IsNeverLight(D.LibRawDeveloped));
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.LibRawDeveloped, ImageFormat.Raw, ".arw", new(9_500, 6_300)));  // 60 MP
        Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(D.LibRawDeveloped, ImageFormat.Raw, ".arw", new(18_000, 12_000))); // 216 MP
    }

    [TestMethod]
    public void Dds_classification_uses_mipmaps_and_file_size()
    {
        // 4K BC7 with full mip chain (~21 MB): Light.
        var smallMip = new DdsHeaderInfo(new(4_096, 4_096), MipMapCount: 13, FileBytes: 21L * 1024 * 1024);
        Assert.IsTrue(smallMip.HasSmallMip());
        Assert.AreEqual(PreviewCost.Light, PreviewPolicy.Classify(D.DdsResized, ImageFormat.Dds, ".dds", smallMip.Size, smallMip));

        // 8K BC7 with mips (~85 MB): Heavy (LoadFromDDSFile reads the whole 85 MB file).
        var mediumMip = new DdsHeaderInfo(new(8_192, 8_192), MipMapCount: 14, FileBytes: 85L * 1024 * 1024);
        Assert.AreEqual(PreviewCost.Heavy, PreviewPolicy.Classify(D.DdsResized, ImageFormat.Dds, ".dds", mediumMip.Size, mediumMip));

        // 16K uncompressed RGBA8 even with mips (1.4 GB): Skip!
        var hugeFile = new DdsHeaderInfo(new(16_384, 16_384), MipMapCount: 15, FileBytes: 1_400L * 1024 * 1024);
        Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(D.DdsResized, ImageFormat.Dds, ".dds", hugeFile.Size, hugeFile));

        // 16K BC1 without mipmaps (134 MB file, 268 MP full decompress + CPU resize): Skip!
        var noMip = new DdsHeaderInfo(new(16_384, 16_384), MipMapCount: 1, FileBytes: 134L * 1024 * 1024);
        Assert.IsFalse(noMip.HasSmallMip());
        Assert.AreEqual(PreviewCost.Skip, PreviewPolicy.Classify(D.DdsResized, ImageFormat.Dds, ".dds", noMip.Size, noMip));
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

        // Without DDSD_MIPMAPCOUNT flag, mipCount defaults to 1.
        var noMips = MakeDdsHeader(width: 4096, height: 4096, mipCount: 99, hasMipFlag: false);
        Assert.IsTrue(DdsHeader.TryParse(noMips, 16_000_000, out var noMipInfo));
        Assert.AreEqual(1u, noMipInfo.MipMapCount);
        Assert.IsFalse(noMipInfo.HasSmallMip(800));

        // Invalid magic or truncated buffer rejected.
        Assert.IsFalse(DdsHeader.TryParse(bytes.AsSpan(0, 64), 64, out _));
        bytes[0] = (byte)'X';
        Assert.IsFalse(DdsHeader.TryParse(bytes, 16_000_000, out _));
    }

    // --- End-to-end ImageReader.DecodePreview tests ---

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

            // Both exceed their tier's megapixel cap: DeferredToHq on the Light pass, zero resize steps executed.
            var pngSteps = new List<D>();
            using (var file = new ImageFile(hugePng))
            {
                var outcome = await ImageReader.DecodePreview(ctrl, file, PreviewCost.Light, onAttempt: pngSteps.Add);
                Assert.AreEqual(PreviewOutcomeKind.DeferredToHq, outcome.Kind);
                Assert.AreEqual(new ImageSize(20_000, 10_000), outcome.Size);
                Assert.AreEqual(0, pngSteps.Count, "no pixel resize step should run");
            }

            var jpgSteps = new List<D>();
            using (var file = new ImageFile(hugeJpg))
            {
                var outcome = await ImageReader.DecodePreview(ctrl, file, PreviewCost.Light, onAttempt: jpgSteps.Add);
                Assert.AreEqual(PreviewOutcomeKind.DeferredToHq, outcome.Kind);
                Assert.AreEqual(new ImageSize(30_000, 15_000), outcome.Size);
                CollectionAssert.AreEqual(new[] { D.WicEmbedded }, jpgSteps, "only embedded thumb check runs");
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
            // Small PNG renamed to .heic -> switches to Png and decodes in Light pass.
            var small = Path.Combine(dir, "small.heic");
            using (var img = new MagickImage(MagickColors.Red, 200, 100))
            {
                img.Format = MagickFormat.Png;
                img.Write(small);
            }
            using (var file = new ImageFile(small))
            {
                var steps = new List<D>();
                var outcome = await ImageReader.DecodePreview(ctrl, file, PreviewCost.Light, onAttempt: steps.Add);
                Assert.AreEqual(PreviewOutcomeKind.Loaded, outcome.Kind);
                Assert.IsNotNull(outcome.Item);
                outcome.Item.Release();
                Assert.AreEqual(ImageFormat.Png, file.Format);
                CollectionAssert.AreEqual(new[] { D.HeifEmbeddedOnly, D.WicResized }, steps);
            }

            // Super-large PNG renamed to .heic -> switches to Png and defers to HQ without resizing!
            var huge = Path.Combine(dir, "huge.heic");
            File.WriteAllBytes(huge, MakePngWithDimensions(20_000, 10_000));
            using (var file = new ImageFile(huge))
            {
                var steps = new List<D>();
                var outcome = await ImageReader.DecodePreview(ctrl, file, PreviewCost.Light, onAttempt: steps.Add);
                Assert.AreEqual(PreviewOutcomeKind.DeferredToHq, outcome.Kind);
                Assert.AreEqual(new ImageSize(20_000, 10_000), outcome.Size);
                Assert.AreEqual(ImageFormat.Png, file.Format);
                CollectionAssert.AreEqual(new[] { D.HeifEmbeddedOnly }, steps, "WicResized skipped after header check");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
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
            // 96 MP JPEG: WicEmbedded (index 0) is Light, MagicScalerResized (index 1) is Heavy (>40 MP, <=300 MP).
            var bigJpg = Path.Combine(dir, "big.jpg");
            File.WriteAllBytes(bigJpg, MakeJpegWithDimensions(12_000, 8_000));

            PreviewHint hint;
            var lightSteps = new List<D>();
            using (var file = new ImageFile(bigJpg))
            {
                var outcome = await ImageReader.DecodePreview(ctrl, file, PreviewCost.Light, onAttempt: lightSteps.Add);
                Assert.AreEqual(PreviewOutcomeKind.NeedsHeavy, outcome.Kind);
                hint = outcome.Hint;
                Assert.AreEqual(1, hint.StartIndex, "Light pass should record the index of the first heavy step");
                CollectionAssert.AreEqual(new[] { D.WicEmbedded }, lightSteps);
            }

            var heavySteps = new List<D>();
            using (var file = new ImageFile(bigJpg, hint))
            {
                await ImageReader.DecodePreview(ctrl, file, PreviewCost.Heavy, startIndex: hint.StartIndex,
                    onAttempt: heavySteps.Add);
                Assert.IsFalse(heavySteps.Contains(D.WicEmbedded), "Heavy pass must not retry steps before StartIndex");
                CollectionAssert.AreEqual(new[] { D.MagicScalerResized }, heavySteps);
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
            // Plain 32x32 TIFF saved as .dng: LibRawEmbedded/WicEmbedded have no thumb, LibRawDeveloped fails,
            // and trailing MagicScalerResized (which classifies Light for 32x32) must still run in the Heavy pass.
            var fakeDng = Path.Combine(dir, "small.dng");
            using (var img = new MagickImage(MagickColors.Teal, 32, 32))
            {
                img.Format = MagickFormat.Tiff;
                img.Write(fakeDng);
            }

            PreviewHint hint;
            var lightSteps = new List<D>();
            using (var file = new ImageFile(fakeDng))
            {
                var outcome = await ImageReader.DecodePreview(ctrl, file, PreviewCost.Light, onAttempt: lightSteps.Add);
                Assert.AreEqual(PreviewOutcomeKind.NeedsHeavy, outcome.Kind);
                hint = outcome.Hint;
                Assert.IsTrue(hint.StartIndex > 0, "Light pass should stop at LibRawDeveloped");
                Assert.IsFalse(lightSteps.Contains(D.MagicScalerResized));
            }

            var heavySteps = new List<D>();
            using (var file = new ImageFile(fakeDng, hint))
            {
                var outcome = await ImageReader.DecodePreview(ctrl, file, PreviewCost.Heavy, startIndex: hint.StartIndex,
                    onAttempt: heavySteps.Add);
                CollectionAssert.Contains(heavySteps, D.LibRawDeveloped);
                CollectionAssert.Contains(heavySteps, D.MagicScalerResized);
                outcome.Item?.Release();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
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

    // Minimal valid 1x1 PNG with its IHDR dimensions patched (and CRC recomputed) so WIC reads the header without allocating pixels.
    private static byte[] MakePngWithDimensions(uint width, uint height)
    {
        using var img = new MagickImage(MagickColors.Blue, 1, 1);
        img.Format = MagickFormat.Png;
        var bytes = img.ToByteArray();
        // PNG signature (8) + IHDR length (4) + "IHDR" (4) => width at 16, height at 20, CRC over [12..29] at 29.
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), height);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29), Crc32(bytes.AsSpan(12, 17)));
        return bytes;
    }

    // Minimal valid 1x1 JPEG with its SOF0 dimensions patched so WIC reads the header without decoding pixels.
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
                // SOF payload: length(2), precision(1), height(2), width(2).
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
