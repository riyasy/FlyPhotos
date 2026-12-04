#nullable enable
using System;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using FlyPhotos.Infra.Interop;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Converts premultiplied BGRA8 between colour spaces in place, in parallel row bands. Two engines: our own for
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

    protected abstract void ApplyRows(byte* rows, int width, int count, int stride, bool straightRgba);

    /// <summary>Ours: table to linear, 3×3 matrix, table back. Scalar because Native AOT targets SSE4.2, so AVX2 would
    /// never run (docs/work/086-color-management/study.md §10).</summary>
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

        protected override void ApplyRows(byte* rows, int width, int count, int stride, bool straightRgba)
        {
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

    /// <summary>Windows' engine, for a LUT profile on either side.</summary>
    private sealed class Wcs(WcsTransform wcs) : ColorTransform
    {
        protected override void ApplyRows(byte* rows, int width, int count, int stride, bool straightRgba) =>
            wcs.Translate(rows, width, count, stride, straightRgba);
    }
}
