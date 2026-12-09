#nullable enable
using System;
using System.Buffers.Binary;
using FlyPhotos.Infra.Interop;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// An RGB colour space as a matrix/TRC ICC profile describes it: three colorants (XYZ, D50) and a tone curve per
/// channel. LUT-based, CMYK and grey profiles have no such form: <see cref="FromIcc"/> returns null for them.
/// </summary>
internal sealed class RgbSpace
{
    /// <summary>sRGB, as every sRGB ICC profile states it (colorants Bradford-adapted to D50).</summary>
    public static readonly RgbSpace Srgb = new(
        [0.436066, 0.385147, 0.143066, 0.222488, 0.716873, 0.060608, 0.013916, 0.097076, 0.714096],
        [SrgbCurve, SrgbCurve, SrgbCurve]);

    /// <summary>Adobe RGB (1998), for camera files that name it in EXIF instead of carrying a profile.</summary>
    public static readonly RgbSpace AdobeRgb = new(
        [0.609741, 0.205276, 0.149185, 0.311111, 0.625671, 0.063217, 0.019470, 0.060867, 0.744568],
        [AdobeCurve, AdobeCurve, AdobeCurve]);

    // D50 colorants as skcms states them; for nclx, which names primaries rather than carrying a profile.
    private static readonly RgbSpace DisplayP3 = new(
        [0.515102, 0.291965, 0.157153, 0.241196, 0.692246, 0.0665579, -0.00104941, 0.0418818, 0.784378],
        [SrgbCurve, SrgbCurve, SrgbCurve]);
    private static readonly RgbSpace Rec2020 = new(
        [0.673459, 0.165661, 0.125100, 0.279033, 0.675338, 0.0456288, -0.00193139, 0.0299794, 0.797162],
        [SrgbCurve, SrgbCurve, SrgbCurve]);

    /// <summary>Row-major XYZ; columns are the r, g, b colorants.</summary>
    private readonly double[] _colorants;
    /// <summary>Encoded value (0..1) to linear light (0..1), per channel.</summary>
    private readonly Func<double, double>[] _curves;
    private double[]? _fromXyz;
    private byte[][]? _encode;

    private RgbSpace(double[] colorants, Func<double, double>[] curves) => (_colorants, _curves) = (colorants, curves);

    /// <summary>The profile's space, or null when the bytes are no valid matrix/TRC RGB display, input or
    /// colour-space profile. Never throws.</summary>
    public static RgbSpace? FromIcc(ReadOnlySpan<byte> icc)
    {
        try
        {
            if (!IsRgbProfile(icc)) return null;

            var colorants = new double[9];
            var curves = new Func<double, double>[3];
            Span<byte> xyz = [0, (byte)'X', (byte)'Y', (byte)'Z'], trc = [0, (byte)'T', (byte)'R', (byte)'C'];
            ReadOnlySpan<byte> previousCurve = default;
            for (int c = 0; c < 3; c++)
            {
                xyz[0] = trc[0] = (byte)"rgb"[c];
                var t = Tag(icc, xyz);
                if (t.Length < 20 || !t[..4].SequenceEqual("XYZ "u8)) return null;
                for (int k = 0; k < 3; k++) colorants[k * 3 + c] = S15(t, 8 + k * 4);

                // Channels sharing a curve share one function, so a target builds one encode table for them.
                var curveTag = Tag(icc, trc);
                if ((c > 0 && curveTag.SequenceEqual(previousCurve) ? curves[c - 1] : Curve(curveTag)) is not { } curve)
                    return null;
                curves[c] = curve;
                previousCurve = curveTag;
            }
            return new RgbSpace(colorants, curves);
        }
        catch (Exception)
        {
            return null; // a malformed profile is treated as none
        }
    }

    /// <summary>Whether the bytes are an SDR RGB display, input or colour-space profile of any kind (LUT-based too, for
    /// Windows' engine). HDR, a cicp tag naming PQ or HLG, is not. Never throws.</summary>
    public static bool IsRgbProfile(ReadOnlySpan<byte> icc)
    {
        if (icc.Length is < 132 or > NativeWic.MaxProfileSize || BinaryPrimitives.ReadUInt32BigEndian(icc) > icc.Length ||
            !icc.Slice(36, 4).SequenceEqual("acsp"u8) || !icc.Slice(16, 4).SequenceEqual("RGB "u8))
            return false;
        var deviceClass = icc.Slice(12, 4);
        if (!deviceClass.SequenceEqual("mntr"u8) && !deviceClass.SequenceEqual("scnr"u8) && !deviceClass.SequenceEqual("spac"u8))
            return false;
        var cicp = Tag(icc, "cicp"u8);
        return cicp.Length < 12 || cicp[9] is not (16 or 18);
    }

    /// <summary>The space an AVIF/HEIF nclx profile names; null for an HDR transfer (PQ, HLG). Other primaries count
    /// as sRGB and every SDR transfer as sRGB's curve, as untagged images do (ISO/IEC 23091-2 codes).</summary>
    public static RgbSpace? FromNclx(int primaries, int transfer) =>
        transfer is 16 or 18 ? null : primaries switch { 12 => DisplayP3, 9 => Rec2020, _ => Srgb };

    /// <summary>
    /// Whether the two spaces are the same within what 8 bits can show: colorants within 0.002, curves within 0.002
    /// at five codes. By numbers only, never by name: a phone profile is named "DCI-P3 D65 Gamut with sRGB Transfer".
    /// </summary>
    public bool SameAs(RgbSpace other)
    {
        if (ReferenceEquals(this, other)) return true;
        for (int i = 0; i < 9; i++)
            if (Math.Abs(_colorants[i] - other._colorants[i]) > 0.002) return false;
        for (int c = 0; c < 3; c++)
            foreach (double x in (ReadOnlySpan<double>)[0.125, 0.25, 0.5, 0.75, 0.9])
                if (Math.Abs(_curves[c](x) - other._curves[c](x)) > 0.002) return false;
        return true;
    }

    /// <summary>Linear XYZ → this space's linear RGB.</summary>
    public double[] FromXyz() => _fromXyz ??= Invert(_colorants);

    /// <summary>This space's linear RGB → XYZ.</summary>
    public double[] ToXyz() => _colorants;

    /// <summary>Per channel: the linear values of the 8-bit codes; channels sharing a curve share a table.</summary>
    public float[][] DecodeLuts()
    {
        var luts = new float[3][];
        for (int c = 0; c < 3; c++)
        {
            if (c > 0 && _curves[c] == _curves[c - 1])
            {
                luts[c] = luts[c - 1];
                continue;
            }
            luts[c] = new float[256];
            for (int i = 0; i < 256; i++) luts[c][i] = (float)Math.Clamp(_curves[c](i / 255.0), 0, 1);
        }
        return luts;
    }

    /// <summary>Per channel: linear light in <see cref="ColorTransform.LinearSteps"/> steps → the nearest 8-bit code.
    /// Built once per space (a target is reused for every image); channels sharing a curve share a table.</summary>
    public byte[][] EncodeLuts()
    {
        if (_encode != null) return _encode;
        var luts = new byte[3][];
        for (int c = 0; c < 3; c++)
            luts[c] = c > 0 && _curves[c] == _curves[c - 1] ? luts[c - 1] : EncodeLut(_curves[c]);
        return _encode = luts;
    }

    // Inverts a rising curve in one sweep over a fine grid (~80 K curve calls), not a search per entry.
    private static byte[] EncodeLut(Func<double, double> curve)
    {
        const int grid = 1 << 16;
        var lut = new byte[ColorTransform.LinearSteps];
        int k = 0;
        for (int i = 0; i < lut.Length; i++)
        {
            double linear = i / (double)(lut.Length - 1);
            while (k < grid && curve((k + 1.0) / grid) <= linear) k++;
            lut[i] = (byte)Math.Round(k * 255.0 / grid);
        }
        return lut;
    }

    private static double SrgbCurve(double x) => x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
    private static double AdobeCurve(double x) => Math.Pow(x, 563 / 256.0);

    /// <summary>A <c>curv</c> or <c>para</c> tone curve, or null for anything else.</summary>
    private static Func<double, double>? Curve(ReadOnlySpan<byte> t)
    {
        if (t.Length < 12) return null;
        if (t[..4].SequenceEqual("curv"u8))
        {
            int n = (int)BinaryPrimitives.ReadUInt32BigEndian(t[8..]);
            if (n == 0) return x => x;
            if (t.Length < 12 + 2 * n) return null;
            if (n == 1)
            {
                double gamma = BinaryPrimitives.ReadUInt16BigEndian(t[12..]) / 256.0;
                return x => Math.Pow(x, gamma);
            }
            var table = new double[n];
            for (int i = 0; i < n; i++) table[i] = BinaryPrimitives.ReadUInt16BigEndian(t[(12 + i * 2)..]) / 65535.0;
            return x =>
            {
                double p = Math.Clamp(x, 0, 1) * (n - 1);
                int i0 = (int)p, i1 = Math.Min(n - 1, i0 + 1);
                return table[i0] + (table[i1] - table[i0]) * (p - i0);
            };
        }
        if (!t[..4].SequenceEqual("para"u8)) return null;
        int type = BinaryPrimitives.ReadUInt16BigEndian(t[8..]);
        int count = type switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => -1 };
        if (count < 0 || t.Length < 12 + count * 4) return null;
        var p = new double[7];
        for (int i = 0; i < count; i++) p[i] = S15(t, 12 + i * 4);
        double g = p[0], a = p[1], b = p[2], c = p[3], d = p[4], e = p[5], f = p[6];
        return type switch
        {
            0 => x => Math.Pow(x, g),
            1 => x => x >= -b / a ? Math.Pow(Math.Max(0, a * x + b), g) : 0,
            2 => x => x >= -b / a ? Math.Pow(Math.Max(0, a * x + b), g) + c : c,
            3 => x => x >= d ? Math.Pow(Math.Max(0, a * x + b), g) : c * x,
            _ => x => x >= d ? Math.Pow(Math.Max(0, a * x + b), g) + e : c * x + f
        };
    }

    /// <summary>The tag's data, or empty when it is missing or out of bounds.</summary>
    private static ReadOnlySpan<byte> Tag(ReadOnlySpan<byte> icc, scoped ReadOnlySpan<byte> signature)
    {
        int count = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(icc[128..]), (uint)(icc.Length - 132) / 12);
        for (int i = 0; i < count; i++)
        {
            int entry = 132 + i * 12;
            if (!icc.Slice(entry, 4).SequenceEqual(signature)) continue;
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(icc[(entry + 4)..]);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(icc[(entry + 8)..]);
            return offset + (ulong)length <= (ulong)icc.Length ? icc.Slice((int)offset, (int)length) : default;
        }
        return default;
    }

    private static double S15(ReadOnlySpan<byte> t, int at) => BinaryPrimitives.ReadInt32BigEndian(t[at..]) / 65536.0;

    private static double[] Invert(double[] m)
    {
        double det = m[0] * (m[4] * m[8] - m[5] * m[7]) - m[1] * (m[3] * m[8] - m[5] * m[6]) + m[2] * (m[3] * m[7] - m[4] * m[6]);
        return
        [
            (m[4] * m[8] - m[5] * m[7]) / det, (m[2] * m[7] - m[1] * m[8]) / det, (m[1] * m[5] - m[2] * m[4]) / det,
            (m[5] * m[6] - m[3] * m[8]) / det, (m[0] * m[8] - m[2] * m[6]) / det, (m[2] * m[3] - m[0] * m[5]) / det,
            (m[3] * m[7] - m[4] * m[6]) / det, (m[1] * m[6] - m[0] * m[7]) / det, (m[0] * m[4] - m[1] * m[3]) / det
        ];
    }
}
