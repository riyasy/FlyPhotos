#nullable enable
using System;
using System.IO;
using Windows.Storage.Streams;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using ImageMagick;
using NLog;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Colour management of HQ decodes (#86): from the file's RGB profile to sRGB or the monitor's profile.
/// Off costs a reader one bool read and leaves it on its usual code. Design: docs/work/086-color-management.
/// </summary>
internal static class ColorManagement
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>The settings ask for the monitor's profile rather than sRGB.</summary>
    public static bool UsesMonitorProfile => AppConfig.Settings is { ColorManagement: true, UseMonitorProfile: true };

    /// <summary>Windows' sRGB profile, read only when a LUT profile turns up.</summary>
    private static readonly Lazy<byte[]?> SrgbIcc = new(() =>
    {
        try
        {
            return File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, @"spool\drivers\color\sRGB Color Space Profile.icm"));
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "No sRGB profile for Windows' colour engine");
            return null;
        }
    });

    /// <summary>What HQ images are converted to; set on the UI thread, read by the decoders.</summary>
    private static readonly Target SrgbTarget = new(RgbSpace.Srgb, null, null);
    private static volatile Target _target = SrgbTarget;

    // UI thread. The monitor profile file behind _target and its write time; default when the target isn't one, null
    // when the target was set from bytes, so the next monitor target always applies.
    private static (string? Path, DateTime Written)? _monitorFile;

    /// <summary>The conversion for pixels that are sRGB by definition (RAW renders, icons), or null.</summary>
    public static ColorTransform? FromSrgb => AppConfig.Settings.ColorManagement ? _target.FromSrgb : null;

    /// <summary>The conversion page <paramref name="frame"/> of <paramref name="stream"/> needs, or null: setting off, already
    /// in the target space, or a profile we don't convert. Never throws; leaves the stream at its start.</summary>
    public static ColorTransform? For(IRandomAccessStream stream, uint frame = 0)
    {
        if (!AppConfig.Settings.ColorManagement) return null;
        try
        {
            var (icc, adobeRgb) = NativeWic.FromImage(stream, frame);
            return ByProfile(icc, adobeRgb);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not read the colour profile; decoding without colour management");
            return null;
        }
        finally
        {
            stream.Seek(0);
        }
    }

    /// <summary>Conversion for native RGB bands. Leave unsupported embedded profiles to WinRT.</summary>
    internal static bool TryForNativeRows(IRandomAccessStream stream, out ColorTransform? color)
    {
        color = null;
        var enabled = AppConfig.Settings.ColorManagement;
        var target = enabled ? _target : SrgbTarget;
        try
        {
            var (icc, adobeRgb) = NativeWic.FromImage(stream);
            if (icc == null)
            {
                color = To(enabled && adobeRgb ? RgbSpace.AdobeRgb : RgbSpace.Srgb, default, target);
                return true;
            }
            if (!RgbSpace.IsRgbProfile(icc)) return false;

            var source = RgbSpace.FromIcc(icc);
            color = To(source, icc, target);
            return source != null || color != null;
        }
        finally
        {
            stream.Seek(0);
        }
    }

    /// <summary>The conversion the embedded preview of the RAW at <paramref name="path"/> needs: by its own profile or
    /// EXIF mark when it has one, else as <see cref="ForRawPreview(string)"/>. Never throws; leaves the preview at its start.</summary>
    public static ColorTransform? ForRawPreview(IRandomAccessStream preview, string path)
    {
        if (!AppConfig.Settings.ColorManagement) return null;
        try
        {
            var (icc, adobeRgb) = NativeWic.FromImage(preview);
            if (icc != null || adobeRgb) return ByProfile(icc, adobeRgb);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not read the RAW preview's own colour profile");
        }
        finally
        {
            preview.Seek(0);
        }
        return ForRawPreview(path);
    }

    /// <summary>The conversion a RAW's embedded preview with no profile of its own needs: it is in the camera's colour
    /// space, which only the RAW records. Never throws.</summary>
    public static ColorTransform? ForRawPreview(string path)
    {
        if (!AppConfig.Settings.ColorManagement) return null;
        try
        {
            return To(NativeWic.RawSaysAdobeRgb(path) ? RgbSpace.AdobeRgb : RgbSpace.Srgb);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not read the RAW's colour space; taking its preview as sRGB");
            return _target.FromSrgb;
        }
    }

    /// <summary>Converts a libheif decode in place, by its ICC profile or else its nclx profile. Returns the conversion,
    /// for an animation's later frames; null when none was needed.</summary>
    public static ColorTransform? Convert(NativeImage image)
    {
        var color = For(image);
        if (color == null) return null;
        color.Apply(image.Pixels, image.Width, image.Height, ColorTransform.Layout.StraightRgba);
        image.StraightAlpha = false; // premultiplied by the conversion
        return color;
    }

    /// <summary>The conversion a libheif or libjxl decode needs by its ICC or else nclx profile, not applied; null
    /// when none is needed.</summary>
    public static ColorTransform? For(NativeImage image)
    {
        if (!AppConfig.Settings.ColorManagement) return null;
        return image.Icc.IsEmpty
            ? To(RgbSpace.FromNclx(image.Nclx.Primaries, image.Nclx.Transfer))
            : To(RgbSpace.FromIcc(image.Icc), image.Icc);
    }

    /// <summary>
    /// Readies a Magick decode for its BGRA export: CMYK goes to sRGB through LittleCMS by its profile (or US Web
    /// Coated SWOP), since Magick's own conversion ignores it. Returns the conversion left for the exported pixels.
    /// </summary>
    public static ColorTransform? Prepare(MagickImage image)
    {
        if (!AppConfig.Settings.ColorManagement) return null;
        try
        {
            if (image.ColorSpace == ColorSpace.CMYK)
            {
                image.TransformColorSpace(ColorProfiles.USWebCoatedSWOP, ColorProfiles.SRGB);
                return _target.FromSrgb;
            }
            var icc = image.GetColorProfile()?.ToByteArray();
            return icc != null ? To(RgbSpace.FromIcc(icc), icc) : To(RgbSpace.Srgb);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not convert the colour profile; decoding without colour management");
            return null;
        }
    }

    /// <summary>UI thread: targets <paramref name="monitor"/>'s profile when the settings ask for it, else sRGB. sRGB
    /// while Windows manages colour itself (ACM, HDR): it converts app output too, so the profile would apply twice.
    /// Returns whether the target changed: the profile file swapped or rewritten, as a colour-mode switch in the display
    /// maker's app (ASUS Splendid…) does, or a switch between it and sRGB.</summary>
    public static bool SetTarget(nint monitor, bool windowsManagesColor)
    {
        bool useMonitor = UsesMonitorProfile && !windowsManagesColor;
        var file = useMonitor ? MonitorFile(monitor) : default;
        if (file == _monitorFile) return false;
        SetTarget(useMonitor ? MonitorProfile(file.Path) : null);
        _monitorFile = file;
        return true;
    }

    /// <summary>Targets the matrix/TRC profile <paramref name="icc"/>; sRGB when null or not one. A LUT-only display
    /// profile is invalid to Windows' engine too, so it has no other taker.</summary>
    internal static void SetTarget(byte[]? icc)
    {
        _monitorFile = null;
        var space = icc == null ? null : RgbSpace.FromIcc(icc);
        if (icc != null && space == null) Logger.Info("The monitor profile is not a matrix/TRC profile; converting to sRGB");
        _target = space == null
            ? SrgbTarget
            : new Target(space, icc, ColorTransform.Create(RgbSpace.Srgb, space));
    }

    private static ColorTransform? ByProfile(byte[]? icc, bool adobeRgb)
    {
        var target = _target;
        if (icc == null) return To(adobeRgb ? RgbSpace.AdobeRgb : RgbSpace.Srgb, default, target);
        // WIC applies a CMYK profile itself in every colour mode, so those pixels arrive as sRGB.
        return icc.Length >= 20 && icc.AsSpan(16, 4).SequenceEqual("CMYK"u8) ? target.FromSrgb : To(RgbSpace.FromIcc(icc), icc, target);
    }

    // sRGB-tagged files are common: they reuse the cached transform.
    private static ColorTransform? To(RgbSpace? source, ReadOnlySpan<byte> icc = default, Target? target = null)
    {
        target ??= _target;
        if (source != null) return source.SameAs(RgbSpace.Srgb) ? target.FromSrgb : ColorTransform.Create(source, target.Space);
        // A LUT profile (camera, scanner): Windows' engine. Not an HDR one.
        return RgbSpace.IsRgbProfile(icc) && (target.Icc ?? SrgbIcc.Value) is { } targetIcc ? ColorTransform.Create(icc, targetIcc) : null;
    }

    private static (string? Path, DateTime Written) MonitorFile(nint monitor)
    {
        var path = Win32Methods.MonitorProfilePath(monitor);
        try { return (path, path == null ? default : File.GetLastWriteTimeUtc(path)); }
        catch (Exception) { return (path, default); }
    }

    private static byte[]? MonitorProfile(string? path)
    {
        try
        {
            Logger.Info("Monitor profile {0}", path);
            return path == null ? null : File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not read the monitor profile; converting to sRGB");
            return null;
        }
    }

    /// <summary>The target space; its profile for Windows' engine (null: sRGB, Windows' own); and sRGB to it, made
    /// once per target since most images are untagged. One object, so a decoder never sees half a switch.</summary>
    private sealed record Target(RgbSpace Space, byte[]? Icc, ColorTransform? FromSrgb);
}
