#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using Microsoft.Graphics.Canvas;
using NLog;

namespace FlyPhotos.Display.ImageReading;

/// <summary>Outcome kind of an HQ image load.</summary>
internal enum HqOutcomeKind
{
    /// <summary>The image is ready (or the "file not found" screen is).</summary>
    Loaded,
    /// <summary>The image needs tiles, which the caller did not allow.</summary>
    DeferredOversized,
    /// <summary>The caller cancelled the load.</summary>
    Cancelled,
    /// <summary>No decoder could load it; the item is the error screen.</summary>
    Failed
}

/// <summary>Result of loading an HQ image (standard or tiled).</summary>
/// <param name="Kind">How the load ended.</param>
/// <param name="Item">The image or the error screen; null when deferred or cancelled.</param>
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
    /// <summary>Nothing could load it; carries the error screen.</summary>
    public static HqOutcome Failed(HqDisplayItem errorItem, bool isOversized) => new(HqOutcomeKind.Failed, errorItem, isOversized);
}

/// <summary>Outcome kind of loading the first photo at launch.</summary>
internal enum FirstLoadKind
{
    /// <summary>A preview is ready; the full image is still to load.</summary>
    PreviewLoaded,
    /// <summary>The full image is ready (or the "file not found" screen is).</summary>
    HqLoaded,
    /// <summary>Oversized and without a quick preview: nothing to show until the tiles are loaded.</summary>
    DeferToTiledHq,
    /// <summary>No decoder could load it; the item is the error screen.</summary>
    Failed
}

/// <summary>Result of loading the first photo: a preview, an immediate HQ, a deferral to tiled HQ, or an error screen.</summary>
/// <param name="Kind">How the load ended.</param>
/// <param name="Item">The preview, the full image or the error screen; null when deferred.</param>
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
    /// <summary>Nothing could load it; carries the error screen.</summary>
    public static FirstLoadOutcome Failed(HqDisplayItem errorItem) => new(FirstLoadKind.Failed, errorItem);
}

/// <summary>
/// Orchestrates image decoding through three linear workflows (<see cref="LoadFirstPhotoAsync"/>,
/// <see cref="LoadPreviewAsync"/>, <see cref="LoadHqAsync"/>) over <see cref="FormatRegistry"/>:
/// the plan says which decoders to try, <see cref="DecodeAttempt"/> runs them and keeps what is learned on the way.
/// <para>
/// Stateless apart from the shared indicator items, so loads run concurrently on any number of thread-pool threads.
/// Every item returned carries its creator's lease except the shared indicator/error items, which are never freed.
/// </para>
/// </summary>
internal static class ImagePipeline
{
    /// <summary>Logs decode traces at debug level.</summary>
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>Provides pre-rendered indicator bitmaps (loading, error, file-not-found) used as fallback display items.</summary>
    private static IndicatorFactory _indicators = null!;

    /// <summary>Backs <see cref="GetLoadingIndicator"/>: made on first use, reset by <see cref="Initialize"/>, never freed.</summary>
    private static DisplayItem? _loadingIndicator;

    /// <summary>Backs <see cref="GetDeferredPreviewIndicator"/>, with the same lifetime.</summary>
    private static DisplayItem? _deferredPreviewIndicator;

    /// <summary>
    /// Initializes shared resources that depend on the Win2D canvas, specifically the <see cref="IndicatorFactory"/>.
    /// Must be called once before any other image loading methods.
    /// </summary>
    public static void Initialize(ICanvasResourceCreatorWithDpi d2dCanvas)
    {
        _indicators = new IndicatorFactory(d2dCanvas);
        _loadingIndicator = null;
        _deferredPreviewIndicator = null;
    }

    /// <summary>
    /// The placeholder shown while nothing of a photo is loaded yet: one shared item (never freed, needs no lease),
    /// so it can be told apart by reference.
    /// </summary>
    public static DisplayItem GetLoadingIndicator() =>
        _loadingIndicator ??= new PreviewDisplayItem(_indicators.Loading, Origin.ErrorScreen);

    /// <summary>The calm icon tile shown in the thumbnail strip when a super-large image's preview is deferred to HQ.</summary>
    public static DisplayItem GetDeferredPreviewIndicator() =>
        _deferredPreviewIndicator ??= new PreviewDisplayItem(_indicators.DeferredPreview, Origin.ErrorScreen);

    /// <summary>The error preview shown when no decoder could make a preview (shared bitmap, never freed).</summary>
    public static PreviewDisplayItem GetPreviewFailedIndicator() =>
        new(_indicators.PreviewFailed, Origin.ErrorScreen);

    /// <summary>The error screen shown when no decoder could load the full image (shared bitmap, never freed).</summary>
    public static HqDisplayItem GetHqFailedIndicator() => HqFailed();

    // --- Entry points ---

    /// <summary>
    /// Loads the best immediate item for the opened photo: disk cache, else fast embedded preview, else standard HQ,
    /// else an oversized-safe preview or deferral to tiled HQ.
    /// </summary>
    /// <param name="ctrl">The Win2D resource creator owning the GPU device.</param>
    /// <param name="path">Full path to the image file on disk.</param>
    /// <param name="onAttempt">Called with the name of each decoder as it is tried (tests and profilers).</param>
    public static async Task<FirstLoadOutcome> LoadFirstPhotoAsync(
        ICanvasResourceCreatorWithDpi ctrl, string path, Action<string>? onAttempt = null)
    {
        // Step 1: if the file no longer exists, show the "file not found" screen.
        if (!File.Exists(path))
            return FirstLoadOutcome.HqLoaded(new StaticHqDisplayItem(_indicators.FileNotFound, Origin.ErrorScreen));

        var identity = ImageIdentity.FromPath(path, CodecDiscovery.Support);
        // Step 2: use the disk-cached preview, if there is one.
        // Open-exit-zoom skips the cached preview so the zoom plays on the full image. PDF's HQ has no pixels of
        // its own (PdfRenderer draws the preview until its first vector render lands), so cached PDF previews still apply.
        bool useDiskCache = !AppConfig.Settings.OpenExitZoom || identity.Format == ImageFormat.Pdf;
        if (useDiskCache && await FromDiskCacheAsync(ctrl, path) is { } cached)
            return FirstLoadOutcome.PreviewLoaded(cached);

        // Step 3: decode the file (steps in DecodeFirstPhotoAsync).
        var (trace, hook) = WrapDebugTrace(onAttempt);
        using var file = new ImageFile(path);
        var (outcome, format) = await RunWithFormatRetryAsync(
            new DecodeAttempt(ctrl, file, identity, onStep: hook),
            DecodeFirstPhotoAsync);

        if (trace != null)
            Logger.Debug("FirstPhoto {0}: format={1}, steps={2}, outcome={3}", path, format, string.Join("->", trace), outcome.Kind);
        return outcome;
    }

    /// <summary>
    /// Loads a low-resolution preview for the thumbnail strip or preview cache: disk cache, else embedded preview,
    /// else a size-classified resized decode up to <paramref name="maxCost"/>.
    /// </summary>
    /// <param name="ctrl">The Win2D resource creator owning the GPU device.</param>
    /// <param name="path">Full path to the image file on disk.</param>
    /// <param name="maxCost">
    /// <see cref="PreviewCost.Light"/> for full-parallelism background loading; <see cref="PreviewCost.Heavy"/>
    /// for the throttled follow-up lane (resumes at <see cref="PreviewHint.StartIndex"/>). Super-large files return
    /// <see cref="PreviewOutcomeKind.DeferredToHq"/> instead of resizing.
    /// </param>
    /// <param name="hint">Resolved format identity, probed header metadata, and resume index from the light pass.</param>
    /// <param name="ct">Cancellation token for cooperative abort of slow preview decodes.</param>
    public static async Task<PreviewOutcome> LoadPreviewAsync(
        ICanvasResourceCreatorWithDpi ctrl, string path, PreviewCost maxCost,
        PreviewHint hint = default, CancellationToken ct = default)
    {
        // Step 1: if the file no longer exists, show the "file not found" tile.
        if (!File.Exists(path))
            return PreviewOutcome.Loaded(new PreviewDisplayItem(_indicators.FileNotFound, Origin.ErrorScreen));

        // Step 2: use the disk-cached preview, if there is one.
        if (await FromDiskCacheAsync(ctrl, path) is { } cached)
            return PreviewOutcome.Loaded(cached);

        // Step 3: decode the file (steps in DecodePreviewAsync).
        using var file = new ImageFile(path);
        var (outcome, _) = await DecodePreviewWithTraceAsync(ctrl, file, maxCost, hint, onAttempt: null, ct);
        return outcome;
    }

    /// <summary>
    /// Loads the full image for the main viewer. One over the GPU's maximum bitmap size is decoded into tiles, or
    /// reported as <see cref="HqOutcomeKind.DeferredOversized"/>.
    /// </summary>
    /// <param name="ctrl">The Win2D resource creator owning the GPU device.</param>
    /// <param name="path">Full path to the image file on disk.</param>
    /// <param name="knownOversized">Skips the attempt to decode into one bitmap.</param>
    /// <param name="allowLarge">Allows tiles; false for a prefetched neighbour, whose oversized image is deferred.</param>
    /// <param name="ct">Cancels the load; the outcome is then <see cref="HqOutcomeKind.Cancelled"/>.</param>
    public static async Task<HqOutcome> LoadHqAsync(
        ICanvasResourceCreatorWithDpi ctrl, string path, bool knownOversized = false,
        bool allowLarge = true, CancellationToken ct = default)
    {
        // Step 1: if the file no longer exists, show the "file not found" screen.
        if (!File.Exists(path))
            return HqOutcome.Loaded(new StaticHqDisplayItem(_indicators.FileNotFound, Origin.ErrorScreen), isOversized: false);

        // Step 2: decode the file (steps in DecodeHqAsync).
        using var file = new ImageFile(path);
        var (outcome, _) = await DecodeHqWithTraceAsync(ctrl, file, knownOversized, allowLarge, onAttempt: null, ct);
        return outcome;
    }

    // --- The same loads without the file and disk-cache checks; tests and profilers call these directly ---

    /// <summary><see cref="LoadPreviewAsync"/> on an open file; also reports each decoder tried and the format it was decoded as.</summary>
    internal static async Task<(PreviewOutcome Outcome, ImageFormat Format)> DecodePreviewWithTraceAsync(
        ICanvasResourceCreatorWithDpi ctrl, ImageFile file, PreviewCost maxCost,
        PreviewHint hint = default, Action<string>? onAttempt = null, CancellationToken ct = default)
    {
        var (trace, hook) = WrapDebugTrace(onAttempt);
        var identity = hint.Identity ?? ImageIdentity.FromPath(file.Path, CodecDiscovery.Support);
        var (outcome, format) = await RunWithFormatRetryAsync(
            new DecodeAttempt(ctrl, file, identity, probe: hint.Probe, headerChecked: hint.Identity.HasValue, onStep: hook, ct: ct),
            attempt => DecodePreviewAsync(attempt, maxCost, attempt.IsRetry ? 0 : hint.StartIndex));

        if (trace != null)
            Logger.Debug("Preview {0} [max={1}]: format={2}, steps={3}, outcome={4}",
                file.Path, maxCost, format, string.Join("->", trace), outcome.Kind);
        return (outcome, format);
    }

    /// <summary><see cref="LoadHqAsync"/> on an open file; also reports each decoder tried and the format it was decoded as.</summary>
    internal static async Task<(HqOutcome Outcome, ImageFormat Format)> DecodeHqWithTraceAsync(
        ICanvasResourceCreatorWithDpi ctrl, ImageFile file, bool knownOversized = false,
        bool allowLarge = true, Action<string>? onAttempt = null, CancellationToken ct = default)
    {
        var (trace, hook) = WrapDebugTrace(onAttempt);
        var identity = ImageIdentity.FromPath(file.Path, CodecDiscovery.Support);
        var (outcome, format) = await RunWithFormatRetryAsync(
            new DecodeAttempt(ctrl, file, identity, onStep: hook, ct: ct),
            attempt => DecodeHqAsync(attempt, knownOversized, allowLarge));

        if (trace != null)
            Logger.Debug("Hq {0}: format={1}, steps={2}, outcome={3}, oversized={4}",
                file.Path, format, string.Join("->", trace), outcome.Kind, outcome.IsOversized);
        return (outcome, format);
    }

    /// <summary>Loads the full image with a plan made by the test, and without the header check.</summary>
    internal static Task<HqOutcome> RunStandardHqWithPlanForTestAsync(
        ICanvasResourceCreatorWithDpi ctrl, ImageFile file, ImageIdentity identity, FormatPlan plan,
        bool allowLarge = false, Action<string>? onAttempt = null, CancellationToken ct = default) =>
        DecodeHqAsync(new DecodeAttempt(ctrl, file, identity, plan, headerChecked: true, onStep: onAttempt, ct: ct),
            knownOversized: false, allowLarge);

    /// <summary>Runs <paramref name="decode"/>, and once more when the header shows a format that needs other decoders.</summary>
    private static async Task<(TOutcome Outcome, ImageFormat Format)> RunWithFormatRetryAsync<TOutcome>(
        DecodeAttempt attempt, Func<DecodeAttempt, Task<TOutcome>> decode)
    {
        // Step 1: decode the file as the format its name says, or the one the light preview pass found.
        var namedFormat = attempt.Identity.Format;
        var outcome = await decode(attempt);
        if (!attempt.MustRetry) return (outcome, namedFormat);

        // Step 2: the header showed a format that needs other decoders: decode it once more, as that.
        var retry = attempt.RetryAsDetectedFormat();
        return (await decode(retry), retry.Identity.Format);
    }

    // --- First photo: embedded preview, else the full image, else a quick preview of an oversized one ---

    /// <summary>One pass of <see cref="LoadFirstPhotoAsync"/>, after the disk cache.</summary>
    private static async Task<FirstLoadOutcome> DecodeFirstPhotoAsync(DecodeAttempt attempt)
    {
        // Step 1: show the preview stored inside the file, if it has one.
        var embedded = await TryEmbeddedPreviewAsync(attempt);
        if (embedded != null) return FirstLoadOutcome.PreviewLoaded(embedded);
        if (attempt.MustRetry) return default; // ignored: RunWithFormatRetryAsync decodes the file again

        // Step 2: learn the size of a HEIC/AVIF, so an oversized one skips the full decode.
        // With open-exit-zoom, HeifEmbeddedOnly did not run, so the size is not known yet.
        if (attempt.Identity.Format is ImageFormat.Heif or ImageFormat.Avif && !attempt.Probe.HasValidSize && attempt.CanTile)
            attempt.Probe = attempt.Probe.WithSize(ImageHeaderProbe.TryProbeHeifSize(attempt.File));

        // Step 3: no preview to show: decode the full image right away.
        var hq = await DecodeStandardHqAsync(attempt);
        if (attempt.MustRetry) return default;
        if (hq.Kind == HqOutcomeKind.Loaded) return FirstLoadOutcome.HqLoaded(hq.Item!);
        if (hq.Kind != HqOutcomeKind.DeferredOversized) return FirstLoadOutcome.Failed(HqFailed());

        // Step 4: too big for one GPU bitmap: show a quick preview if there is one. The caller loads the tiles next.
        var preview = await TryOversizedPreviewAsync(attempt);
        return preview != null
            ? FirstLoadOutcome.PreviewLoaded(preview, isOversized: true)
            : FirstLoadOutcome.DeferToTiledHq();
    }

    /// <summary>The preview stored inside the first photo; null when there is none, or when the pass must stop.</summary>
    private static async Task<PreviewDisplayItem?> TryEmbeddedPreviewAsync(DecodeAttempt attempt)
    {
        foreach (var step in attempt.Plan.FirstOpenEmbedded)
        {
            // Step 1: stop if the header shows a format that needs other decoders.
            if (await attempt.MustRetryBeforeAsync(step.AcceptsAnyFormat, SameFirstOpen)) return null;

            // Step 2: a decoder that is not instant (WicEmbeddedDng) may decode the full image, so read the size first.
            // An oversized image is left to the tiles.
            if (!step.Cost.IsInstant)
            {
                bool headerRead = await attempt.ProbeHeaderForAsync(step);
                if (attempt.IsKnownOversized) return null;
                if (!headerRead && !step.AllowWithoutSizeProbe) continue;
            }

            // Step 3: run the decoder.
            var (item, threw) = await attempt.RunPreviewAsync(step);
            if (item != null) return item;

            // Step 4: if it threw, the extension may be wrong: check the header.
            if (threw) await attempt.FailedOnOtherFormatAsync(SameFirstOpen);
            if (attempt.MustRetry) return null;
        }
        return null;
    }

    /// <summary>
    /// A preview of an oversized first photo, from quick decoders only: a thumbnail stored in the file (e.g. in a
    /// TIFF), or a reduced-size JPEG / JPEG XR decode. Null when there is none.
    /// </summary>
    private static async Task<PreviewDisplayItem?> TryOversizedPreviewAsync(DecodeAttempt attempt)
    {
        foreach (var step in attempt.Plan.Preview)
        {
            // Step 1: keep only the quick decoders that have not run yet.
            if (!step.AllowOversizedFirstOpen) continue;
            if (attempt.Plan.FirstOpenEmbedded.Contains(step)) continue; // TryEmbeddedPreviewAsync ran it

            // Step 2: pass over the ones that are too slow for this size.
            if (!step.Cost.IsInstant)
            {
                if (!await attempt.ProbeHeaderForAsync(step)) continue;
                if (step.Cost.Evaluate(attempt.Probe) == PreviewCost.Skip) continue;
            }

            // Step 3: run the decoder; the first preview wins.
            var (item, _) = await attempt.RunPreviewAsync(step);
            if (item != null) return item;
        }
        return null;
    }

    // --- Preview for the strip and the preview cache ---

    /// <summary>One pass of <see cref="LoadPreviewAsync"/>, after the disk cache.</summary>
    /// <param name="attempt">The pass: its plan, and what is known about the file.</param>
    /// <param name="maxCost">The lane: a decoder that costs more is left to the heavy one.</param>
    /// <param name="startIndex">The decoder to start at; the heavy lane resumes where the light one stopped.</param>
    private static async Task<PreviewOutcome> DecodePreviewAsync(DecodeAttempt attempt, PreviewCost maxCost, int startIndex)
    {
        var steps = attempt.Plan.Preview;
        bool sawSkipped = false;

        for (int i = Math.Clamp(startIndex, 0, steps.Length); i < steps.Length; i++)
        {
            var step = steps[i];

            // Step 1: in the light pass, leave an always-slow decoder (Magick, LibRaw develop) of unknown size to the heavy lane.
            // If it is the first decoder (.exr/.tga), do so without opening the file; else only after step 2's check.
            bool handOver = maxCost == PreviewCost.Light && step.Cost.IsNeverLight && !attempt.Probe.HasValidSize;
            if (handOver && i == 0) return NeedsHeavy(i);
            // Step 2: stop if the header shows a format that needs other decoders.
            if (await attempt.MustRetryBeforeAsync(step.AcceptsAnyFormat, SamePreview)) return default;
            if (handOver) return NeedsHeavy(i);

            // Step 3: read the size and decide: run this decoder now, leave it to the heavy lane, or skip it as too costly.
            if (!step.Cost.IsInstant)
            {
                if (!await attempt.ProbeHeaderForAsync(step))
                {
                    if (await attempt.FailedOnOtherFormatAsync(SamePreview)) return PreviewOutcome.Failed();
                    if (!step.AllowWithoutSizeProbe) continue;
                }

                var cost = attempt.Probe.HasValidSize ? step.Cost.Evaluate(attempt.Probe) : PreviewCost.Heavy;
                if (cost == PreviewCost.Skip)
                {
                    sawSkipped = true;
                    continue;
                }
                if (cost > maxCost) return NeedsHeavy(i);
            }

            // Step 4: run the decoder; the first preview wins. If it threw and the header shows another format, give up:
            // the file is decoded again as that, unless it has the same decoders.
            var (item, threw) = await attempt.RunPreviewAsync(step);
            if (item != null) return PreviewOutcome.Loaded(item);
            if (threw && await attempt.FailedOnOtherFormatAsync(SamePreview)) return PreviewOutcome.Failed();
        }

        // Step 5: too big to preview: the strip gets its picture from the full image, once that is loaded.
        // A decoder is skipped only when the size is known, so there is always a size to pass on.
        if (sawSkipped) return PreviewOutcome.DeferredToHq(attempt.Probe.Size!.Value);

        // Step 6: nothing worked: check for a wrong extension. If it is one, the file is decoded again and this result ignored.
        await attempt.DetectOtherFormatAsync(SamePreview);
        return PreviewOutcome.Failed();

        // The heavy lane resumes at this decoder.
        PreviewOutcome NeedsHeavy(int stepIndex) => PreviewOutcome.NeedsHeavy(
            new PreviewHint(attempt.HeaderChecked ? attempt.Identity : null, attempt.Probe, stepIndex));
    }

    // --- Full image: one GPU bitmap, else tiles ---

    /// <summary>One pass of <see cref="LoadHqAsync"/>; also turns a cancelled decode into an outcome.</summary>
    private static async Task<HqOutcome> DecodeHqAsync(DecodeAttempt attempt, bool knownOversized, bool allowLarge)
    {
        bool oversized = knownOversized;
        try
        {
            // Step 1: decode into one GPU bitmap, unless the image is known to be too big for that.
            if (!oversized)
            {
                var standard = await DecodeStandardHqAsync(attempt);
                if (attempt.MustRetry || standard.Kind != HqOutcomeKind.DeferredOversized) return standard;
                oversized = true;
            }

            // Step 2: too big: decode into tiles, but only for the photo on screen (allowLarge), not for a neighbour.
            return allowLarge ? await DecodeTiledHqAsync(attempt) : HqOutcome.DeferredOversized();
        }
        catch (OperationCanceledException) when (attempt.IsCancelled)
        {
            return HqOutcome.Cancelled(oversized);
        }
    }

    /// <summary>
    /// Decodes into one GPU bitmap, for the first photo and for the viewer.
    /// <see cref="HqOutcomeKind.DeferredOversized"/> when the image needs tiles.
    /// </summary>
    private static async Task<HqOutcome> DecodeStandardHqAsync(DecodeAttempt attempt)
    {
        var steps = attempt.Plan.Hq;
        foreach (var step in steps)
        {
            // Step 1: stop if the header shows a format that needs other decoders.
            if (await attempt.MustRetryBeforeAsync(step.AcceptsAnyFormat, SameHq)) return default;

            // Step 2: stop if the image is oversized. After step 1, so a misnamed file switches first.
            if (attempt.IsKnownOversized) return HqOutcome.DeferredOversized();

            // Step 3: before a fallback, read the size: the last decoder may have failed only because the image is too big.
            if (step.ProbeSizeBeforeFallback && step != steps[0] && await attempt.IsOversizedAsync())
                return HqOutcome.DeferredOversized();

            // Step 4: run the decoder; the first image wins.
            var result = await attempt.RunHqAsync(step);
            if (result.Item != null) return HqOutcome.Loaded(result.Item, isOversized: false);
            if (result.Status == HqStepStatus.Oversized)
                return attempt.CanTile ? HqOutcome.DeferredOversized() : HqOutcome.Failed(HqFailed(), isOversized: false);
        }

        // Step 5: nothing worked: the extension may be wrong; if not, the image may be too big.
        if (!await attempt.DetectOtherFormatAsync(SameHq) && await attempt.IsOversizedAsync())
            return HqOutcome.DeferredOversized();
        return HqOutcome.Failed(HqFailed(), isOversized: false);
    }

    /// <summary>Decodes an image over the GPU's maximum bitmap size into tiles.</summary>
    private static async Task<HqOutcome> DecodeTiledHqAsync(DecodeAttempt attempt)
    {
        foreach (var step in attempt.Plan.Tiled)
        {
            // Step 1: stop if the header shows a format that needs other decoders.
            if (await attempt.MustRetryBeforeAsync(step.AcceptsAnyFormat, SameTiled)) return default;

            // Step 2: run the decoder; the first image wins.
            var result = await attempt.RunHqAsync(step);
            if (result.Item != null) return HqOutcome.Loaded(result.Item, isOversized: true);
        }

        // Step 3: nothing worked: check for a wrong extension. If it is one, the file is decoded again and this result ignored.
        await attempt.DetectOtherFormatAsync(SameTiled);
        return HqOutcome.Failed(HqFailed(), isOversized: true);
    }

    // --- Helpers ---

    // Whether two formats have the same decoders for one kind of load. If so, a wrong extension needs no second pass.

    /// <summary>Same decoders for the strip preview.</summary>
    private static readonly Func<FormatPlan, FormatPlan, bool> SamePreview = (a, b) => a.Preview.SequenceEqual(b.Preview);
    /// <summary>Same decoders for the full image in one bitmap.</summary>
    private static readonly Func<FormatPlan, FormatPlan, bool> SameHq = (a, b) => a.Hq.SequenceEqual(b.Hq);
    /// <summary>Same decoders for tiles.</summary>
    private static readonly Func<FormatPlan, FormatPlan, bool> SameTiled = (a, b) => a.Tiled.SequenceEqual(b.Tiled);
    /// <summary>Same decoders for the first photo: its stored preview and the full image.</summary>
    private static readonly Func<FormatPlan, FormatPlan, bool> SameFirstOpen =
        (a, b) => a.FirstOpenEmbedded.SequenceEqual(b.FirstOpenEmbedded) && SameHq(a, b);

    /// <summary>
    /// Records the decoders tried for the debug log, on top of <paramref name="onAttempt"/>. With debug logging off
    /// there is no trace, and the hook is <paramref name="onAttempt"/> itself.
    /// </summary>
    private static (List<string>? Trace, Action<string>? Hook) WrapDebugTrace(Action<string>? onAttempt)
    {
        if (!Logger.IsDebugEnabled) return (null, onAttempt);
        var trace = new List<string>(4);
        Action<string> hook = onAttempt == null
            ? trace.Add
            : step => { trace.Add(step); onAttempt(step); };
        return (trace, hook);
    }

    /// <summary>The preview in the disk cache, with the photo's full size; null when it is not cached.</summary>
    private static async Task<PreviewDisplayItem?> FromDiskCacheAsync(ICanvasResourceCreatorWithDpi d2dCanvas, string path)
    {
        var (bitmap, width, height) = await DiskCacherWithSqlite.Instance.ReturnFromCache(d2dCanvas, path);
        return bitmap == null ? null : new PreviewDisplayItem(bitmap, Origin.DiskCache, new ImageMetadata(width, height));
    }

    /// <summary>A new item over the shared error-screen bitmap.</summary>
    private static StaticHqDisplayItem HqFailed() => new(_indicators.HqFailed, Origin.ErrorScreen);
}
