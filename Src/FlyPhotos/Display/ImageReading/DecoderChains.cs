#nullable enable
using System;
using System.Collections.Generic;
using FlyPhotos.Core.Model;

namespace FlyPhotos.Display.ImageReading;

/// <summary>What the caller wants from a decode.</summary>
internal enum Purpose
{
    /// <summary>The first photo shown at launch: a fast embedded preview if there is one, else the full image.</summary>
    FirstPreview,
    /// <summary>A small preview for the thumbnail strip and the preview cache.</summary>
    Preview,
    /// <summary>
    /// The start of the <see cref="Preview"/> chain: only the steps that never decode the full image
    /// (see <see cref="DecoderChains.IsHeavy"/>). Background loading tries these first, at full parallelism.
    /// </summary>
    PreviewLight,
    /// <summary>The rest of the <see cref="Preview"/> chain after <see cref="PreviewLight"/>: the full-image decodes.</summary>
    PreviewHeavy,
    /// <summary>The full image.</summary>
    Hq,
    /// <summary>The full image when it is larger than the GPU's maximum bitmap size: decoded into tiles.</summary>
    Large
}

/// <summary>
/// One step of a decoder chain: a single reader method to try (not to be confused with a WIC
/// <c>BitmapDecoder</c> or the user's <see cref="RawDecoder"/> setting). <see cref="ImageReader"/> maps each
/// to the reader method it names.
/// </summary>
/// <remarks>
/// Names read as reader + what it produces: <c>Embedded</c> a preview stored in the file, <c>Resized</c> a reduced
/// decode, <c>Hq</c> the full image, <c>Raw</c> the camera-RAW variant, <c>Large</c> the tiled decode of an image
/// over the GPU's maximum bitmap size. Steps named after a format (Gif, Png, …) are that format's own HQ reader.
/// </remarks>
internal enum DecodeStep
{
    HeifEmbeddedOnly, HeifResized, HeifHq, AvifHq,
    DdsHq, DdsResized,
    WicEmbedded, WicResized, WicHq, WicRawHq,
    MagickHq, MagickResized,
    MagicScalerResized,
    PsdEmbedded, SvgHq, SvgResized, PdfHq, PdfResized,
    Gif, Webp, Png, Tiff, IcoHq, IcoPreview,
    Rawler,
    LibRawEmbedded, LibRawDeveloped, LibRawHq,
    LargeHeif, LargeWic, LargeMagick
}

/// <summary>The user settings that change which decoders are tried.</summary>
/// <param name="SkipEmbedded">Open-exit-zoom: the first photo skips its low-res embedded preview.</param>
/// <param name="RawOrder">The order RAW decoders are tried in.</param>
internal sealed record ReadOptions(bool SkipEmbedded, IReadOnlyList<RawDecoder> RawOrder);

/// <summary>Which extensions each codec family can read. Built once by CodecDiscovery; tests build their own.</summary>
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
    public bool Raw(string ext) =>
        libRaw.Contains(ext) || rawler.Contains(ext) || wicRaw.Contains(ext);
}

/// <summary>
/// Which decoders to try, in order, for a format and purpose. Pure: deciding is kept apart from decoding
/// (<see cref="ImageReader"/>) so the routing can be unit tested without files or a GPU.
/// </summary>
internal static class DecoderChains
{
    /// <summary>
    /// Whether a preview step decodes the full image to make a small one: hundreds of MB per decode, and no
    /// codec limits itself when run in parallel (#276). Background loading runs these in a lane of their own
    /// with few slots; everything else scales with the cores.
    /// </summary>
    /// <remarks>
    /// Left light although large files cost more: <c>WicResized</c> for WebP (100 MB at 24 MP) and interlaced
    /// PNG (39 MB), and <c>DdsResized</c> without mipmaps (106 MB). Typical files of those formats are small,
    /// and their folders would lose parallelism for nothing.
    /// </remarks>
    public static bool IsHeavy(DecodeStep step, ImageFormat format, string extension) => step switch
    {
        // ImageMagick always decodes the whole image, as float pixels (326-631 MB at 24 MP).
        DecodeStep.MagickResized => true,
        // A half-size develop: 0.3-0.9 s and 100-200 MB at 24-45 MP.
        DecodeStep.LibRawDeveloped => true,
        // libheif decodes the primary image, then scales it (210-387 MB).
        DecodeStep.HeifResized => true,
        // Only JPEG decodes at reduced size. JXL and the long tail decode fully first (129 MB for a 29 MP JXL).
        DecodeStep.MagicScalerResized => format != ImageFormat.Jpeg,
        // A TIFF may need its entire image decoded even when WIC is only returning a thumbnail.
        DecodeStep.WicResized => format == ImageFormat.Tiff,
        // The DNG codec returns the full-size image as the thumbnail of an iPhone ProRAW (297 MB at 48 MP).
        DecodeStep.WicEmbedded => format == ImageFormat.Raw && extension.Equals(".dng", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    /// <summary>The decoders to try, in order, for a file of <paramref name="format"/> and the given purpose.</summary>
    /// <param name="extension">Used by the codec-support checks and the DNG preview split.</param>
    public static List<DecodeStep> For(ImageFormat format, string extension, Purpose purpose, ReadOptions options,
        CodecSupport codecs)
    {
        // The preview chain split at its first heavy step: the light part, then the heavy rest.
        if (purpose is Purpose.PreviewLight or Purpose.PreviewHeavy)
        {
            var preview = For(format, extension, Purpose.Preview, options, codecs);
            int firstHeavy = preview.FindIndex(step => IsHeavy(step, format, extension));
            if (firstHeavy < 0) firstHeavy = preview.Count;
            return purpose == Purpose.PreviewLight
                ? preview.GetRange(0, firstHeavy)
                : preview.GetRange(firstHeavy, preview.Count - firstHeavy);
        }

        var chain = new List<DecodeStep>(4);

        switch (purpose, format)
        {
            // PSD's embedded preview is used even with open-exit-zoom: its full decode is the slow Magick one.
            case (Purpose.FirstPreview, ImageFormat.Psd):
                Add(DecodeStep.PsdEmbedded);
                Add(DecodeStep.MagickHq);
                break;
            case (Purpose.FirstPreview or Purpose.Hq, ImageFormat.Raw):
                if (purpose == Purpose.FirstPreview && !options.SkipEmbedded) AddRawEmbedded();
                AddRawDecoders();
                // Some extensions are registered only with a regular WIC decoder.
                Add(DecodeStep.WicHq, codecs.Wic(extension) && !codecs.WicRaw(extension));
                break;
            // MagicScaler (a full WIC decode) last: for a RAW LibRaw can't open and WIC has no thumbnail for.
            case (Purpose.Preview, ImageFormat.Raw):
                AddRawEmbedded();
                Add(DecodeStep.LibRawDeveloped, codecs.LibRaw(extension));
                Add(DecodeStep.MagicScalerResized, codecs.Wic(extension));
                break;
            case (Purpose.Large, ImageFormat.Raw):
                Add(DecodeStep.LargeWic, codecs.Wic(extension));
                break;
            // The first photo shows a fast embedded preview where the format has one, then the full image.
            case (Purpose.FirstPreview or Purpose.Hq, _):
                if (purpose == Purpose.FirstPreview && !options.SkipEmbedded) AddEmbedded();
                AddFullImage();
                break;

            // The stored thumbnail is its own step, so it never waits with the full decodes that follow.
            case (Purpose.Preview, ImageFormat.Heif or ImageFormat.Avif):
                Add(DecodeStep.HeifEmbeddedOnly);
                Add(DecodeStep.HeifResized);
                Add(DecodeStep.MagickResized, codecs.Magick(extension));
                break;
            case (Purpose.Preview, ImageFormat.Psd): Add(DecodeStep.PsdEmbedded); break;
            // DDS is DirectXTex only. WIC's codec reads just DXT1-5 (which DirectXTex reads faster), and
            // ImageMagick swaps red/blue on some layouts (#273) and fails on the files DirectXTex rejects.
            case (Purpose.Preview, ImageFormat.Dds): Add(DecodeStep.DdsResized); break;
            // No tiled path: the DDS reader caps its decode at the GPU limit, so a DDS is never oversized.
            case (Purpose.Large, ImageFormat.Dds): break;
            case (Purpose.Preview, ImageFormat.Svg): Add(DecodeStep.SvgResized); break;
            // Windows.Data.Pdf only. ImageMagick reads PDFs through Ghostscript, which is not shipped.
            case (Purpose.Preview, ImageFormat.Pdf): Add(DecodeStep.PdfResized); break;
            // Drawn as vectors at any zoom: never oversized.
            case (Purpose.Large, ImageFormat.Pdf): break;
            case (Purpose.Preview, ImageFormat.Gif or ImageFormat.Png or ImageFormat.Bmp):
                Add(DecodeStep.WicResized);
                break;
            // ImageMagick for PCs without a working Windows WebP codec (FlyPhotos#159, #249).
            case (Purpose.Preview, ImageFormat.Webp):
                Add(DecodeStep.WicResized);
                Add(DecodeStep.MagickResized, codecs.Magick(extension));
                break;
            case (Purpose.Preview, ImageFormat.Ico): Add(DecodeStep.IcoPreview); break;
            case (Purpose.Preview, ImageFormat.Tiff):
                Add(DecodeStep.WicEmbedded);
                Add(DecodeStep.WicResized);
                break;
            // Tiled decoders for an image over the GPU's maximum bitmap size.
            case (Purpose.Large, _):
                Add(DecodeStep.LargeHeif, format is ImageFormat.Heif or ImageFormat.Avif);
                Add(DecodeStep.LargeWic, codecs.Wic(extension));
                Add(DecodeStep.LargeMagick, codecs.Magick(extension));
                break;

            case (Purpose.Preview, _):
                Add(DecodeStep.WicEmbedded, codecs.Wic(extension));
                Add(DecodeStep.MagicScalerResized, codecs.Wic(extension));
                Add(DecodeStep.MagickResized, codecs.Magick(extension));
                break;
        }
        return chain;

        // Appends the step when its condition holds.
        void Add(DecodeStep step, bool when = true)
        {
            if (when) chain.Add(step);
        }

        // The fast embedded preview, for formats that carry one.
        void AddEmbedded()
        {
            switch (format)
            {
                // Only a stored thumbnail: without one, HeifResized would decode the full image to scale it,
                // and the full-image step right after decodes it again.
                case ImageFormat.Heif or ImageFormat.Avif:
                    Add(DecodeStep.HeifEmbeddedOnly);
                    break;
                case ImageFormat.Jpeg or ImageFormat.Bmp or ImageFormat.Other:
                    Add(DecodeStep.WicEmbedded, codecs.Wic(extension));
                    break;
            }
        }

        // The full-image decoders for the format.
        void AddFullImage()
        {
            switch (format)
            {
                case ImageFormat.Heif or ImageFormat.Avif:
                    Add(format == ImageFormat.Heif ? DecodeStep.HeifHq : DecodeStep.AvifHq);
                    Add(DecodeStep.WicHq, codecs.Wic(extension));
                    Add(DecodeStep.MagickHq, codecs.Magick(extension));
                    break;
                case ImageFormat.Psd: Add(DecodeStep.MagickHq); break;
                case ImageFormat.Dds: Add(DecodeStep.DdsHq); break;
                case ImageFormat.Svg: Add(DecodeStep.SvgHq); break;
                case ImageFormat.Pdf: Add(DecodeStep.PdfHq); break;
                case ImageFormat.Gif: Add(DecodeStep.Gif); break;
                // ImageMagick shows an animation as a still: it is only the fallback for a missing codec.
                case ImageFormat.Webp:
                    Add(DecodeStep.Webp);
                    Add(DecodeStep.MagickHq, codecs.Magick(extension));
                    break;
                case ImageFormat.Png: Add(DecodeStep.Png); break;
                case ImageFormat.Ico: Add(DecodeStep.IcoHq); break;
                case ImageFormat.Tiff: Add(DecodeStep.Tiff); break;
                // Generic chain for JPEG, BMP and other extensions reported by WIC or ImageMagick.
                default:
                    Add(DecodeStep.WicHq, codecs.Wic(extension));
                    Add(DecodeStep.MagickHq, codecs.Magick(extension));
                    break;
            }
        }

        void AddRawEmbedded()
        {
            Add(DecodeStep.LibRawEmbedded, codecs.LibRaw(extension));
            Add(DecodeStep.WicEmbedded, codecs.Wic(extension));
        }

        // The RAW decoders that read the extension, in the user's order.
        void AddRawDecoders()
        {
            foreach (var raw in options.RawOrder)
            {
                switch (raw)
                {
                    case RawDecoder.LibRaw: Add(DecodeStep.LibRawHq, codecs.LibRaw(extension)); break;
                    case RawDecoder.Rawler: Add(DecodeStep.Rawler, codecs.Rawler(extension)); break;
                    case RawDecoder.WIC: Add(DecodeStep.WicRawHq, codecs.WicRaw(extension)); break;
                }
            }
        }
    }
}
