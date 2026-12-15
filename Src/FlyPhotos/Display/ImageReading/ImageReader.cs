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
        // is shown first either way. With no cached one, the chain goes straight to the HQ: a PDF preview would
        // cost a full page render, the same as the renderer's own first render.
        var useDiskCache = !AppConfig.Settings.OpenExitZoom ||
                           ImageFormats.FromExtension(Path.GetExtension(path)) == ImageFormat.Pdf;
        if (useDiskCache && await FromDiskCache(d2dCanvas, path) is { } cached) return cached;

        using var file = new ImageFile(path);
        if (await Decode(d2dCanvas, file, Purpose.FirstPreview) is { } item) return item;

        // The single-bitmap path cannot upload oversized images. Prefer a cheap preview before tiled HQ.
        if (await IsOversized(d2dCanvas, file))
        {
            // Resizing an oversized TIFF can take a full decode. Let the tiled HQ be its first decode.
            if (file.Format == ImageFormat.Tiff)
                return await Decode(d2dCanvas, file, Purpose.PreviewLight);
            // A resized PNG or BMP repeats the full decode that the tiled reader has to do next.
            if (file.Format is ImageFormat.Png or ImageFormat.Bmp)
                return null;
            if (await Decode(d2dCanvas, file, Purpose.Preview) is { } preview)
                return preview;
        }
        return HqFailed();
    }

    private static bool IsJpegXr(string extension) =>
        extension.Equals(".jxr", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".wdp", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".hdp", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Loads a low-resolution preview of an image suitable for the thumbnail ribbon or preview: the disk
    /// cache, else an embedded preview (EXIF thumbnail, embedded JPEG), else a resized decode.
    /// </summary>
    /// <param name="purpose">
    /// <see cref="Purpose.Preview"/>: the whole chain. Background loading splits it in two passes:
    /// <see cref="Purpose.PreviewLight"/>, then <see cref="Purpose.PreviewHeavy"/> where few run at once.
    /// </param>
    /// <returns>
    /// The preview, or the error screen when nothing could read the file. Null only for the light pass when
    /// it found nothing but heavy steps remain: the caller runs the heavy pass next.
    /// </returns>
    public static async Task<PreviewDisplayItem?> GetPreview(ICanvasResourceCreatorWithDpi d2dCanvas, string path,
        Purpose purpose = Purpose.Preview, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return new PreviewDisplayItem(_indicators.FileNotFound, Origin.ErrorScreen);
        if (await FromDiskCache(d2dCanvas, path) is { } cached) return cached;

        using var file = new ImageFile(path);
        if (await Decode(d2dCanvas, file, purpose, ct: ct) is PreviewDisplayItem item) return item;

        // Asked after Decode, so a mislabelled file is judged by the format its header showed.
        if (purpose == Purpose.PreviewLight && ChainFor(file, Purpose.PreviewHeavy).Count > 0) return null;
        return GetPreviewFailedIndicator();
    }

    /// <summary>The error preview shown when no decoder could make a preview (shared bitmap, never freed).</summary>
    public static PreviewDisplayItem GetPreviewFailedIndicator() =>
        new(_indicators.PreviewFailed, Origin.ErrorScreen);

    /// <summary>
    /// Loads the full high-quality image for display in the main viewer. Images over the GPU's maximum bitmap
    /// size fail every normal decoder, so they fall through to <see cref="LargeImageReader"/> as the last step.
    /// </summary>
    /// <param name="knownOversized">
    /// The caller already knows the image is too big (preview metadata, or an earlier call's
    /// <c>Oversized</c>), so the doomed normal decode is skipped.
    /// </param>
    /// <param name="allowLarge">
    /// False when prefetching a neighbour: an oversized image's tiles could take gigabytes, so it is not
    /// decoded yet.
    /// </param>
    /// <param name="ct">Cancels a large decode or a RAW develop (the user moved on). Other decodes don't observe it.</param>
    /// <returns>
    /// <c>Item</c>: the image, or the error screen when nothing could read it; null when an oversized image
    /// was not allowed here or its decode was cancelled, so the caller retries later. <c>Oversized</c>: the
    /// image is too big for a single GPU bitmap; pass it back as <paramref name="knownOversized"/>.
    /// </returns>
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

    // The shared placeholder; reset by Initialize. Made on first use, like the bitmap behind it. A race may make two;
    // both are shared and never freed.
    private static DisplayItem? _loadingIndicator;

    /// <summary>
    /// The placeholder shown while nothing of a photo is loaded yet: one shared item (never freed, needs no lease),
    /// so it can be told apart by reference.
    /// </summary>
    public static DisplayItem GetLoadingIndicator() =>
        _loadingIndicator ??= new PreviewDisplayItem(_indicators.Loading, Origin.ErrorScreen);

    /// <summary>
    /// Runs the decoder chain for the file's format; null when every decoder failed. Only then, or before a fallback
    /// ImageMagick step, is the header read: a file whose content doesn't match its extension is decoded once more
    /// as what it really is.
    /// </summary>
    /// <param name="onAttempt">Called before each reader runs (the profiler counts and names them).</param>
    /// <param name="ct">Cancels a large decode or a RAW develop; surfaces as OperationCanceledException.</param>
    internal static async Task<DisplayItem?> Decode(ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        Purpose purpose, Action<DecodeStep>? onAttempt = null, CancellationToken ct = default)
    {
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

    /// <summary>The decoder chain for the file's current format, with the user's settings.</summary>
    private static List<DecodeStep> ChainFor(ImageFile file, Purpose purpose) =>
        DecoderChains.For(file.Format, file.Extension, purpose,
            new ReadOptions(AppConfig.Settings.OpenExitZoom, AppConfig.Settings.RawDecoderOrder),
            CodecDiscovery.Support);

    /// <summary>
    /// Tries each step in order and returns the first item decoded, or null when all failed. A step that throws
    /// is logged and skipped; cancellation through <paramref name="ct"/> is not swallowed.
    /// </summary>
    /// <param name="stopWhenOversized">
    /// Full-image chains: stop for images over the GPU's maximum bitmap size. Check after a step fails, or
    /// before WIC for formats that can otherwise spend seconds decoding a bitmap the GPU can't upload.
    /// </param>
    private static async Task<DisplayItem?> RunChain(ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        List<DecodeStep> chain, Action<DecodeStep>? onAttempt, bool stopWhenOversized, CancellationToken ct)
    {
        foreach (var step in chain)
        {
            if (stopWhenOversized && step == DecodeStep.WicHq &&
                (file.Format is ImageFormat.Jpeg or ImageFormat.Bmp || IsJpegXr(file.Extension)) &&
                await IsOversizedBeforeWic(ctrl, file))
                return null;
            // ImageMagick would show a misnamed AVIF, GIF or APNG as a still (#252): let Decode switch chains first.
            if (step is DecodeStep.MagickHq or DecodeStep.MagickResized && step != chain[0]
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
    /// <see cref="RunChain"/> catches and logs. An arm whose reader opens the file by path passes
    /// <see cref="ImageFile.ReleaseForPathReader"/>, never <c>file.Path</c> (ReleaseForPathReaderTests checks it).
    /// </summary>
    internal static async Task<DisplayItem?> Run(DecodeStep step, ICanvasResourceCreatorWithDpi ctrl, ImageFile file,
        CancellationToken ct = default) =>
        step switch
        {
            DecodeStep.HeifEmbeddedOnly => NativeHeifReader.GetEmbedded(ctrl, file.ReleaseForPathReader(), embeddedOnly: true),
            DecodeStep.HeifResized => NativeHeifReader.GetEmbedded(ctrl, file.ReleaseForPathReader()),
            DecodeStep.HeifHq => await NativeHeifReader.GetHq(ctrl, file),
            DecodeStep.AvifHq => await NativeAvifReader.GetHq(ctrl, file),
            DecodeStep.DdsHq => NativeDdsReader.GetHq(ctrl, file.ReleaseForPathReader()),
            DecodeStep.DdsResized => NativeDdsReader.GetResized(ctrl, file.ReleaseForPathReader()),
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
            DecodeStep.LargeWic => await LargeImageReader.DecodeWic(ctrl, file, ct),
            DecodeStep.LargeMagick => LargeImageReader.DecodeMagick(ctrl, file.ReleaseForPathReader(), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(step), step, null)
        };

    /// <summary>The file's cached preview, or null on a cache miss.</summary>
    private static async Task<PreviewDisplayItem?> FromDiskCache(ICanvasResourceCreatorWithDpi d2dCanvas, string path)
    {
        var (bitmap, width, height) = await DiskCacherWithSqlite.Instance.ReturnFromCache(d2dCanvas, path);
        return bitmap == null ? null : new PreviewDisplayItem(bitmap, Origin.DiskCache, new ImageMetadata(width, height));
    }

    /// <summary>
    /// Whether the dimensions exceed the GPU's maximum bitmap size and the file has a tiled reader.
    /// </summary>
    /// <remarks>
    /// Never true for a format with no tiled decoder (DDS caps its decode at the GPU limit, PDF has no pixel
    /// size): "too big" couldn't change what happens, and the probe would run WIC and ImageMagick on a format
    /// they don't read.
    /// </remarks>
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
