#nullable enable
using System;
using System.Buffers.Binary;
using FlyPhotos.Core.Model;

namespace FlyPhotos.Display.ImageReading;

/// <summary>Pixel dimensions of an image's full frame (oriented where known).</summary>
internal readonly record struct ImageSize(int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;
    public long Pixels => (long)Width * Height;
    public int MaxSide => Math.Max(Width, Height);
    public bool IsOversized(int maxBitmapSize) => Width > maxBitmapSize || Height > maxBitmapSize;
}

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

/// <summary>Execution budget required for one preview decode step.</summary>
internal enum PreviewCost { Light, Heavy, Skip }

/// <summary>Result kind of a preview load attempt.</summary>
internal enum PreviewOutcomeKind { Loaded, NeedsHeavy, DeferredToHq, Failed }

/// <summary>Header metadata and resume position carried from the light pass to the heavy pass.</summary>
internal readonly record struct PreviewHint(
    ImageSize? Size = null,
    ImageFormat? Format = null,
    string? Extension = null,
    DdsHeaderInfo? Dds = null,
    int StartIndex = 0);

/// <summary>Outcome of loading a preview: loaded bitmap, hand-off to heavy lane, deferred to HQ, or failed.</summary>
internal readonly record struct PreviewOutcome(
    PreviewOutcomeKind Kind,
    PreviewDisplayItem? Item = null,
    ImageSize? Size = null,
    PreviewHint Hint = default)
{
    public static PreviewOutcome Loaded(PreviewDisplayItem item) => new(PreviewOutcomeKind.Loaded, Item: item);
    public static PreviewOutcome NeedsHeavy(PreviewHint hint = default) => new(PreviewOutcomeKind.NeedsHeavy, Hint: hint);
    public static PreviewOutcome DeferredToHq(ImageSize size) => new(PreviewOutcomeKind.DeferredToHq, Size: size);
    public static PreviewOutcome Failed() => new(PreviewOutcomeKind.Failed);
}

/// <summary>
/// Pure classification of preview decode cost by decoder tier and image pixel count.
/// Separates cheap embedded/small resizes (Light) from throttled full decodes (Heavy) and super-large
/// images that should never be scaled for a thumbnail (Skip).
/// </summary>
internal static class PreviewPolicy
{
    // Tier 1: sub-resolution / streaming (JPEG 1/8 IDCT = 1/64 pixels, JPEG XR).
    public const long StreamingLightMaxPixels = 40_000_000;
    public const long StreamingHeavyMaxPixels = 300_000_000;
    public const int StreamingMaxSide = 65_535;

    // Tier 2A/2B: standard full-decode (~4-6 B/px). HEIF uses a lower Light cap because dav1d/libde265 multithread internally.
    public const long FullDecodeLightMaxPixels = 16_000_000;
    public const long FullDecodeHeavyMaxPixels = 100_000_000;
    public const int FullDecodeMaxSide = 65_535;
    public const long HeifLightMaxPixels = 4_000_000;

    // Tier 2C: LibRaw half-size develop (1/4 pixels, PPL-parallel, cancellable).
    public const long LibRawHeavyMaxPixels = 150_000_000;

    // Tier 2D: DDS — DirectXTex LoadFromDDSFile reads the whole file before PickMip.
    public const long DdsLightMaxBytes = 32L * 1024 * 1024;
    public const long DdsHeavyMaxBytes = 256L * 1024 * 1024;

    // Tier 3: ImageMagick Q16-HDRI float cache (12-16 B/px) + OpenMP threads.
    public const long MagickHeavyMaxPixels = 50_000_000;
    public const int MagickMaxSide = 16_384;

    /// <summary>True when a step never decodes full raster pixels and needs no size check.</summary>
    public static bool IsInstantStep(DecodeStep step, ImageFormat format, string extension) => step switch
    {
        DecodeStep.HeifEmbeddedOnly or DecodeStep.LibRawEmbedded or DecodeStep.PsdEmbedded
            or DecodeStep.SvgResized or DecodeStep.PdfResized or DecodeStep.IcoPreview => true,
        // The WIC DNG codec returns a full-size decode as the thumbnail of ProRAW/stitched DNGs.
        DecodeStep.WicEmbedded => !(format == ImageFormat.Raw && extension.Equals(".dng", StringComparison.OrdinalIgnoreCase)),
        _ => false
    };

    /// <summary>True when a step never runs in the Light lane regardless of size, avoiding probes in Light.</summary>
    public static bool IsNeverLight(DecodeStep step) =>
        step is DecodeStep.MagickResized or DecodeStep.LibRawDeveloped;

    /// <summary>Classifies one preview step given the image's pixel dimensions and optional DDS header.</summary>
    public static PreviewCost Classify(DecodeStep step, ImageFormat format, string extension, ImageSize size,
        DdsHeaderInfo? dds = null)
    {
        if (IsInstantStep(step, format, extension)) return PreviewCost.Light;
        if (!size.IsValid) return IsNeverLight(step) ? PreviewCost.Heavy : PreviewCost.Light;

        return step switch
        {
            DecodeStep.MagickResized =>
                size.Pixels > MagickHeavyMaxPixels || size.MaxSide > MagickMaxSide
                    ? PreviewCost.Skip : PreviewCost.Heavy,

            DecodeStep.LibRawDeveloped =>
                size.Pixels > LibRawHeavyMaxPixels ? PreviewCost.Skip : PreviewCost.Heavy,

            DecodeStep.HeifResized =>
                size.Pixels > FullDecodeHeavyMaxPixels || size.MaxSide > FullDecodeMaxSide ? PreviewCost.Skip
                : size.Pixels <= HeifLightMaxPixels ? PreviewCost.Light
                : PreviewCost.Heavy,

            DecodeStep.MagicScalerResized when format == ImageFormat.Jpeg || ImageFormats.IsJpegXr(extension) =>
                size.Pixels > StreamingHeavyMaxPixels || size.MaxSide > StreamingMaxSide ? PreviewCost.Skip
                : size.Pixels <= StreamingLightMaxPixels ? PreviewCost.Light
                : PreviewCost.Heavy,

            // JxlResized reads only the DC pass of a large lossy JXL, but a lossless one has none: full decode.
            DecodeStep.MagicScalerResized or DecodeStep.WicResized or DecodeStep.WicEmbedded or DecodeStep.JxlResized =>
                ClassifyFullDecode(size),

            DecodeStep.DdsResized => ClassifyDds(size, dds),

            _ => PreviewCost.Light
        };
    }

    private static PreviewCost ClassifyFullDecode(ImageSize size) =>
        size.Pixels > FullDecodeHeavyMaxPixels || size.MaxSide > FullDecodeMaxSide ? PreviewCost.Skip
        : size.Pixels <= FullDecodeLightMaxPixels ? PreviewCost.Light
        : PreviewCost.Heavy;

    private static PreviewCost ClassifyDds(ImageSize size, DdsHeaderInfo? dds)
    {
        if (dds is not { } info) return ClassifyFullDecode(size);
        if (info.FileBytes > DdsHeavyMaxBytes) return PreviewCost.Skip;
        if (info.HasSmallMip())
            return info.FileBytes <= DdsLightMaxBytes ? PreviewCost.Light : PreviewCost.Heavy;
        if (size.Pixels > FullDecodeHeavyMaxPixels || size.MaxSide > FullDecodeMaxSide) return PreviewCost.Skip;
        return size.Pixels <= FullDecodeLightMaxPixels && info.FileBytes <= DdsLightMaxBytes
            ? PreviewCost.Light : PreviewCost.Heavy;
    }
}
