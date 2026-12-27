#nullable enable
using System;
using System.Threading.Tasks;
using FlyPhotos.Infra.Interop;
using ImageMagick;

namespace FlyPhotos.Display.ImageReading;

/// <summary>Lightweight header probe kind used to inspect dimensions without decoding pixels.</summary>
internal enum ProbeKind
{
    /// <summary>WIC, for every format it reads.</summary>
    Wic,
    /// <summary>Our own DDS header parser; also learns the mip levels and the file size.</summary>
    Dds,
    /// <summary>libjxl.</summary>
    Jxl,
    /// <summary>libheif.</summary>
    Heif,
    /// <summary>ImageMagick.</summary>
    Magick
}

/// <summary>Header-only dimensions and optional DDS header discovered without decoding pixels.</summary>
/// <param name="Size">The full image's size; null when it is unknown.</param>
/// <param name="Dds">The DDS header; null for other formats, or when it was not read.</param>
internal readonly record struct ImageProbe(ImageSize? Size = null, DdsHeaderInfo? Dds = null)
{
    /// <summary>The size is known.</summary>
    public bool HasValidSize => Size is { IsValid: true };

    /// <summary>A copy with <paramref name="size"/>; unchanged when that is not a valid size.</summary>
    public ImageProbe WithSize(ImageSize? size) =>
        size is { IsValid: true } ? this with { Size = size } : this;

    /// <summary>A copy with the DDS header, and with its size when none was known.</summary>
    public ImageProbe WithDds(DdsHeaderInfo dds) =>
        new(Size is { IsValid: true } ? Size : dds.Size, dds);
}

/// <summary>
/// Single owner of non-pixel header probes (WIC, DDS, libjxl, libheif, ImageMagick ping) used by
/// both preview cost classification and GPU-oversized detection.
/// </summary>
internal static class ImageHeaderProbe
{
    /// <summary>
    /// Ensures <paramref name="probe"/> holds the header metadata required by <paramref name="kind"/>.
    /// Returns whether the codec could parse the file's header alongside the updated <see cref="ImageProbe"/>.
    /// </summary>
    public static async Task<(bool Ok, ImageProbe Probe)> EnsureForStepAsync(
        ProbeKind? kind, ImageFile file, ImageProbe probe)
    {
        if (kind == ProbeKind.Dds)
        {
            if (probe.Dds != null) return (true, probe);
            var dds = await TryProbeDdsHeaderAsync(file);
            return dds is { } info ? (true, probe.WithDds(info)) : (false, probe);
        }

        if (probe.HasValidSize) return (true, probe);

        ImageSize? size = kind switch
        {
            ProbeKind.Wic => await TryProbeWicSizeAsync(file),
            ProbeKind.Magick => TryProbeMagickSize(file),
            ProbeKind.Jxl => TryProbeJxlSize(file),
            ProbeKind.Heif => TryProbeHeifSize(file),
            _ => null
        };
        return size is { IsValid: true } valid ? (true, probe.WithSize(valid)) : (false, probe);
    }

    /// <summary>
    /// Header-only fallback oversized check (no pixel decode): cached probe size, libjxl for JXL, libheif for
    /// HEIF/AVIF, WIC for the rest, then a Magick ping (never for camera RAW).
    /// </summary>
    public static async Task<(bool Oversized, ImageProbe Probe)> IsOversizedAsync(
        ImageFile file, ImageFormat format, ImageProbe probe, int maxSize)
    {
        if (probe.Size is { IsValid: true } known)
            return (known.IsOversized(maxSize), probe);

        // Never WIC for a JXL: which codec would open it depends on the PC.
        if (format == ImageFormat.Jxl)
        {
            if (TryProbeJxlSize(file) is { IsValid: true } jxlSize)
                return (jxlSize.IsOversized(maxSize), probe.WithSize(jxlSize));
        }
        else if (format is ImageFormat.Heif or ImageFormat.Avif && TryProbeHeifSize(file) is { IsValid: true } heifSize)
        {
            return (heifSize.IsOversized(maxSize), probe.WithSize(heifSize));
        }
        else if (await TryProbeWicOversizedAsync(file, maxSize) is { } wic)
        {
            return (wic.Oversized, probe.WithSize(wic.Size));
        }

        // Keep camera RAW out of Magick.NET.
        if (format != ImageFormat.Raw && TryProbeMagickSize(file) is { IsValid: true } magickSize)
            return (magickSize.IsOversized(maxSize), probe.WithSize(magickSize));

        return (false, probe);
    }

    /// <summary>Header-only WIC oversized check; null when WIC cannot open the file.</summary>
    public static async Task<bool?> TryWicIsOversizedAsync(ImageFile file, int maxSize) =>
        (await TryProbeWicOversizedAsync(file, maxSize))?.Oversized;

    /// <summary>The oversized check with the size it is based on; null when WIC cannot open the file.</summary>
    private static async Task<(bool Oversized, ImageSize Size)?> TryProbeWicOversizedAsync(ImageFile file, int maxSize)
    {
        try
        {
            var decoder = await file.GetWicDecoderAsync();
            var size = new ImageSize((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
            bool oversized = decoder.PixelWidth > maxSize || decoder.PixelHeight > maxSize;
            return (oversized, size);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Header-only WIC oriented size via the cached decoder; null when WIC cannot open the file.</summary>
    public static async Task<ImageSize?> TryProbeWicSizeAsync(ImageFile file)
    {
        try
        {
            var decoder = await file.GetWicDecoderAsync();
            var size = new ImageSize((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
            return size.IsValid ? size : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Reads the 128-byte DDS header and file length without loading pixel data; null if not DDS.</summary>
    public static async Task<DdsHeaderInfo?> TryProbeDdsHeaderAsync(ImageFile file)
    {
        try
        {
            var (bytes, streamLength) = await file.ReadHeaderWithLengthAsync(DdsHeader.HeaderSize);
            return DdsHeader.TryParse(bytes, streamLength, out var info) ? info : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Header-only libjxl size; null when libjxl cannot read the header.</summary>
    public static ImageSize? TryProbeJxlSize(ImageFile file)
    {
        if (NativeJxlWrapper.Size(file.ReleaseForPathReader()) is not var (w, h)) return null;
        var size = new ImageSize(w, h);
        return size.IsValid ? size : null;
    }

    /// <summary>The primary image's size from libheif, which decodes the stored thumbnail at most; null when unreadable.</summary>
    public static ImageSize? TryProbeHeifSize(ImageFile file)
    {
        try
        {
            using var ignored = NativeHeifWrapper.DecodeThumbnail(file.ReleaseForPathReader(),
                embeddedOnly: true, out int pw, out int ph);
            var size = new ImageSize(pw, ph);
            return size.IsValid ? size : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Header-only ImageMagick ping (no pixel allocation); null when Magick cannot read the header.</summary>
    public static ImageSize? TryProbeMagickSize(ImageFile file)
    {
        try
        {
            // A header ping: too short to need ReleaseForPathReader, which would cost the next reader a reopen.
            var info = new MagickImageInfo(file.Path);
            if (info.Width == 0 || info.Height == 0 || info.Width > int.MaxValue || info.Height > int.MaxValue)
                return null;
            return new ImageSize((int)info.Width, (int)info.Height);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
