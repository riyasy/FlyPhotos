#nullable enable
using System;
using FlyPhotos.Core.Model;

namespace FlyPhotos.Display.ImageReading;

/// <summary>Pixel dimensions of an image's full frame (oriented where known).</summary>
internal readonly record struct ImageSize(int Width, int Height)
{
    /// <summary>Both sides are known.</summary>
    public bool IsValid => Width > 0 && Height > 0;
    /// <summary>Total number of pixels.</summary>
    public long Pixels => (long)Width * Height;
    /// <summary>The longer side.</summary>
    public int MaxSide => Math.Max(Width, Height);
    /// <summary>Whether a side is over the GPU's maximum bitmap size, so that the image needs tiles.</summary>
    public bool IsOversized(int maxBitmapSize) => Width > maxBitmapSize || Height > maxBitmapSize;
}

/// <summary>Execution budget required for one preview decode step.</summary>
internal enum PreviewCost
{
    /// <summary>Cheap: runs in the light lane, many at once.</summary>
    Light,
    /// <summary>Expensive: runs in the heavy lane, few at once.</summary>
    Heavy,
    /// <summary>Too expensive for a preview: this decoder is not run.</summary>
    Skip
}

/// <summary>Result kind of a preview load attempt.</summary>
internal enum PreviewOutcomeKind
{
    /// <summary>The preview is ready (or the "file not found" tile is).</summary>
    Loaded,
    /// <summary>The next decoder is too expensive for the light lane: load again in the heavy one.</summary>
    NeedsHeavy,
    /// <summary>Too big to preview: the preview is made from the full image, once that is loaded.</summary>
    DeferredToHq,
    /// <summary>No decoder could make a preview.</summary>
    Failed
}

/// <summary>Resolved identity, probed header metadata, and resume index carried from the light pass to the heavy pass.</summary>
/// <param name="Identity">The format the light pass settled on; null when there was no light pass.</param>
/// <param name="Probe">The size and header data it read.</param>
/// <param name="StartIndex">The decoder to resume at.</param>
internal readonly record struct PreviewHint(
    ImageIdentity? Identity = null,
    ImageProbe Probe = default,
    int StartIndex = 0)
{
    /// <summary>The size the light pass read; null when it is unknown.</summary>
    public ImageSize? Size => Probe.Size;
}

/// <summary>Outcome of loading a preview: loaded bitmap, hand-off to heavy lane, deferred to HQ, or failed.</summary>
/// <param name="Kind">How the load ended.</param>
/// <param name="Item">The preview; null unless loaded.</param>
/// <param name="Size">The image's size, when deferred to HQ.</param>
/// <param name="Hint">Where the heavy lane resumes, when it is needed.</param>
internal readonly record struct PreviewOutcome(
    PreviewOutcomeKind Kind,
    PreviewDisplayItem? Item = null,
    ImageSize? Size = null,
    PreviewHint Hint = default)
{
    /// <summary>The preview is ready.</summary>
    public static PreviewOutcome Loaded(PreviewDisplayItem item) => new(PreviewOutcomeKind.Loaded, Item: item);
    /// <summary>Load again in the heavy lane, from where <paramref name="hint"/> says.</summary>
    public static PreviewOutcome NeedsHeavy(PreviewHint hint = default) => new(PreviewOutcomeKind.NeedsHeavy, Hint: hint);
    /// <summary>Too big to preview; carries the size.</summary>
    public static PreviewOutcome DeferredToHq(ImageSize size) => new(PreviewOutcomeKind.DeferredToHq, Size: size);
    /// <summary>No decoder could make a preview.</summary>
    public static PreviewOutcome Failed() => new(PreviewOutcomeKind.Failed);
}

/// <summary>
/// Declarative preview decode cost rule attached to each <see cref="PreviewDecoder"/>.
/// Separates cheap embedded/small resizes (Light) from throttled full decodes (Heavy) and super-large
/// images deferred to HQ (Skip).
/// </summary>
internal sealed class PreviewCostRule
{
    /// <summary>Always light, so the size is not needed.</summary>
    public bool IsInstant { get; }
    /// <summary>Heavy even for a small image, or when the size is unknown.</summary>
    public bool IsNeverLight { get; }
    /// <summary>The cost for a known size.</summary>
    private readonly Func<ImageProbe, PreviewCost> _evaluate;

    /// <summary>Private: the rules are the static fields below.</summary>
    private PreviewCostRule(bool isInstant, bool isNeverLight, Func<ImageProbe, PreviewCost> evaluate)
    {
        IsInstant = isInstant;
        IsNeverLight = isNeverLight;
        _evaluate = evaluate;
    }

    /// <summary>The cost for what is known. Without a size: heavy when <see cref="IsNeverLight"/>, else light.</summary>
    public PreviewCost Evaluate(ImageProbe probe)
    {
        if (IsInstant) return PreviewCost.Light;
        if (!probe.HasValidSize) return IsNeverLight ? PreviewCost.Heavy : PreviewCost.Light;
        return _evaluate(probe);
    }

    /// <summary>Tier 0: embedded thumbnail, vector render or icon — never decodes a large raster image.</summary>
    public static readonly PreviewCostRule Instant = new(isInstant: true, isNeverLight: false, static _ => PreviewCost.Light);

    /// <summary>Tier 1: sub-resolution / streaming (JPEG 1/8 IDCT, JPEG XR).</summary>
    public static readonly PreviewCostRule Streaming = new(isInstant: false, isNeverLight: false, static p =>
        p.Size!.Value.Pixels > PreviewPolicy.StreamingHeavyMaxPixels || p.Size.Value.MaxSide > PreviewPolicy.StreamingMaxSide
            ? PreviewCost.Skip
            : p.Size.Value.Pixels <= PreviewPolicy.StreamingLightMaxPixels ? PreviewCost.Light : PreviewCost.Heavy);

    /// <summary>Tier 2A: standard single-thread full decode (~4-6 B/px).</summary>
    public static readonly PreviewCostRule FullDecode = new(isInstant: false, isNeverLight: false, static p =>
        ClassifyFullDecode(p.Size!.Value));

    /// <summary>Tier 2B: multi-threaded full decode (libheif / dav1d / libde265).</summary>
    public static readonly PreviewCostRule Heif = new(isInstant: false, isNeverLight: false, static p =>
        p.Size!.Value.Pixels > PreviewPolicy.FullDecodeHeavyMaxPixels || p.Size.Value.MaxSide > PreviewPolicy.FullDecodeMaxSide
            ? PreviewCost.Skip
            : p.Size.Value.Pixels <= PreviewPolicy.HeifLightMaxPixels ? PreviewCost.Light : PreviewCost.Heavy);

    /// <summary>Tier 2C: LibRaw half-size develop (1/4 pixels, PPL-parallel, cancellable).</summary>
    public static readonly PreviewCostRule LibRawDevelop = new(isInstant: false, isNeverLight: true, static p =>
        p.Size!.Value.Pixels > PreviewPolicy.LibRawHeavyMaxPixels ? PreviewCost.Skip : PreviewCost.Heavy);

    /// <summary>Tier 2D: DDS (whole-file read + mipmap-aware resize).</summary>
    public static readonly PreviewCostRule Dds = new(isInstant: false, isNeverLight: false, static p =>
        ClassifyDds(p.Size!.Value, p.Dds));

    /// <summary>Tier 3: ImageMagick Q16-HDRI float cache (12-16 B/px) + OpenMP.</summary>
    public static readonly PreviewCostRule Magick = new(isInstant: false, isNeverLight: true, static p =>
        p.Size!.Value.Pixels > PreviewPolicy.MagickHeavyMaxPixels || p.Size.Value.MaxSide > PreviewPolicy.MagickMaxSide
            ? PreviewCost.Skip : PreviewCost.Heavy);

    /// <summary>The cost of a single-threaded full decode.</summary>
    internal static PreviewCost ClassifyFullDecode(ImageSize size) =>
        size.Pixels > PreviewPolicy.FullDecodeHeavyMaxPixels || size.MaxSide > PreviewPolicy.FullDecodeMaxSide ? PreviewCost.Skip
        : size.Pixels <= PreviewPolicy.FullDecodeLightMaxPixels ? PreviewCost.Light
        : PreviewCost.Heavy;

    /// <summary>The cost of a DDS: by file size, as the whole file is read, and by pixels unless a small mip level is stored.</summary>
    internal static PreviewCost ClassifyDds(ImageSize size, DdsHeaderInfo? dds)
    {
        if (dds is not { } info) return ClassifyFullDecode(size);
        if (info.FileBytes > PreviewPolicy.DdsHeavyMaxBytes) return PreviewCost.Skip;
        if (info.HasSmallMip())
            return info.FileBytes <= PreviewPolicy.DdsLightMaxBytes ? PreviewCost.Light : PreviewCost.Heavy;
        if (size.Pixels > PreviewPolicy.FullDecodeHeavyMaxPixels || size.MaxSide > PreviewPolicy.FullDecodeMaxSide) return PreviewCost.Skip;
        return size.Pixels <= PreviewPolicy.FullDecodeLightMaxPixels && info.FileBytes <= PreviewPolicy.DdsLightMaxBytes
            ? PreviewCost.Light : PreviewCost.Heavy;
    }
}

/// <summary>Threshold constants governing <see cref="PreviewCostRule"/> tiers.</summary>
internal static class PreviewPolicy
{
    // Tier 1: sub-resolution / streaming (JPEG 1/8 IDCT = 1/64 pixels, JPEG XR).
    /// <summary>Up to this, light.</summary>
    public const long StreamingLightMaxPixels = 40_000_000;
    /// <summary>Up to this, heavy; above it, skipped.</summary>
    public const long StreamingHeavyMaxPixels = 300_000_000;
    /// <summary>With a longer side, skipped.</summary>
    public const int StreamingMaxSide = 65_535;

    // Tier 2A/2B: standard full-decode (~4-6 B/px). HEIF uses a lower Light cap because dav1d/libde265 multithread internally.
    /// <summary>Up to this, light.</summary>
    public const long FullDecodeLightMaxPixels = 16_000_000;
    /// <summary>Up to this, heavy; above it, skipped.</summary>
    public const long FullDecodeHeavyMaxPixels = 100_000_000;
    /// <summary>With a longer side, skipped.</summary>
    public const int FullDecodeMaxSide = 65_535;
    /// <summary>HEIF / AVIF: up to this, light.</summary>
    public const long HeifLightMaxPixels = 4_000_000;

    // Tier 2C: LibRaw half-size develop (1/4 pixels, PPL-parallel, cancellable).
    /// <summary>Up to this, heavy; above it, skipped. Never light.</summary>
    public const long LibRawHeavyMaxPixels = 150_000_000;

    // Tier 2D: DDS — DirectXTex LoadFromDDSFile reads the whole file before PickMip.
    /// <summary>File size up to which it can be light.</summary>
    public const long DdsLightMaxBytes = 32L * 1024 * 1024;
    /// <summary>File size above which it is skipped.</summary>
    public const long DdsHeavyMaxBytes = 256L * 1024 * 1024;

    // Tier 3: ImageMagick Q16-HDRI float cache (12-16 B/px) + OpenMP threads.
    /// <summary>Up to this, heavy; above it, skipped. Never light.</summary>
    public const long MagickHeavyMaxPixels = 50_000_000;
    /// <summary>With a longer side, skipped.</summary>
    public const int MagickMaxSide = 16_384;
}
