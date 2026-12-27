#nullable enable
using System;
using System.Collections.Generic;
using FlyPhotos.Core.Model;

namespace FlyPhotos.Display.ImageReading;

/// <summary>The user settings that change which decoders are tried.</summary>
/// <param name="SkipEmbedded">Open-exit-zoom: the first photo skips its low-res embedded preview.</param>
/// <param name="RawOrder">The order RAW decoders are tried in.</param>
internal sealed record ReadOptions(bool SkipEmbedded, IReadOnlyList<RawDecoder> RawOrder);

/// <summary>Which extensions each codec family can read. Built once by CodecDiscovery; tests build their own.</summary>
/// <param name="wic">Extensions of all WIC codecs.</param>
/// <param name="wicRaw">Extensions of the WIC codecs for camera RAW.</param>
/// <param name="magick">Extensions ImageMagick is used for.</param>
/// <param name="rawler">Extensions of Rawler.</param>
/// <param name="libRaw">Extensions of LibRaw.</param>
internal sealed class CodecSupport(
    IReadOnlySet<string> wic, IReadOnlySet<string> wicRaw,
    IReadOnlySet<string> magick,
    IReadOnlySet<string> rawler, IReadOnlySet<string> libRaw)
{
    /// <summary>WIC can read the extension.</summary>
    public bool Wic(string ext) => wic.Contains(ext);

    /// <summary>A WIC RAW codec can read the extension.</summary>
    public bool WicRaw(string ext) => wicRaw.Contains(ext);

    /// <summary>ImageMagick can read the extension.</summary>
    public bool Magick(string ext) => magick.Contains(ext);

    /// <summary>Rawler can read the extension.</summary>
    public bool Rawler(string ext) => rawler.Contains(ext);

    /// <summary>LibRaw (FlyNativeLibRaw) is tried for the extension.</summary>
    public bool LibRaw(string ext) => libRaw.Contains(ext);

    /// <summary>The extension is a camera RAW format for any of the RAW decoders.</summary>
    public bool Raw(string ext) => libRaw.Contains(ext) || rawler.Contains(ext) || wicRaw.Contains(ext);
}

/// <summary>The decoders for one <see cref="ImageIdentity"/>, each list in the order they are tried.</summary>
/// <param name="FirstOpenEmbedded">First photo: previews stored in the file, tried before the full image.</param>
/// <param name="Preview">Preview for the strip and the preview cache.</param>
/// <param name="Hq">Full image in one GPU bitmap.</param>
/// <param name="Tiled">Full image in tiles, when it is oversized; empty when the format can't be tiled.</param>
internal sealed record FormatPlan(
    PreviewDecoder[] FirstOpenEmbedded,
    PreviewDecoder[] Preview,
    HqDecoder[] Hq,
    HqDecoder[] Tiled);

/// <summary>
/// Pure, format-first routing table: maps a resolved <see cref="ImageIdentity"/>, user options, and discovered codecs
/// to its preview, standard HQ, and tiled HQ decoders.
/// </summary>
internal static class FormatRegistry
{
    /// <summary>No stored preview to try: the first photo goes straight to the full image.</summary>
    private static readonly PreviewDecoder[] EmptyPreviews = [];
    /// <summary>First open of JPEG, JPEG XR, BMP and the long tail.</summary>
    private static readonly PreviewDecoder[] OnlyWicEmbedded = [Decoders.WicEmbedded];
    /// <summary>Preview of PNG and BMP.</summary>
    private static readonly PreviewDecoder[] OnlyWicResized = [Decoders.WicResized];
    /// <summary>Preview of GIF.</summary>
    private static readonly PreviewDecoder[] OnlyGifResized = [Decoders.GifResized];
    /// <summary>First open of HEIF and AVIF.</summary>
    private static readonly PreviewDecoder[] OnlyHeifEmbedded = [Decoders.HeifEmbeddedOnly];
    /// <summary>First open of PSD.</summary>
    private static readonly PreviewDecoder[] OnlyPsdEmbedded = [Decoders.PsdEmbedded];
    /// <summary>Preview of PSD: the stored thumbnail, else a resized full decode.</summary>
    private static readonly PreviewDecoder[] PsdPreview = [Decoders.PsdEmbedded, Decoders.MagickResized];
    /// <summary>Preview of DDS.</summary>
    private static readonly PreviewDecoder[] OnlyDdsResized = [Decoders.DdsResized];
    /// <summary>Preview of SVG.</summary>
    private static readonly PreviewDecoder[] OnlySvgResized = [Decoders.SvgResized];
    /// <summary>Preview of PDF.</summary>
    private static readonly PreviewDecoder[] OnlyPdfResized = [Decoders.PdfResized];
    /// <summary>Preview of ICO.</summary>
    private static readonly PreviewDecoder[] OnlyIcoPreview = [Decoders.IcoPreview];
    /// <summary>Preview of TIFF: the stored thumbnail, else a resized decode.</summary>
    private static readonly PreviewDecoder[] TiffPreview = [Decoders.WicEmbedded, Decoders.WicResized];

    /// <summary>No tiles: DDS and PDF never need them, or no codec here can make them.</summary>
    private static readonly HqDecoder[] EmptyHqs = [];
    /// <summary>Full image of PNG.</summary>
    private static readonly HqDecoder[] OnlyPng = [Decoders.Png];
    /// <summary>Full image of GIF.</summary>
    private static readonly HqDecoder[] OnlyGif = [Decoders.Gif];
    /// <summary>Full image of TIFF.</summary>
    private static readonly HqDecoder[] OnlyTiff = [Decoders.Tiff];
    /// <summary>Full image of ICO.</summary>
    private static readonly HqDecoder[] OnlyIco = [Decoders.IcoHq];
    /// <summary>Full image of PSD.</summary>
    private static readonly HqDecoder[] OnlyMagickHq = [Decoders.MagickHq];
    /// <summary>Full image of DDS.</summary>
    private static readonly HqDecoder[] OnlyDdsHq = [Decoders.DdsHq];
    /// <summary>Full image of SVG.</summary>
    private static readonly HqDecoder[] OnlySvgHq = [Decoders.SvgHq];
    /// <summary>Full image of PDF.</summary>
    private static readonly HqDecoder[] OnlyPdfHq = [Decoders.PdfHq];
    /// <summary>Tiles of JPEG XL.</summary>
    private static readonly HqDecoder[] OnlyLargeJxl = [Decoders.LargeJxl];
    /// <summary>Tiles of camera RAW, and of formats only WIC reads.</summary>
    private static readonly HqDecoder[] OnlyLargeWic = [Decoders.LargeWic];
    /// <summary>Tiles of formats only ImageMagick reads.</summary>
    private static readonly HqDecoder[] OnlyLargeMagick = [Decoders.LargeMagick];
    /// <summary>Tiles of formats both read: WIC first, ImageMagick as the fallback.</summary>
    private static readonly HqDecoder[] WicAndMagickTiled = [Decoders.LargeWic, Decoders.LargeMagick];

    /// <summary>
    /// Returns the complete ordered decoder plan (first-open embedded preview, strip/cache preview, standard HQ,
    /// and tiled HQ) for <paramref name="identity"/>, applying user <paramref name="options"/> and discovered
    /// <paramref name="codecs"/>. Pure: deciding is kept apart from decoding (<see cref="ImagePipeline"/>) so
    /// routing is unit-tested without files or a GPU.
    /// </summary>
    public static FormatPlan For(ImageIdentity identity, ReadOptions options, CodecSupport codecs)
    {
        string ext = identity.CodecExtension;
        bool hasWic = codecs.Wic(ext);
        bool hasMagick = codecs.Magick(ext);
        bool allowEmbedded = !options.SkipEmbedded;

        return identity.Format switch
        {
            ImageFormat.Jpeg or ImageFormat.JpegXr => new FormatPlan(
                FirstOpenEmbedded: allowEmbedded && hasWic ? OnlyWicEmbedded : EmptyPreviews,
                Preview: Pick(hasWic, Decoders.WicEmbedded, hasWic, Decoders.MagicScalerStreaming, hasMagick, Decoders.MagickResized),
                Hq: Pick(hasWic, Decoders.WicHq, hasMagick, Decoders.MagickHq),
                Tiled: GenericTiled(hasWic, hasMagick)),

            ImageFormat.Png => new FormatPlan(
                FirstOpenEmbedded: EmptyPreviews,
                Preview: OnlyWicResized,
                Hq: OnlyPng,
                Tiled: GenericTiled(hasWic, hasMagick)),

            ImageFormat.Gif => new FormatPlan(
                FirstOpenEmbedded: EmptyPreviews,
                Preview: OnlyGifResized,
                Hq: OnlyGif,
                Tiled: GenericTiled(hasWic, hasMagick)),

            ImageFormat.Bmp => new FormatPlan(
                FirstOpenEmbedded: allowEmbedded && hasWic ? OnlyWicEmbedded : EmptyPreviews,
                Preview: OnlyWicResized,
                Hq: Pick(hasWic, Decoders.WicHq, hasMagick, Decoders.MagickHq),
                Tiled: GenericTiled(hasWic, hasMagick)),

            // ImageMagick fallback for PCs without a working Windows WebP codec (#159, #249);
            // Magick shows animations as stills, so it is only a fallback after WebpReader.
            ImageFormat.Webp => new FormatPlan(
                FirstOpenEmbedded: EmptyPreviews,
                Preview: Pick(true, Decoders.WicResized, hasMagick, Decoders.MagickResized),
                Hq: Pick(true, Decoders.Webp, hasMagick, Decoders.MagickHq),
                Tiled: GenericTiled(hasWic, hasMagick)),

            ImageFormat.Tiff => new FormatPlan(
                FirstOpenEmbedded: EmptyPreviews,
                Preview: TiffPreview,
                Hq: OnlyTiff,
                Tiled: GenericTiled(hasWic, hasMagick)),

            ImageFormat.Ico => new FormatPlan(
                FirstOpenEmbedded: EmptyPreviews,
                Preview: OnlyIcoPreview,
                Hq: OnlyIco,
                Tiled: GenericTiled(hasWic, hasMagick)),

            // Stored thumbnail is its own step so it never waits with full decodes; first-open only tries
            // HeifEmbeddedOnly (without a thumbnail, HeifResized would decode the full image twice).
            ImageFormat.Heif or ImageFormat.Avif => new FormatPlan(
                FirstOpenEmbedded: allowEmbedded ? OnlyHeifEmbedded : EmptyPreviews,
                Preview: Pick(true, Decoders.HeifEmbeddedOnly, true, Decoders.HeifResized, hasWic, Decoders.WicResized, hasMagick, Decoders.MagickResized),
                Hq: Pick(true, identity.Format == ImageFormat.Heif ? Decoders.HeifHq : Decoders.AvifHq,
                    hasWic, Decoders.WicHq, hasMagick, Decoders.MagickHq),
                // No LargeMagick: on an image libheif finds too large it takes 10 s and gigabytes, then fails too.
                Tiled: Pick(true, Decoders.LargeHeif, hasWic, Decoders.LargeWic)),

            // libjxl first so every PC decodes JXL alike whatever Windows codec it has (#276);
            // no LargeMagick because its float pixels would need ~16 B/px on a gigapixel image.
            ImageFormat.Jxl => new FormatPlan(
                FirstOpenEmbedded: EmptyPreviews,
                Preview: Pick(true, Decoders.JxlResized, hasMagick, Decoders.MagickResized),
                Hq: Pick(true, Decoders.JxlHq, hasMagick, Decoders.MagickHq),
                Tiled: OnlyLargeJxl),

            // PSD's embedded preview is used even with open-exit-zoom: full Magick decode is slow.
            ImageFormat.Psd => new FormatPlan(
                FirstOpenEmbedded: OnlyPsdEmbedded,
                Preview: PsdPreview,
                Hq: OnlyMagickHq,
                Tiled: GenericTiled(hasWic, hasMagick)),

            // DirectXTex only (WIC reads only DXT1-5; Magick swaps R/B on some layouts, #273).
            // HQ caps its decode at the GPU limit, so a DDS is never oversized/tiled.
            ImageFormat.Dds => new FormatPlan(
                FirstOpenEmbedded: EmptyPreviews,
                Preview: OnlyDdsResized,
                Hq: OnlyDdsHq,
                Tiled: EmptyHqs),

            ImageFormat.Svg => new FormatPlan(
                FirstOpenEmbedded: EmptyPreviews,
                Preview: OnlySvgResized,
                Hq: OnlySvgHq,
                Tiled: GenericTiled(hasWic, hasMagick)),

            // Windows.Data.Pdf only (Magick needs Ghostscript, not shipped); drawn as vectors so never tiled.
            ImageFormat.Pdf => new FormatPlan(
                FirstOpenEmbedded: EmptyPreviews,
                Preview: OnlyPdfResized,
                Hq: OnlyPdfHq,
                Tiled: EmptyHqs),

            ImageFormat.Raw => BuildRawPlan(identity, options, codecs),

            // Generic chain for other extensions reported by WIC or ImageMagick.
            _ => new FormatPlan(
                FirstOpenEmbedded: allowEmbedded && hasWic ? OnlyWicEmbedded : EmptyPreviews,
                Preview: Pick(hasWic, Decoders.WicEmbedded, hasWic, Decoders.MagicScalerFull, hasMagick, Decoders.MagickResized),
                Hq: Pick(hasWic, Decoders.WicHq, hasMagick, Decoders.MagickHq),
                Tiled: GenericTiled(hasWic, hasMagick))
        };
    }

    /// <summary>The plan for camera RAW: full-image decoders in the user's order, previews in a fixed one.</summary>
    private static FormatPlan BuildRawPlan(ImageIdentity identity, ReadOptions options, CodecSupport codecs)
    {
        string ext = identity.CodecExtension;
        bool hasLibRaw = codecs.LibRaw(ext);
        bool hasWic = codecs.Wic(ext);
        bool isDng = identity.DiskExtension.Equals(".dng", StringComparison.OrdinalIgnoreCase);
        var wicThumb = isDng ? Decoders.WicEmbeddedDng : Decoders.WicEmbedded;

        // MagicScaler (a full WIC decode) last: for a RAW LibRaw can't open and WIC has no thumbnail for.
        var embedded = Pick(hasLibRaw, Decoders.LibRawEmbedded, hasWic, wicThumb);
        var preview = Pick(hasLibRaw, Decoders.LibRawEmbedded, hasWic, wicThumb,
            hasLibRaw, Decoders.LibRawDeveloped, hasWic, Decoders.MagicScalerFull);

        // RAW decoders in the user's configured priority order.
        var hq = new List<HqDecoder>(4);
        foreach (var raw in options.RawOrder)
        {
            switch (raw)
            {
                case RawDecoder.LibRaw when hasLibRaw: hq.Add(Decoders.LibRawHq); break;
                case RawDecoder.Rawler when codecs.Rawler(ext): hq.Add(Decoders.Rawler); break;
                case RawDecoder.WIC when codecs.WicRaw(ext): hq.Add(Decoders.WicRawHq); break;
            }
        }
        // Some RAW extensions are registered only with a regular WIC decoder.
        if (hasWic && !codecs.WicRaw(ext)) hq.Add(Decoders.WicHq);

        return new FormatPlan(
            FirstOpenEmbedded: options.SkipEmbedded ? EmptyPreviews : embedded,
            Preview: preview,
            Hq: hq.ToArray(),
            Tiled: hasWic ? OnlyLargeWic : EmptyHqs);
    }

    /// <summary>The tile decoders for a format without its own: WIC, then ImageMagick, as far as they read it.</summary>
    private static HqDecoder[] GenericTiled(bool hasWic, bool hasMagick) => (hasWic, hasMagick) switch
    {
        (true, true) => WicAndMagickTiled,
        (true, false) => OnlyLargeWic,
        (false, true) => OnlyLargeMagick,
        _ => EmptyHqs
    };

    /// <summary>The values whose flag is true, in order.</summary>
    private static T[] Pick<T>(bool a, T va, bool b, T vb) => (a, b) switch
    {
        (true, true) => [va, vb],
        (true, false) => [va],
        (false, true) => [vb],
        _ => []
    };

    /// <inheritdoc cref="Pick{T}(bool, T, bool, T)"/>
    private static T[] Pick<T>(bool a, T va, bool b, T vb, bool c, T vc)
    {
        int n = (a ? 1 : 0) + (b ? 1 : 0) + (c ? 1 : 0);
        if (n == 0) return [];
        var r = new T[n];
        int i = 0;
        if (a) r[i++] = va;
        if (b) r[i++] = vb;
        if (c) r[i] = vc;
        return r;
    }

    /// <inheritdoc cref="Pick{T}(bool, T, bool, T)"/>
    private static T[] Pick<T>(bool a, T va, bool b, T vb, bool c, T vc, bool d, T vd)
    {
        int n = (a ? 1 : 0) + (b ? 1 : 0) + (c ? 1 : 0) + (d ? 1 : 0);
        if (n == 0) return [];
        var r = new T[n];
        int i = 0;
        if (a) r[i++] = va;
        if (b) r[i++] = vb;
        if (c) r[i++] = vc;
        if (d) r[i] = vd;
        return r;
    }
}
