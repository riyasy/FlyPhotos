#nullable enable
using FlyPhotos.Core.Model;

namespace FlyPhotos.Display.ImageReading;

// What the three loads of ImagePipeline return: the first photo, a preview, the full image.

/// <summary>Outcome kind of loading the first photo at launch.</summary>
internal enum FirstLoadKind
{
    /// <summary>A preview is ready; the full image is still to load.</summary>
    PreviewLoaded,
    /// <summary>The full image is ready.</summary>
    HqLoaded,
    /// <summary>Oversized and without a quick preview: nothing to show until the tiles are loaded.</summary>
    DeferToTiledHq,
    /// <summary>No decoder could load it.</summary>
    Failed
}

/// <summary>Result of loading the first photo: a preview, an immediate HQ, a deferral to tiled HQ, or a failure.</summary>
/// <param name="Kind">How the load ended.</param>
/// <param name="Item">The preview or the full image; null when deferred or failed.</param>
/// <param name="IsOversized">The image is over the GPU's maximum bitmap size.</param>
internal readonly record struct FirstLoadOutcome(
    FirstLoadKind Kind,
    DisplayItem? Item = null,
    bool IsOversized = false)
{
    /// <summary>A preview is ready; the full image is still to load.</summary>
    public static FirstLoadOutcome PreviewLoaded(PreviewDisplayItem item, bool isOversized = false) =>
        new(FirstLoadKind.PreviewLoaded, item, isOversized);
    /// <summary>The full image is ready.</summary>
    public static FirstLoadOutcome HqLoaded(HqDisplayItem item) => new(FirstLoadKind.HqLoaded, item);
    /// <summary>Nothing to show until the tiles are loaded.</summary>
    public static FirstLoadOutcome DeferToTiledHq() => new(FirstLoadKind.DeferToTiledHq, IsOversized: true);
    /// <summary>Nothing could load it.</summary>
    public static FirstLoadOutcome Failed() => new(FirstLoadKind.Failed);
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

/// <summary>Outcome kind of an HQ image load.</summary>
internal enum HqOutcomeKind
{
    /// <summary>The image is ready.</summary>
    Loaded,
    /// <summary>The image needs tiles, which the caller did not allow.</summary>
    DeferredOversized,
    /// <summary>The caller cancelled the load.</summary>
    Cancelled,
    /// <summary>No decoder could load it.</summary>
    Failed
}

/// <summary>Result of loading an HQ image (standard or tiled).</summary>
/// <param name="Kind">How the load ended.</param>
/// <param name="Item">The image; null unless loaded.</param>
/// <param name="IsOversized">The image is over the GPU's maximum bitmap size.</param>
internal readonly record struct HqOutcome(
    HqOutcomeKind Kind,
    HqDisplayItem? Item = null,
    bool IsOversized = false)
{
    /// <summary>The image is ready.</summary>
    public static HqOutcome Loaded(HqDisplayItem item, bool isOversized) => new(HqOutcomeKind.Loaded, item, isOversized);
    /// <summary>The image needs tiles, and none were decoded.</summary>
    public static HqOutcome DeferredOversized() => new(HqOutcomeKind.DeferredOversized, IsOversized: true);
    /// <summary>The caller cancelled the load.</summary>
    public static HqOutcome Cancelled(bool isOversized) => new(HqOutcomeKind.Cancelled, IsOversized: isOversized);
    /// <summary>Nothing could load it.</summary>
    public static HqOutcome Failed(bool isOversized) => new(HqOutcomeKind.Failed, IsOversized: isOversized);
}
