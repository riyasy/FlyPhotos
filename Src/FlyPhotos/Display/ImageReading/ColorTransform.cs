#nullable enable
using System;
using System.Buffers.Binary;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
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

/// <summary>
/// Converts premultiplied BGRA8 between <see cref="RgbSpace"/>s in place: table to linear, 3×3 matrix, table back.
/// Scalar because Native AOT targets SSE4.2, so AVX2 would never run (docs/work/086-color-management/study.md §10).
/// </summary>
internal sealed unsafe class ColorTransform
{
    /// <summary>Steps of linear light in the encode tables: 14 bits keep dark tones exact to the 8-bit code.</summary>
    public const int LinearSteps = 1 << 14;

    /// <summary>Rows per parallel band: big enough to amortise a task, small enough to share 4–8 cores evenly.</summary>
    private const int BandRows = 64;

    /// <summary>Up to 1 MP (~12 ms on one core) stays on the calling thread, so animations don't wake every core.</summary>
    private const int SerialPixels = 1 << 20;

    private readonly float[] _r, _g, _b;
    private readonly float[] _m = new float[9];
    private readonly byte[] _er, _eg, _eb;
    private readonly WcsTransform? _wcs; // a LUT profile on either side: Windows' engine instead of the tables

    private ColorTransform(WcsTransform wcs) => (_wcs, _r, _g, _b, _er, _eg, _eb) = (wcs, [], [], [], [], [], []);

    private ColorTransform(RgbSpace source, RgbSpace target)
    {
        var decode = source.DecodeLuts();
        (_r, _g, _b) = (decode[0], decode[1], decode[2]);
        var (toXyz, fromXyz) = (source.ToXyz(), target.FromXyz());
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                _m[i * 3 + j] = (float)(fromXyz[i * 3] * toXyz[j] + fromXyz[i * 3 + 1] * toXyz[3 + j] + fromXyz[i * 3 + 2] * toXyz[6 + j]);
        var encode = target.EncodeLuts();
        (_er, _eg, _eb) = (encode[0], encode[1], encode[2]);
    }

    /// <summary>The conversion from <paramref name="source"/> to <paramref name="target"/>; null when they are the same.</summary>
    public static ColorTransform? Create(RgbSpace source, RgbSpace target) =>
        source.SameAs(target) ? null : new ColorTransform(source, target);

    /// <summary>The conversion between two ICC profiles by Windows' engine; null when it can't read them.</summary>
    public static ColorTransform? Create(ReadOnlySpan<byte> source, ReadOnlySpan<byte> target) =>
        WcsTransform.Create(source, target) is { } wcs ? new ColorTransform(wcs) : null;

    /// <summary>Converts premultiplied BGRA8 pixels in place, row bands in parallel; with <paramref name="straightRgba"/>,
    /// RGBA8 with straight alpha (libheif, rawler).</summary>
    public void Apply(byte* pixels, int width, int height, int stride, bool straightRgba = false)
    {
        if ((long)width * height <= SerialPixels) // animation frames, icons: one thread, no allocation
        {
            ApplyRows(pixels, width, height, stride, straightRgba);
            return;
        }
        nint start = (nint)pixels;
        Parallel.For(0, (height + BandRows - 1) / BandRows, band =>
        {
            int y0 = band * BandRows;
            ApplyRows((byte*)start + (long)y0 * stride, width, Math.Min(BandRows, height - y0), stride, straightRgba);
        });
    }

    /// <summary>Converts packed pixels in place, laid out as for <see cref="Apply(byte*, int, int, int, bool)"/>.</summary>
    public void Apply(Span<byte> pixels, int width, int height, bool straightRgba = false)
    {
        fixed (byte* p = pixels) Apply(p, width, height, width * 4, straightRgba);
    }

    /// <summary>Converts a premultiplied BGRA8 <see cref="SoftwareBitmap"/> in place.</summary>
    public void Apply(SoftwareBitmap bitmap)
    {
        using var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.ReadWrite);
        using var reference = buffer.CreateReference();
        var plane = buffer.GetPlaneDescription(0);
        Apply(PixelUpload.Bytes(reference) + plane.StartIndex, plane.Width, plane.Height, plane.Stride);
    }

    private void ApplyRows(byte* rows, int width, int count, int stride, bool straightRgba)
    {
        if (_wcs != null)
        {
            _wcs.Translate(rows, width, count, stride, straightRgba);
            return;
        }
        float m0 = _m[0], m1 = _m[1], m2 = _m[2], m3 = _m[3], m4 = _m[4], m5 = _m[5], m6 = _m[6], m7 = _m[7], m8 = _m[8];
        int ri = straightRgba ? 0 : 2, bi = 2 - ri;
        fixed (float* r = _r, g = _g, b = _b)
        fixed (byte* er = _er, eg = _eg, eb = _eb)
        {
            for (int y = 0; y < count; y++)
            {
                byte* p = rows + (long)y * stride;
                for (int x = 0; x < width; x++, p += 4)
                {
                    // Straight alpha leaves colour unscaled, so every pixel takes the opaque path.
                    int a = straightRgba ? 255 : p[3];
                    if (a == 0) continue;
                    float lr, lg, lb;
                    if (a == 255) (lb, lg, lr) = (b[p[bi]], g[p[1]], r[p[ri]]);
                    else
                    {
                        // Partial alpha: un-premultiply, convert, premultiply again.
                        float ia = 255f / a;
                        lb = b[Math.Min(255, (int)(p[bi] * ia + 0.5f))];
                        lg = g[Math.Min(255, (int)(p[1] * ia + 0.5f))];
                        lr = r[Math.Min(255, (int)(p[ri] * ia + 0.5f))];
                    }
                    byte or = er[Index(m0 * lr + m1 * lg + m2 * lb)];
                    byte og = eg[Index(m3 * lr + m4 * lg + m5 * lb)];
                    byte ob = eb[Index(m6 * lr + m7 * lg + m8 * lb)];
                    if (a == 255) (p[bi], p[1], p[ri]) = (ob, og, or);
                    else (p[bi], p[1], p[ri]) = ((byte)((ob * a + 127) / 255), (byte)((og * a + 127) / 255), (byte)((or * a + 127) / 255));
                }
            }
        }
    }

    // The table slot for a linear value: a cast and a branch taken only out of gamut, cheaper than clamping first.
    private static int Index(float linear)
    {
        int i = (int)(linear * (LinearSteps - 1) + 0.5f);
        return (uint)i < LinearSteps ? i : i < 0 ? 0 : LinearSteps - 1;
    }
}
