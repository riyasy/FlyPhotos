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
/// Colour management of HQ decodes (#86): from the file's matrix/TRC RGB profile to sRGB or the monitor's profile.
/// Off costs a reader one bool read and leaves it on its usual code. Design: docs/work/086-color-management.
/// </summary>
internal static class ColorManagement
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>The settings ask for the monitor's profile rather than sRGB.</summary>
    public static bool UsesMonitorProfile => AppConfig.Settings is { ColorManagement: true, UseMonitorProfile: true };

    /// <summary>The space HQ images are converted to; set on the UI thread, read by the decoders.</summary>
    private static volatile RgbSpace _target = RgbSpace.Srgb;

    /// <summary>sRGB to <see cref="_target"/>, made once per target: most images are untagged.</summary>
    private static volatile ColorTransform? _fromSrgb;

    /// <summary>The conversion for pixels that are sRGB by definition (RAW renders, icons), or null.</summary>
    public static ColorTransform? FromSrgb => AppConfig.Settings.ColorManagement ? _fromSrgb : null;

    /// <summary>The conversion page <paramref name="frame"/> of <paramref name="stream"/> needs, or null: setting off, already
    /// in the target space, or a profile we don't convert. Never throws; leaves the stream at its start.</summary>
    public static ColorTransform? For(IRandomAccessStream stream, uint frame = 0)
    {
        if (!AppConfig.Settings.ColorManagement) return null;
        try
        {
            var icc = NativeColorProfiles.FromImage(stream, frame);
            return To(icc != null ? RgbSpace.FromIcc(icc) : RgbSpace.Srgb);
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

    /// <summary>Converts a libheif decode in place, by its ICC profile or else its nclx profile. Returns the conversion,
    /// for an animation's later frames; null when none was needed.</summary>
    public static ColorTransform? Convert(NativeImage image)
    {
        if (!AppConfig.Settings.ColorManagement) return null;
        var color = To(image.Icc.IsEmpty ? RgbSpace.FromNclx(image.Nclx.Primaries, image.Nclx.Transfer) : RgbSpace.FromIcc(image.Icc));
        color?.Apply(image.Pixels, image.Width, image.Height, straightRgba: true);
        return color;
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
                return _fromSrgb;
            }
            return To(image.GetColorProfile() is { } icc ? RgbSpace.FromIcc(icc.ToByteArray()) : RgbSpace.Srgb);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not convert the colour profile; decoding without colour management");
            return null;
        }
    }

    /// <summary>UI thread: targets <paramref name="monitor"/>'s profile when the settings ask for it, else sRGB. sRGB
    /// while Windows manages colour itself (ACM, HDR): it converts app output too, so the profile would apply twice.</summary>
    public static void SetTarget(nint monitor, bool windowsManagesColor)
    {
        var target = UsesMonitorProfile && !windowsManagesColor
            ? MonitorSpace(monitor) ?? RgbSpace.Srgb
            : RgbSpace.Srgb;
        _fromSrgb = ColorTransform.Create(RgbSpace.Srgb, target);
        _target = target;
    }

    // sRGB-tagged files are common: they reuse the cached transform.
    private static ColorTransform? To(RgbSpace? source) =>
        source == null ? null : source.SameAs(RgbSpace.Srgb) ? _fromSrgb : ColorTransform.Create(source, _target);

    private static RgbSpace? MonitorSpace(nint monitor)
    {
        try
        {
            var path = NativeColorProfiles.MonitorProfilePath(monitor);
            var space = path == null ? null : RgbSpace.FromIcc(File.ReadAllBytes(path));
            Logger.Info("Monitor profile {0}: {1}", path, space == null ? "not usable, converting to sRGB" : "in use");
            return space;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not read the monitor profile; converting to sRGB");
            return null;
        }
    }
}
