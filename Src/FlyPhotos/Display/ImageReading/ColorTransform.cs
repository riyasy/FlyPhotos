#nullable enable
using System;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using FlyPhotos.Infra.Interop;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Converts 8-bit pixels between colour spaces in place, in parallel row bands. Two engines: our own for
/// matrix/TRC profiles (exact), Windows' (WCS) when either side is a LUT profile.
/// </summary>
internal abstract unsafe class ColorTransform
{
    /// <summary>Steps of linear light in the encode tables: 14 bits keep dark tones exact to the 8-bit code.</summary>
    public const int LinearSteps = 1 << 14;

    /// <summary>Rows per parallel band: big enough to amortise a task, small enough to share 4–8 cores evenly.</summary>
    private const int BandRows = 64;

    /// <summary>Up to 1 MP (~12 ms on one core) stays on the calling thread, so animations don't wake every core.</summary>
    private const int SerialPixels = 1 << 20;

    /// <summary>The conversion from <paramref name="source"/> to <paramref name="target"/>; null when they are the same.</summary>
    public static ColorTransform? Create(RgbSpace source, RgbSpace target) =>
        source.SameAs(target) ? null : new Matrix(source, target);

    /// <summary>The conversion between two ICC profiles by Windows' engine; null when it can't read them.</summary>
    public static ColorTransform? Create(ReadOnlySpan<byte> source, ReadOnlySpan<byte> target) =>
        WcsTransform.Create(source, target) is { } wcs ? new Wcs(wcs) : null;

    /// <summary>How the pixels handed to <c>Apply</c> are laid out.</summary>
    public enum Layout
    {
        /// <summary>BGRA8, premultiplied: converted un-premultiplied, so partly transparent pixels lose some precision.</summary>
        PremultipliedBgra,
        /// <summary>BGRA8 with straight alpha, premultiplied on the way out, ready for Win2D.</summary>
        StraightBgra,
        /// <summary>RGBA8 with straight alpha, premultiplied on the way out (libheif, rawler).</summary>
        StraightRgba,
    }

    /// <summary>Converts pixels in place, row bands in parallel.</summary>
    public void Apply(byte* pixels, int width, int height, int stride, Layout layout = Layout.PremultipliedBgra)
    {
        if ((long)width * height <= SerialPixels) // animation frames, icons: one thread, no allocation
        {
            ApplyRows(pixels, width, height, stride, layout);
            return;
        }
        nint start = (nint)pixels;
        Parallel.For(0, (height + BandRows - 1) / BandRows, band =>
        {
            int y0 = band * BandRows;
            ApplyRows((byte*)start + (long)y0 * stride, width, Math.Min(BandRows, height - y0), stride, layout);
        });
    }

    /// <summary>Converts packed pixels in place.</summary>
    public void Apply(Span<byte> pixels, int width, int height, Layout layout = Layout.PremultipliedBgra)
    {
        fixed (byte* p = pixels) Apply(p, width, height, width * 4, layout);
    }

    /// <summary>Converts packed pixels on the calling thread when the caller already runs bands in parallel.</summary>
    public void ApplyBand(Span<byte> pixels, int width, int height)
    {
        fixed (byte* p = pixels) ApplyRows(p, width, height, width * 4, Layout.PremultipliedBgra);
    }

    /// <summary>Converts a BGRA8 <see cref="SoftwareBitmap"/> in place; a straight one comes out premultiplied.</summary>
    public void Apply(SoftwareBitmap bitmap)
    {
        using var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.ReadWrite);
        using var reference = buffer.CreateReference();
        var plane = buffer.GetPlaneDescription(0);
        Apply(PixelUpload.Bytes(reference) + plane.StartIndex, plane.Width, plane.Height, plane.Stride,
            bitmap.BitmapAlphaMode == BitmapAlphaMode.Straight ? Layout.StraightBgra : Layout.PremultipliedBgra);
    }

    protected abstract void ApplyRows(byte* rows, int width, int count, int stride, Layout layout);

    /// <summary>Ours: table to linear, 3×3 matrix, table back. Four opaque pixels at a time in Vector128 (SSE4.2 or NEON,
    /// the AOT baselines; AVX2 would never run, study.md §10).</summary>
    private sealed class Matrix : ColorTransform
    {
        private readonly float[] _r, _g, _b;
        private readonly float[] _m = new float[9];
        private readonly byte[] _er, _eg, _eb;

        public Matrix(RgbSpace source, RgbSpace target)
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

        protected override void ApplyRows(byte* rows, int width, int count, int stride, Layout layout)
        {
            float m0 = _m[0], m1 = _m[1], m2 = _m[2], m3 = _m[3], m4 = _m[4], m5 = _m[5], m6 = _m[6], m7 = _m[7], m8 = _m[8];
            Vector128<float> v0 = Vector128.Create(m0), v1 = Vector128.Create(m1), v2 = Vector128.Create(m2), v3 = Vector128.Create(m3),
                v4 = Vector128.Create(m4), v5 = Vector128.Create(m5), v6 = Vector128.Create(m6), v7 = Vector128.Create(m7), v8 = Vector128.Create(m8);
            bool straightRgba = layout == Layout.StraightRgba, straightIn = layout != Layout.PremultipliedBgra;
            int ri = straightRgba ? 0 : 2, bi = 2 - ri, vectorEnd = Vector128.IsHardwareAccelerated ? width - 3 : 0;
            fixed (float* r = _r, g = _g, b = _b)
            fixed (byte* er = _er, eg = _eg, eb = _eb)
            {
                for (int y = 0; y < count; y++)
                {
                    byte* p = rows + (long)y * stride;
                    for (int x = 0; x < width; x++, p += 4)
                    {
                        // Four opaque pixels: gather to linear, matrix in vectors, index back pixel by pixel.
                        if (x < vectorEnd && (p[3] & p[7] & p[11] & p[15]) == 255)
                        {
                            var vr = Vector128.Create(r[p[ri]], r[p[ri + 4]], r[p[ri + 8]], r[p[ri + 12]]);
                            var vg = Vector128.Create(g[p[1]], g[p[5]], g[p[9]], g[p[13]]);
                            var vb = Vector128.Create(b[p[bi]], b[p[bi + 4]], b[p[bi + 8]], b[p[bi + 12]]);
                            var ir = Index(v0 * vr + v1 * vg + v2 * vb);
                            var ig = Index(v3 * vr + v4 * vg + v5 * vb);
                            var ib = Index(v6 * vr + v7 * vg + v8 * vb);
                            for (int k = 0; k < 4; k++) (p[k * 4 + bi], p[k * 4 + 1], p[k * 4 + ri]) = (eb[ib[k]], eg[ig[k]], er[ir[k]]);
                            x += 3;
                            p += 12;
                            continue;
                        }
                        int a = p[3];
                        if (a == 0)
                        {
                            (p[0], p[1], p[2]) = ((byte)0, (byte)0, (byte)0); // straight colour under alpha 0
                            continue;
                        }
                        float lr, lg, lb;
                        if (a == 255 || straightIn) (lb, lg, lr) = (b[p[bi]], g[p[1]], r[p[ri]]);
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

        // The same slots for four values, clamped before the cast, so it matches the scalar one exactly.
        private static Vector128<int> Index(Vector128<float> linear) => Vector128.ConvertToInt32Native(
            Vector128.ClampNative(linear * (LinearSteps - 1) + Vector128.Create(0.5f), Vector128<float>.Zero, Vector128.Create(LinearSteps - 1f)));
    }

    /// <summary>Windows' engine, for a LUT profile on either side.</summary>
    private sealed class Wcs(WcsTransform wcs) : ColorTransform
    {
        protected override void ApplyRows(byte* rows, int width, int count, int stride, Layout layout) =>
            wcs.Translate(rows, width, count, stride, layout);
    }
}
