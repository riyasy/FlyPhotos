#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Display.ImageReading;

/// <summary>Outcome of one preview decoder step.</summary>
internal enum PreviewStepStatus
{
    /// <summary>The decoder made a preview.</summary>
    Decoded,
    /// <summary>The file has no preview this decoder can use; the next one is tried.</summary>
    NoThumbnail
}

/// <summary>Result of running one preview decoder step, carrying any header dimensions learned along the way.</summary>
/// <param name="Status">Whether there is a preview.</param>
/// <param name="Item">The preview; null without one.</param>
/// <param name="DiscoveredSize">The full image's size, when the decoder learned it without finding a preview.</param>
internal readonly record struct PreviewStepResult(
    PreviewStepStatus Status,
    PreviewDisplayItem? Item = null,
    ImageSize? DiscoveredSize = null)
{
    /// <summary>The decoder made a preview.</summary>
    public static PreviewStepResult Decoded(PreviewDisplayItem item) => new(PreviewStepStatus.Decoded, Item: item);
    /// <summary>No preview; passes on the full image's size if it was learned.</summary>
    public static PreviewStepResult NoThumbnail(ImageSize? discoveredSize = null) =>
        new(PreviewStepStatus.NoThumbnail, DiscoveredSize: discoveredSize);
}

/// <summary>Outcome of one HQ decoder step.</summary>
internal enum HqStepStatus
{
    /// <summary>The decoder made the image.</summary>
    Decoded,
    /// <summary>The decoder could not read the file; the next one is tried.</summary>
    NotHandled,
    /// <summary>The image is over the GPU's maximum bitmap size and needs tiles.</summary>
    Oversized
}

/// <summary>Result of running one HQ decoder step; separates GPU-oversized images from format misses.</summary>
/// <param name="Status">How the decoder ended.</param>
/// <param name="Item">The image; null unless decoded.</param>
/// <param name="OversizedSize">The image's size, when it is oversized.</param>
internal readonly record struct HqStepResult(
    HqStepStatus Status,
    HqDisplayItem? Item = null,
    ImageSize? OversizedSize = null)
{
    /// <summary>The decoder made the image.</summary>
    public static HqStepResult Decoded(HqDisplayItem item) => new(HqStepStatus.Decoded, Item: item);
    /// <summary>The decoder could not read the file.</summary>
    public static HqStepResult NotHandled() => new(HqStepStatus.NotHandled);
    /// <summary>The image needs tiles.</summary>
    public static HqStepResult Oversized(ImageSize size) => new(HqStepStatus.Oversized, OversizedSize: size);
}

/// <summary>Self-describing preview decoder: carries its cost rule, header probe, format flags, and execution delegate.</summary>
internal sealed class PreviewDecoder
{
    /// <summary>The name in logs, traces and profiler runs; two variants of one decoder may share it.</summary>
    public required string Name { get; init; }

    /// <summary>How expensive a run is for a given image size.</summary>
    public required PreviewCostRule Cost { get; init; }

    /// <summary>Which header probe reads the size <see cref="Cost"/> needs; null when there is none.</summary>
    public ProbeKind? HeaderProbe { get; init; }

    /// <summary>Can also read other formats, which would hide a wrong extension: the header is checked first.</summary>
    public bool AcceptsAnyFormat { get; init; }

    /// <summary>Runs even when the size can't be read; other decoders that need the size are passed over.</summary>
    public bool AllowWithoutSizeProbe { get; init; }

    /// <summary>Quick enough to preview an oversized first photo before its tiles are decoded.</summary>
    public bool AllowOversizedFirstOpen { get; init; }

    /// <summary>Makes the preview. A decoder that throws has failed, and the next one is tried.</summary>
    public required Func<ICanvasResourceCreatorWithDpi, ImageFile, CancellationToken, Task<PreviewStepResult>> Execute { get; init; }

    /// <summary>The name, for the debugger and test messages.</summary>
    public override string ToString() => Name;

    /// <summary>Helper for path-based readers: releases ImageFile's handle and bytes before opening by path.</summary>
    public static Func<ICanvasResourceCreatorWithDpi, ImageFile, CancellationToken, Task<PreviewStepResult>> FromPath(
        Func<ICanvasResourceCreatorWithDpi, string, CancellationToken, Task<PreviewStepResult>> reader) =>
        (ctrl, file, ct) => reader(ctrl, file.ReleaseForPathReader(), ct);
}

/// <summary>Self-describing HQ decoder (standard or tiled): carries its format flags and execution delegate.</summary>
internal sealed class HqDecoder
{
    /// <summary>The name in logs, traces and profiler runs.</summary>
    public required string Name { get; init; }

    /// <summary>Can also read other formats, which would hide a wrong extension: the header is checked first.</summary>
    public bool AcceptsAnyFormat { get; init; }

    /// <summary>
    /// When it is not the first decoder, read the size before it runs: the one before may have failed only because the
    /// image is oversized.
    /// </summary>
    public bool ProbeSizeBeforeFallback { get; init; }

    /// <summary>Makes the full image. A decoder that throws has failed, and the next one is tried.</summary>
    public required Func<ICanvasResourceCreatorWithDpi, ImageFile, CancellationToken, Task<HqStepResult>> Execute { get; init; }

    /// <summary>The name, for the debugger and test messages.</summary>
    public override string ToString() => Name;

    /// <summary>Helper for path-based readers: releases ImageFile's handle and bytes before opening by path.</summary>
    public static Func<ICanvasResourceCreatorWithDpi, ImageFile, CancellationToken, Task<HqStepResult>> FromPath(
        Func<ICanvasResourceCreatorWithDpi, string, CancellationToken, Task<HqStepResult>> reader) =>
        (ctrl, file, ct) => reader(ctrl, file.ReleaseForPathReader(), ct);
}

/// <summary>
/// Static AOT-friendly catalog of all preview, standard HQ, and tiled HQ decoders.
/// Every path-based reader goes through <c>FromPath</c> (checked by ReleaseForPathReaderTests).
/// </summary>
internal static class Decoders
{
    // --- Preview decoders ---

    /// <summary>The thumbnail stored in a HEIF / AVIF; without one, only learns the size.</summary>
    public static readonly PreviewDecoder HeifEmbeddedOnly = new()
    {
        Name = "HeifEmbeddedOnly",
        Cost = PreviewCostRule.Instant,
        AllowOversizedFirstOpen = true,
        Execute = PreviewDecoder.FromPath((ctrl, path, _) =>
            Task.FromResult(RunHeifPreview(ctrl, path, embeddedOnly: true)))
    };

    /// <summary>HEIF / AVIF through libheif: the stored thumbnail, else a resized full decode.</summary>
    public static readonly PreviewDecoder HeifResized = new()
    {
        Name = "HeifResized",
        Cost = PreviewCostRule.Heif,
        HeaderProbe = ProbeKind.Heif,
        Execute = PreviewDecoder.FromPath((ctrl, path, _) =>
            Task.FromResult(RunHeifPreview(ctrl, path, embeddedOnly: false)))
    };

    /// <summary>DDS through DirectXTex: a stored mip level when one fits, else a resized decode.</summary>
    public static readonly PreviewDecoder DdsResized = new()
    {
        Name = "DdsResized",
        Cost = PreviewCostRule.Dds,
        HeaderProbe = ProbeKind.Dds,
        Execute = PreviewDecoder.FromPath((ctrl, path, _) =>
            Task.FromResult(PreviewStepResult.Decoded(NativeDdsReader.GetResized(ctrl, path))))
    };

    /// <summary>JPEG XL through libjxl: the low-resolution pass when that is enough, else a resized decode.</summary>
    public static readonly PreviewDecoder JxlResized = new()
    {
        Name = "JxlResized",
        Cost = PreviewCostRule.FullDecode,
        HeaderProbe = ProbeKind.Jxl,
        Execute = (ctrl, file, ct) =>
            Task.FromResult(PreviewStepResult.Decoded(NativeJxlReader.GetResized(ctrl, file, ct)))
    };

    /// <summary>The thumbnail stored in the file, through WIC.</summary>
    public static readonly PreviewDecoder WicEmbedded = new()
    {
        Name = "WicEmbedded",
        Cost = PreviewCostRule.Instant,
        AcceptsAnyFormat = true,
        AllowOversizedFirstOpen = true,
        Execute = async (ctrl, file, _) => WrapNullablePreview(await WicReader.GetEmbedded(ctrl, file))
    };

    /// <summary>
    /// <see cref="WicEmbedded"/> for DNG, with the cost of a full decode: WIC's DNG codec can return a full-resolution
    /// decode as the thumbnail (ProRAW / stitched DNGs).
    /// </summary>
    public static readonly PreviewDecoder WicEmbeddedDng = new()
    {
        Name = "WicEmbedded",
        Cost = PreviewCostRule.FullDecode,
        HeaderProbe = ProbeKind.Wic,
        AcceptsAnyFormat = true,
        Execute = async (ctrl, file, _) => WrapNullablePreview(await WicReader.GetEmbedded(ctrl, file))
    };

    /// <summary>A resized decode of anything WIC reads; the first frame of an animation or multi-page file.</summary>
    public static readonly PreviewDecoder WicResized = new()
    {
        Name = "WicResized",
        Cost = PreviewCostRule.FullDecode,
        HeaderProbe = ProbeKind.Wic,
        AcceptsAnyFormat = true,
        Execute = async (ctrl, file, _) => PreviewStepResult.Decoded(await WicReader.GetResized(ctrl, file))
    };

    /// <summary>A resized decode of JPEG / JPEG XR with MagicScaler, cheap because it can decode at reduced size (1/8 IDCT).</summary>
    public static readonly PreviewDecoder MagicScalerStreaming = new()
    {
        Name = "MagicScalerResized",
        Cost = PreviewCostRule.Streaming,
        HeaderProbe = ProbeKind.Wic,
        AcceptsAnyFormat = true,
        AllowOversizedFirstOpen = true,
        Execute = async (ctrl, file, _) => PreviewStepResult.Decoded(await MagicScalerWrap.GetResized(ctrl, file))
    };

    /// <summary>A resized full decode with MagicScaler, for other WIC formats and as the last resort for camera RAW.</summary>
    public static readonly PreviewDecoder MagicScalerFull = new()
    {
        Name = "MagicScalerResized",
        Cost = PreviewCostRule.FullDecode,
        HeaderProbe = ProbeKind.Wic,
        AcceptsAnyFormat = true,
        Execute = async (ctrl, file, _) => PreviewStepResult.Decoded(await MagicScalerWrap.GetResized(ctrl, file))
    };

    /// <summary>A resized full decode with ImageMagick: slow and memory-hungry, so it comes last.</summary>
    public static readonly PreviewDecoder MagickResized = new()
    {
        Name = "MagickResized",
        Cost = PreviewCostRule.Magick,
        HeaderProbe = ProbeKind.Magick,
        AcceptsAnyFormat = true,
        Execute = PreviewDecoder.FromPath(async (ctrl, path, _) =>
            PreviewStepResult.Decoded(await MagickNetWrap.GetResized(ctrl, path)))
    };

    /// <summary>The JPEG thumbnail stored in a PSD / PSB.</summary>
    public static readonly PreviewDecoder PsdEmbedded = new()
    {
        Name = "PsdEmbedded",
        Cost = PreviewCostRule.Instant,
        AllowOversizedFirstOpen = true,
        Execute = PreviewDecoder.FromPath((ctrl, path, _) => PsdReader.GetEmbedded(ctrl, path))
    };

    /// <summary>An SVG drawn at preview size.</summary>
    public static readonly PreviewDecoder SvgResized = new()
    {
        Name = "SvgResized",
        Cost = PreviewCostRule.Instant,
        AllowOversizedFirstOpen = true,
        Execute = PreviewDecoder.FromPath(async (ctrl, path, _) =>
            WrapNullablePreview(await SvgReader.GetResized(ctrl, path)))
    };

    /// <summary>Page 1 of a PDF, drawn at preview size.</summary>
    public static readonly PreviewDecoder PdfResized = new()
    {
        Name = "PdfResized",
        Cost = PreviewCostRule.Instant,
        AllowOversizedFirstOpen = true,
        Execute = PreviewDecoder.FromPath(async (ctrl, path, _) =>
            PreviewStepResult.Decoded(await PdfReader.GetResized(ctrl, path)))
    };

    /// <summary>The largest frame of an icon.</summary>
    public static readonly PreviewDecoder IcoPreview = new()
    {
        Name = "IcoPreview",
        Cost = PreviewCostRule.Instant,
        AcceptsAnyFormat = true,
        AllowOversizedFirstOpen = true,
        Execute = async (ctrl, file, _) => PreviewStepResult.Decoded(await IcoReader.GetPreview(ctrl, file))
    };

    /// <summary>The preview stored in a camera RAW, through LibRaw: a JPEG, or HEVC in a Canon HDR CR3.</summary>
    public static readonly PreviewDecoder LibRawEmbedded = new()
    {
        Name = "LibRawEmbedded",
        Cost = PreviewCostRule.Instant,
        AllowOversizedFirstOpen = true,
        Execute = PreviewDecoder.FromPath(async (ctrl, path, _) =>
            WrapNullablePreview(await NativeRawReader.GetEmbedded(ctrl, path)))
    };

    /// <summary>A half-size develop of a camera RAW without a usable stored preview.</summary>
    public static readonly PreviewDecoder LibRawDeveloped = new()
    {
        Name = "LibRawDeveloped",
        Cost = PreviewCostRule.LibRawDevelop,
        AllowWithoutSizeProbe = true,
        Execute = PreviewDecoder.FromPath((ctrl, path, ct) =>
            Task.FromResult(PreviewStepResult.Decoded(NativeRawReader.GetDeveloped(ctrl, path, ct))))
    };

    // --- Standard HQ decoders ---

    /// <summary>HEIC / HEIF through libheif; an image sequence plays as an animation.</summary>
    public static readonly HqDecoder HeifHq = new()
    {
        Name = "HeifHq",
        Execute = (ctrl, file, _) => NativeHeifReader.GetHq(ctrl, file)
    };

    /// <summary>AVIF through libheif, still or animated.</summary>
    public static readonly HqDecoder AvifHq = new()
    {
        Name = "AvifHq",
        Execute = (ctrl, file, _) => NativeAvifReader.GetHq(ctrl, file)
    };

    /// <summary>DDS through DirectXTex, scaled down to the GPU's maximum bitmap size when it is larger.</summary>
    public static readonly HqDecoder DdsHq = new()
    {
        Name = "DdsHq",
        Execute = HqDecoder.FromPath((ctrl, path, _) =>
            Task.FromResult(HqStepResult.Decoded(NativeDdsReader.GetHq(ctrl, path))))
    };

    /// <summary>JPEG XL through libjxl; the first frame only.</summary>
    public static readonly HqDecoder JxlHq = new()
    {
        Name = "JxlHq",
        Execute = (ctrl, file, ct) => Task.FromResult(NativeJxlReader.GetHq(ctrl, file, ct))
    };

    /// <summary>Anything WIC reads, as a still.</summary>
    public static readonly HqDecoder WicHq = new()
    {
        Name = "WicHq",
        AcceptsAnyFormat = true,
        Execute = (ctrl, file, _) => WicReader.GetHq(ctrl, file, isRaw: false)
    };

    /// <summary>Camera RAW through WIC's RAW codecs.</summary>
    public static readonly HqDecoder WicRawHq = new()
    {
        Name = "WicRawHq",
        AcceptsAnyFormat = true,
        ProbeSizeBeforeFallback = true,
        Execute = (ctrl, file, _) => WicReader.GetHq(ctrl, file, isRaw: true)
    };

    /// <summary>Anything ImageMagick reads, as a still.</summary>
    public static readonly HqDecoder MagickHq = new()
    {
        Name = "MagickHq",
        AcceptsAnyFormat = true,
        ProbeSizeBeforeFallback = true,
        Execute = HqDecoder.FromPath((ctrl, path, _) =>
            Task.FromResult(HqStepResult.Decoded(MagickNetWrap.GetHq(ctrl, path))))
    };

    /// <summary>SVG as a GPU scene, sharp at any zoom, else as a bitmap.</summary>
    public static readonly HqDecoder SvgHq = new()
    {
        Name = "SvgHq",
        Execute = HqDecoder.FromPath(async (ctrl, path, _) =>
            WrapNullableHq(await SvgReader.GetHq(ctrl, path)))
    };

    /// <summary>PDF, drawn as vectors at any zoom.</summary>
    public static readonly HqDecoder PdfHq = new()
    {
        Name = "PdfHq",
        Execute = HqDecoder.FromPath(async (ctrl, path, _) =>
            HqStepResult.Decoded(await PdfReader.GetHq(ctrl, path)))
    };

    /// <summary>GIF, still or animated.</summary>
    public static readonly HqDecoder Gif = new()
    {
        Name = "Gif",
        Execute = async (ctrl, file, _) => HqStepResult.Decoded(await GifReader.GetHq(ctrl, file))
    };

    /// <summary>WebP, still or animated.</summary>
    public static readonly HqDecoder Webp = new()
    {
        Name = "Webp",
        Execute = async (ctrl, file, _) => HqStepResult.Decoded(await WebpReader.GetHq(ctrl, file))
    };

    /// <summary>PNG, still or animated (APNG).</summary>
    public static readonly HqDecoder Png = new()
    {
        Name = "Png",
        AcceptsAnyFormat = true,
        Execute = (ctrl, file, _) => PngReader.GetHq(ctrl, file)
    };

    /// <summary>TIFF, single or multi-page.</summary>
    public static readonly HqDecoder Tiff = new()
    {
        Name = "Tiff",
        Execute = (ctrl, file, _) => TiffReader.GetHq(ctrl, file)
    };

    /// <summary>Icon; several frames become pages, the largest first.</summary>
    public static readonly HqDecoder IcoHq = new()
    {
        Name = "IcoHq",
        AcceptsAnyFormat = true,
        Execute = (ctrl, file, _) => IcoReader.GetHq(ctrl, file)
    };

    /// <summary>Camera RAW through Rawler.</summary>
    public static readonly HqDecoder Rawler = new()
    {
        Name = "Rawler",
        ProbeSizeBeforeFallback = true,
        Execute = HqDecoder.FromPath((ctrl, path, _) =>
            Task.FromResult(WrapNullableHq(RawlerWrapper.GetHq(ctrl, path))))
    };

    /// <summary>Camera RAW through LibRaw: a full develop, or the largest stored preview when RAW decoding is off.</summary>
    public static readonly HqDecoder LibRawHq = new()
    {
        Name = "LibRawHq",
        ProbeSizeBeforeFallback = true,
        Execute = HqDecoder.FromPath(async (ctrl, path, ct) =>
            HqStepResult.Decoded(await NativeRawReader.GetHq(ctrl, path, ct)))
    };

    // --- Tiled HQ decoders (GPU-oversized images) ---

    /// <summary>HEIF / AVIF into tiles through libheif; fails over 2 GB of pixels, then the next decoder is tried.</summary>
    public static readonly HqDecoder LargeHeif = new()
    {
        Name = "LargeHeif",
        Execute = HqDecoder.FromPath((ctrl, path, ct) =>
            Task.FromResult(WrapNullableHq(LargeImageReader.DecodeHeif(ctrl, path, ct))))
    };

    /// <summary>JPEG XL straight into tiles through libjxl.</summary>
    public static readonly HqDecoder LargeJxl = new()
    {
        Name = "LargeJxl",
        Execute = (ctrl, file, ct) =>
            Task.FromResult(HqStepResult.Decoded(LargeImageReader.DecodeJxl(ctrl, file, ct)))
    };

    /// <summary>Anything WIC reads, into tiles.</summary>
    public static readonly HqDecoder LargeWic = new()
    {
        Name = "LargeWic",
        AcceptsAnyFormat = true,
        Execute = async (ctrl, file, ct) =>
            WrapNullableHq(await LargeImageReader.DecodeWic(ctrl, file, ct))
    };

    /// <summary>Anything ImageMagick reads, into tiles.</summary>
    public static readonly HqDecoder LargeMagick = new()
    {
        Name = "LargeMagick",
        AcceptsAnyFormat = true,
        Execute = HqDecoder.FromPath((ctrl, path, ct) =>
            Task.FromResult(HqStepResult.Decoded(LargeImageReader.DecodeMagick(ctrl, path, ct))))
    };

    /// <summary>
    /// Runs a single decoder by name, for the profiler tests. Leaves out <see cref="WicEmbeddedDng"/> and
    /// <see cref="MagicScalerFull"/>, which share their name and reader with a listed one.
    /// </summary>
    public static readonly Dictionary<string, Func<ICanvasResourceCreatorWithDpi, ImageFile, CancellationToken, Task<DisplayItem?>>> ByName =
        BuildByName();

    /// <summary>Fills <see cref="ByName"/>.</summary>
    private static Dictionary<string, Func<ICanvasResourceCreatorWithDpi, ImageFile, CancellationToken, Task<DisplayItem?>>> BuildByName()
    {
        var map = new Dictionary<string, Func<ICanvasResourceCreatorWithDpi, ImageFile, CancellationToken, Task<DisplayItem?>>>(
            StringComparer.Ordinal);
        PreviewDecoder[] previews =
        [
            HeifEmbeddedOnly, HeifResized, DdsResized, JxlResized, WicEmbedded, WicResized,
            MagicScalerStreaming, MagickResized, PsdEmbedded, SvgResized, PdfResized, IcoPreview,
            LibRawEmbedded, LibRawDeveloped
        ];
        foreach (var d in previews)
            map[d.Name] = async (ctrl, file, ct) => (await d.Execute(ctrl, file, ct)).Item;

        HqDecoder[] hqs =
        [
            HeifHq, AvifHq, DdsHq, JxlHq, WicHq, WicRawHq, MagickHq, SvgHq, PdfHq,
            Gif, Webp, Png, Tiff, IcoHq, Rawler, LibRawHq,
            LargeHeif, LargeJxl, LargeWic, LargeMagick
        ];
        foreach (var d in hqs)
            map[d.Name] = async (ctrl, file, ct) => (await d.Execute(ctrl, file, ct)).Item;

        return map;
    }

    /// <summary>Runs libheif's preview; without one, passes on the size it read.</summary>
    private static PreviewStepResult RunHeifPreview(ICanvasResourceCreatorWithDpi ctrl, string path, bool embeddedOnly)
    {
        var item = NativeHeifReader.GetEmbedded(ctrl, path, out var primarySize, embeddedOnly);
        return item != null ? PreviewStepResult.Decoded(item) : PreviewStepResult.NoThumbnail(primarySize);
    }

    /// <summary>For readers that return null when there is no preview.</summary>
    private static PreviewStepResult WrapNullablePreview(PreviewDisplayItem? item) =>
        item != null ? PreviewStepResult.Decoded(item) : PreviewStepResult.NoThumbnail();

    /// <summary>For readers that return null when they can't read the file.</summary>
    private static HqStepResult WrapNullableHq(HqDisplayItem? item) =>
        item != null ? HqStepResult.Decoded(item) : HqStepResult.NotHandled();
}
