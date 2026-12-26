#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Services;
using Microsoft.Graphics.Canvas;
using NLog;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Loads display items for a path. Each load opens one <see cref="ImageFile"/>, runs the decoder chain that
/// <see cref="DecoderChains"/> picks for its format, and only when that fails looks further: at the header
/// (a mislabelled file) and, for the full image, at the size (larger than the GPU can hold).
/// <para>
/// Stateless apart from the shared indicator items, so loads run on any number of thread-pool threads at once.
/// Every item returned carries its creator's lease (see <see cref="DisplayItem"/>), except the shared indicator and
/// error items, which are never freed.
/// </para>
/// </summary>
internal static class ImageReader
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>Provides pre-rendered indicator bitmaps (loading, error, file-not-found) used as fallback display items.</summary>
    private static IndicatorFactory _indicators = null!;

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
    /// Loads the best available display item for the first photo: a fast embedded preview where the format
    /// has one, otherwise the full image. Null defers an oversized image to the tiled HQ load.
    /// </summary>
    public static async Task<DisplayItem?> GetFirstPreviewSpecialHandlingAsync(
        ICanvasResourceCreatorWithDpi d2dCanvas, string path)
    {
        if (!File.Exists(path)) return new StaticHqDisplayItem(_indicators.FileNotFound, Origin.ErrorScreen);
        // Open-exit-zoom skips the cached preview so the zoom plays on the full image. A PDF's full image has no
        // pixels of its own (its renderer shows the preview until its first render lands), so a cached PDF preview
        // is shown first either way.
        var useDiskCache = !AppConfig.Settings.OpenExitZoom ||
                           ImageFormats.FromExtension(Path.GetExtension(path)) == ImageFormat.Pdf;
        if (useDiskCache && await FromDiskCache(d2dCanvas, path) is { } cached) return cached;

        using var file = new ImageFile(path);
        if (await Decode(d2dCanvas, file, Purpose.FirstPreview) is { } item) return item;

        // The single-bitmap path cannot upload oversized images. Only show a fast preview before tiled HQ
        // (embedded thumbnail, or <=300 MP JPEG/JXR 1/8 IDCT); full-decode resizes would repeat tiled HQ's work.
        if (await IsOversized(d2dCanvas, file))
        {
            bool instantOnly = !(file.Format == ImageFormat.Jpeg || ImageFormats.IsJpegXr(file.Extension));
            var maxCost = instantOnly ? PreviewCost.Light : PreviewCost.Heavy;
            var preview = await DecodePreview(d2dCanvas, file, maxCost, instantOnly: instantOnly);
            return preview.Kind == PreviewOutcomeKind.Loaded ? preview.Item : null;
        }
        return HqFailed();
    }

    /// <summary>
    /// Loads a low-resolution preview for the thumbnail strip or preview cache: disk cache, else embedded preview,
    /// else a size-classified resized decode up to <paramref name="maxCost"/>.
    /// </summary>
    /// <param name="maxCost">
    /// <see cref="PreviewCost.Light"/> for full-parallelism background loading; <see cref="PreviewCost.Heavy"/>
    /// for the throttled follow-up lane (resumes at <see cref="PreviewHint.StartIndex"/>). Super-large files return
    /// <see cref="PreviewOutcomeKind.DeferredToHq"/> instead of resizing.
    /// </param>
    /// <param name="hint">Header metadata and resume index probed during the light pass.</param>
    public static async Task<PreviewOutcome> GetPreview(ICanvasResourceCreatorWithDpi d2dCanvas, string path,
        PreviewCost maxCost, PreviewHint hint = default, CancellationToken ct = default)
    {
        if (!File.Exists(path))
            return PreviewOutcome.Loaded(new PreviewDisplayItem(_indicators.FileNotFound, Origin.ErrorScreen));
        if (await FromDiskCache(d2dCanvas, path) is { } cached)
            return PreviewOutcome.Loaded(cached);

        using var file = new ImageFile(path, hint);
        return await DecodePreview(d2dCanvas, file, maxCost, startIndex: hint.StartIndex, ct: ct);
    }

    /// <summary>The error preview shown when no decoder could make a preview (shared bitmap, never freed).</summary>
    public static PreviewDisplayItem GetPreviewFailedIndicator() =>
        new(_indicators.PreviewFailed, Origin.ErrorScreen);

    /// <summary>
    /// Loads the full high-quality image for display in the main viewer. Images over the GPU's maximum bitmap
    /// size fail every normal decoder, so they fall through to <see cref="LargeImageReader"/> as the last step.
    /// </summary>
    public static async Task<(HqDisplayItem? Item, bool Oversized)> GetHqImage(ICanvasResourceCreatorWithDpi d2dCanvas,
        string path, bool knownOversized = false, bool allowLarge = true, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return (new StaticHqDisplayItem(_indicators.FileNotFound, Origin.ErrorScreen), false);

        using var file = new ImageFile(path);
        if (!knownOversized)
        {
            try
            {
                if (await Decode(d2dCanvas, file, Purpose.Hq, ct: ct) is HqDisplayItem hq) return (hq, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (null, false);
            }
            // Preview metadata can't always tell up front (missing, or cached by an older build), so a failure
            // may mean "too big". The size probe keeps a genuinely broken file on the error path.
            if (!await IsOversized(d2dCanvas, file)) return (HqFailed(), false);
        }

        if (!allowLarge) return (null, true);
        try
        {
            if (await Decode(d2dCanvas, file, Purpose.Large, ct: ct) is HqDisplayItem large) return (large, true);
        }
        catch (OperationCanceledException)
        {
            return (null, true);
        }

        // No decoder could read it at any size: show the normal error screen.
        return (HqFailed(), true);
    }

    // Shared placeholders; reset by Initialize. Made on first use, never freed.
    private static DisplayItem? _loadingIndicator;
    private static DisplayItem? _deferredPreviewIndicator;

    /// <summary>
    /// The placeholder shown while nothing of a photo is loaded yet: one shared item (never freed, needs no lease),
    /// so it can be told apart by reference.
    /// </summary>
    public static DisplayItem GetLoadingIndicator() =>
        _loadingIndicator ??= new PreviewDisplayItem(_indicators.Loading, Origin.ErrorScreen);

    /// <summary>The calm icon tile shown in the thumbnail strip when a super-large image's preview is deferred to HQ.</summary>
    public static DisplayItem GetDeferredPreviewIndicator() =>
        _deferredPreviewIndicator ??= new PreviewDisplayItem(_indicators.DeferredPreview, Origin.ErrorScreen);

    /// <summary>
    /// Runs the non-preview decoder chain (<see cref="Purpose.FirstPreview"/>, <see cref="Purpose.Hq"/>, or
    /// <see cref="Purpose.Large"/>); null when every decoder failed. Corrects mislabelled files from the header.
    /// </summary>
    internal static async Task<DisplayItem?> Decode(ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        Purpose purpose, Action<DecodeStep>? onAttempt = null, CancellationToken ct = default)
    {
        if (purpose == Purpose.Preview)
        {
            var preview = await DecodePreview(ctrl, file, PreviewCost.Heavy, onAttempt: onAttempt, ct: ct);
            return preview.Item;
        }

        var format = file.Format;
        var chain = ChainFor(file, purpose);
        bool fullImage = purpose is Purpose.Hq or Purpose.FirstPreview;
        if (await RunChain(ctrl, file, chain, onAttempt, fullImage, ct) is { } item) return item;
        if (fullImage && file.Oversized == true) return null; // no full-image decoder can read it
        await file.CorrectFormatFromHeaderAsync(); // a no-op when RunChain already checked
        if (file.Format == format) return null;

        // Content whose format gets the same chain (e.g. JPEG data in a .mpo) would only fail the same way.
        var corrected = ChainFor(file, purpose);
        return corrected.SequenceEqual(chain) ? null : await RunChain(ctrl, file, corrected, onAttempt, fullImage, ct);
    }

    /// <summary>
    /// Runs the <see cref="Purpose.Preview"/> chain with per-step <see cref="PreviewPolicy"/> classification and
    /// lazy header format correction. Exposed internally for tests.
    /// </summary>
    internal static async Task<PreviewOutcome> DecodePreview(ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        PreviewCost maxCost, int startIndex = 0, bool instantOnly = false,
        Action<DecodeStep>? onAttempt = null, CancellationToken ct = default)
    {
        var format = file.Format;
        var chain = ChainFor(file, Purpose.Preview);
        var pass = await RunPreviewChain(ctrl, file, chain, maxCost, startIndex, instantOnly, onAttempt, ct);
        if (pass.LoadedItem != null) return PreviewOutcome.Loaded(pass.LoadedItem);

        if (pass.SwitchedFormat || (!pass.SawHeavy && !pass.SawSkipped))
        {
            await file.CorrectFormatFromHeaderAsync();
            if (file.Format != format)
            {
                var corrected = ChainFor(file, Purpose.Preview);
                if (!corrected.SequenceEqual(chain))
                {
                    // Switched to the real format: run from the start of the corrected chain.
                    pass = await RunPreviewChain(ctrl, file, corrected, maxCost, startIndex: 0, instantOnly,
                        onAttempt, ct);
                    if (pass.LoadedItem != null) return PreviewOutcome.Loaded(pass.LoadedItem);
                }
            }
        }

        if (pass.SawHeavy) return PreviewOutcome.NeedsHeavy(file.ToPreviewHint(pass.FirstHeavyIndex));
        if (pass.SawSkipped && file.Size is { IsValid: true } size) return PreviewOutcome.DeferredToHq(size);
        return PreviewOutcome.Failed();
    }

    private readonly record struct PreviewPassResult(
        PreviewDisplayItem? LoadedItem = null,
        bool SawHeavy = false,
        int FirstHeavyIndex = 0,
        bool SawSkipped = false,
        bool SwitchedFormat = false);

    private static async Task<PreviewPassResult> RunPreviewChain(ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        List<DecodeStep> chain, PreviewCost maxCost, int startIndex, bool instantOnly,
        Action<DecodeStep>? onAttempt, CancellationToken ct)
    {
        bool sawHeavy = false;
        int firstHeavyIndex = 0;
        bool sawSkipped = false;

        for (int i = Math.Max(0, startIndex); i < chain.Count; i++)
        {
            var step = chain[i];
            // ImageMagick would show a misnamed AVIF, GIF or APNG as a still (#252): let DecodePreview switch first.
            if (step == DecodeStep.MagickResized && i > 0 && await file.CorrectFormatFromHeaderAsync())
                return new PreviewPassResult(SwitchedFormat: true);

            bool isInstant = PreviewPolicy.IsInstantStep(step, file.Format, file.Extension);
            if (instantOnly && !isInstant) continue;

            if (isInstant)
            {
                var (item, failed) = await TryRunPreviewStep(step, ctrl, file, onAttempt, ct);
                if (item != null) return new PreviewPassResult(LoadedItem: item);
                // A container read failure on an instant step (e.g. PNG renamed .heic) switches format immediately.
                if (failed && file.Size == null && await file.CorrectFormatFromHeaderAsync())
                    return new PreviewPassResult(SwitchedFormat: true);
                continue;
            }

            // Never-light steps (Magick, LibRaw develop) hand off to Heavy without probing in the Light pass,
            // unless the image size is already known (then Classify can Skip oversized fallbacks immediately).
            if (maxCost == PreviewCost.Light && file.Size == null && PreviewPolicy.IsNeverLight(step))
            {
                sawHeavy = true;
                firstHeavyIndex = i;
                break;
            }

            if (!await EnsureHeaderForStepAsync(step, file))
            {
                if (file.Size == null && await file.CorrectFormatFromHeaderAsync())
                    return new PreviewPassResult(SwitchedFormat: true);
                // LibRawDeveloped is already half-size and cancellable: allow it in Heavy when no header probe exists.
                if (step != DecodeStep.LibRawDeveloped) continue;
            }

            var cost = file.Size is { IsValid: true } size
                ? PreviewPolicy.Classify(step, file.Format, file.Extension, size, file.DdsHeader)
                : PreviewCost.Heavy;

            if (cost == PreviewCost.Skip)
            {
                sawSkipped = true;
                continue;
            }
            if (cost > maxCost)
            {
                sawHeavy = true;
                firstHeavyIndex = i;
                break;
            }

            var (decoded, _) = await TryRunPreviewStep(step, ctrl, file, onAttempt, ct);
            if (decoded != null) return new PreviewPassResult(LoadedItem: decoded);
        }

        return new PreviewPassResult(SawHeavy: sawHeavy, FirstHeavyIndex: firstHeavyIndex, SawSkipped: sawSkipped);
    }

    private static async Task<(PreviewDisplayItem? Item, bool Failed)> TryRunPreviewStep(DecodeStep step,
        ICanvasResourceCreatorWithDpi ctrl, ImageFile file, Action<DecodeStep>? onAttempt, CancellationToken ct)
    {
        onAttempt?.Invoke(step);
        try
        {
            return (await Run(step, ctrl, file, ct) as PreviewDisplayItem, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Logger.Error(ex, "{0} failed for {1}", step, file.Path);
            return (null, true);
        }
    }

    /// <summary>
    /// Ensures <see cref="ImageFile.Size"/> (and <see cref="ImageFile.DdsHeader"/> for DDS) is populated using the
    /// step's own lightweight header reader. Returns false when the codec cannot parse the file's header.
    /// </summary>
    private static async Task<bool> EnsureHeaderForStepAsync(DecodeStep step, ImageFile file)
    {
        if (step == DecodeStep.DdsResized)
            return await file.TryProbeDdsHeaderAsync() != null;

        if (file.Size is { IsValid: true }) return true;

        switch (step)
        {
            case DecodeStep.WicResized or DecodeStep.WicEmbedded or DecodeStep.MagicScalerResized:
                try
                {
                    await file.GetWicDecoderAsync();
                    return file.Size is { IsValid: true };
                }
                catch (Exception)
                {
                    return false;
                }

            case DecodeStep.MagickResized:
                return LargeImageReader.TryProbeMagickSize(file) is { IsValid: true };

            case DecodeStep.JxlResized:
                return LargeImageReader.TryProbeJxlSize(file) != null;

            case DecodeStep.HeifResized:
                // Only reached without a cached size if HeifEmbeddedOnly was skipped; probe header without decoding.
                try
                {
                    using var ignored = NativeHeifWrapper.DecodeThumbnail(file.ReleaseForPathReader(),
                        embeddedOnly: true, out int pw, out int ph);
                    file.RecordSize(pw, ph);
                    return file.Size is { IsValid: true };
                }
                catch (Exception)
                {
                    return false;
                }

            default:
                return false;
        }
    }

    /// <summary>The decoder chain for the file's current format, with the user's settings.</summary>
    private static List<DecodeStep> ChainFor(ImageFile file, Purpose purpose) =>
        DecoderChains.For(file.Format, file.Extension, purpose,
            new ReadOptions(AppConfig.Settings.OpenExitZoom, AppConfig.Settings.RawDecoderOrder),
            CodecDiscovery.Support);

    /// <summary>
    /// Tries each step in order and returns the first item decoded, or null when all failed. A step that throws
    /// is logged and skipped; cancellation through <paramref name="ct"/> is not swallowed.
    /// </summary>
    private static async Task<DisplayItem?> RunChain(ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        List<DecodeStep> chain, Action<DecodeStep>? onAttempt, bool stopWhenOversized, CancellationToken ct)
    {
        foreach (var step in chain)
        {
            if (stopWhenOversized && step == DecodeStep.WicHq &&
                (file.Format is ImageFormat.Jpeg or ImageFormat.Bmp || ImageFormats.IsJpegXr(file.Extension)) &&
                await IsOversizedBeforeWic(ctrl, file))
                return null;
            // ImageMagick would show a misnamed AVIF, GIF or APNG as a still (#252): let Decode switch chains first.
            if (step == DecodeStep.MagickHq && step != chain[0]
                && await file.CorrectFormatFromHeaderAsync()) return null;
            onAttempt?.Invoke(step);
            try
            {
                if (await Run(step, ctrl, file, ct) is { } item) return item;
            }
            // A reader's own cancellation, not ct's, is a failure: the next step tries.
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Logger.Error(ex, "{0} failed for {1}", step, file.Path);
            }
            if (stopWhenOversized && await IsOversized(ctrl, file)) return null;
        }
        return null;
    }

    /// <summary>
    /// Runs one reader: null for a routine miss (e.g. no embedded thumbnail), throws on failure; only
    /// <see cref="RunChain"/> / <see cref="RunPreviewChain"/> catches and logs. An arm whose reader opens the file
    /// by path passes <see cref="ImageFile.ReleaseForPathReader"/>, never <c>file.Path</c> (ReleaseForPathReaderTests checks it).
    /// </summary>
    internal static async Task<DisplayItem?> Run(DecodeStep step, ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        CancellationToken ct = default) =>
        step switch
        {
            DecodeStep.HeifEmbeddedOnly => RunHeifEmbedded(ctrl, file.ReleaseForPathReader(), file, embeddedOnly: true),
            DecodeStep.HeifResized => RunHeifEmbedded(ctrl, file.ReleaseForPathReader(), file, embeddedOnly: false),
            DecodeStep.HeifHq => await NativeHeifReader.GetHq(ctrl, file),
            DecodeStep.AvifHq => await NativeAvifReader.GetHq(ctrl, file),
            DecodeStep.DdsHq => NativeDdsReader.GetHq(ctrl, file.ReleaseForPathReader()),
            DecodeStep.DdsResized => NativeDdsReader.GetResized(ctrl, file.ReleaseForPathReader()),
            DecodeStep.JxlHq => NativeJxlReader.GetHq(ctrl, file, ct),
            DecodeStep.JxlResized => NativeJxlReader.GetResized(ctrl, file, ct),
            DecodeStep.WicEmbedded => await WicReader.GetEmbedded(ctrl, file),
            DecodeStep.WicResized => await WicReader.GetResized(ctrl, file),
            DecodeStep.WicHq => await WicReader.GetHq(ctrl, file),
            DecodeStep.WicRawHq => await WicReader.GetHq(ctrl, file, isRaw: true),
            DecodeStep.MagickHq => MagickNetWrap.GetHq(ctrl, file.ReleaseForPathReader()),
            DecodeStep.MagickResized => await MagickNetWrap.GetResized(ctrl, file.ReleaseForPathReader()),
            DecodeStep.MagicScalerResized => await MagicScalerWrap.GetResized(ctrl, file),
            DecodeStep.PsdEmbedded => await PsdReader.GetEmbedded(ctrl, file.ReleaseForPathReader()),
            DecodeStep.SvgHq => await SvgReader.GetHq(ctrl, file.ReleaseForPathReader()),
            DecodeStep.SvgResized => await SvgReader.GetResized(ctrl, file.ReleaseForPathReader()),
            DecodeStep.PdfHq => await PdfReader.GetHq(ctrl, file.ReleaseForPathReader()),
            DecodeStep.PdfResized => await PdfReader.GetResized(ctrl, file.ReleaseForPathReader()),
            DecodeStep.Gif => await GifReader.GetHq(ctrl, file),
            DecodeStep.Webp => await WebpReader.GetHq(ctrl, file),
            DecodeStep.Png => await PngReader.GetHq(ctrl, file),
            DecodeStep.Tiff => await TiffReader.GetHq(ctrl, file),
            DecodeStep.IcoHq => await IcoReader.GetHq(ctrl, file),
            DecodeStep.IcoPreview => await IcoReader.GetPreview(ctrl, file),
            DecodeStep.Rawler => RawlerWrapper.GetHq(ctrl, file.ReleaseForPathReader()),
            DecodeStep.LibRawEmbedded => await NativeRawReader.GetEmbedded(ctrl, file.ReleaseForPathReader()),
            DecodeStep.LibRawDeveloped => NativeRawReader.GetDeveloped(ctrl, file.ReleaseForPathReader(), ct),
            DecodeStep.LibRawHq => await NativeRawReader.GetHq(ctrl, file.ReleaseForPathReader(), ct),
            DecodeStep.LargeHeif => LargeImageReader.DecodeHeif(ctrl, file.ReleaseForPathReader(), ct),
            DecodeStep.LargeJxl => LargeImageReader.DecodeJxl(ctrl, file, ct),
            DecodeStep.LargeWic => await LargeImageReader.DecodeWic(ctrl, file, ct),
            DecodeStep.LargeMagick => LargeImageReader.DecodeMagick(ctrl, file.ReleaseForPathReader(), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(step), step, null)
        };

    private static PreviewDisplayItem? RunHeifEmbedded(ICanvasResourceCreatorWithDpi ctrl, string path, ImageFile file,
        bool embeddedOnly)
    {
        var item = NativeHeifReader.GetEmbedded(ctrl, path, out var primarySize, embeddedOnly);
        file.RecordSize(primarySize);
        return item;
    }

    /// <summary>The file's cached preview, or null on a cache miss.</summary>
    private static async Task<PreviewDisplayItem?> FromDiskCache(ICanvasResourceCreatorWithDpi d2dCanvas, string path)
    {
        var (bitmap, width, height) = await DiskCacherWithSqlite.Instance.ReturnFromCache(d2dCanvas, path);
        return bitmap == null ? null : new PreviewDisplayItem(bitmap, Origin.DiskCache, new ImageMetadata(width, height));
    }

    /// <summary>
    /// Whether the dimensions exceed the GPU's maximum bitmap size and the file has a tiled reader.
    /// </summary>
    private static async Task<bool> IsOversized(ICanvasResourceCreatorWithDpi d2dCanvas, ImageFile file) =>
        file.Oversized ??= ChainFor(file, Purpose.Large).Count > 0 &&
                           await LargeImageReader.IsOversizedAsync(file, d2dCanvas.Device.MaximumBitmapSizeInPixels);

    // WIC-only preflight before WicHq so non-WIC misnamed files don't pay for a Magick ping.
    private static async Task<bool> IsOversizedBeforeWic(ICanvasResourceCreatorWithDpi d2dCanvas, ImageFile file)
    {
        if (file.Oversized is { } known) return known;
        if (ChainFor(file, Purpose.Large).Count == 0)
        {
            file.Oversized = false;
            return false;
        }
        if (await LargeImageReader.TryWicIsOversizedAsync(file, d2dCanvas.Device.MaximumBitmapSizeInPixels) is not { } oversized)
            return false;
        file.Oversized = oversized;
        return oversized;
    }

    /// <summary>The error screen shown when no decoder could read the image.</summary>
    private static StaticHqDisplayItem HqFailed() => new(_indicators.HqFailed, Origin.ErrorScreen);

    /// <summary>The "invalid file" error screen, as an HQ item (shared bitmap, never freed).</summary>
    public static HqDisplayItem GetHqFailedIndicator() => HqFailed();
}
