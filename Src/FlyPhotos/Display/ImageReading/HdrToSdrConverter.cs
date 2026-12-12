#nullable enable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Tone-maps Rec.2100 PQ pixels (BT.2020 primaries) to SDR sRGB, for a regular monitor. Per pixel: inverse PQ EOTF to
/// nits, luminance-preserving Reinhard on the BT.2020 luma, BT.2020 → BT.709 matrix, sRGB OETF.
/// </summary>
/// <remarks>
/// Anchored to BT.2408's 203-nit graphics white, as Windows, Edge and Chrome are. Specs: SMPTE ST 2084 (PQ),
/// ITU-R BT.2020 (luma), BT.2087 (matrix), BT.2408 (reference white), IEC 61966-2-1 (sRGB).
/// </remarks>
internal static class HdrToSdrConverter
{
    private const float SdrWhiteNits = 203.0f;
    // The source peak when the file states none: a typical consumer HDR mastering peak.
    private const float SourcePeakNits = 1000.0f;

    // BT.2020 → BT.709 in linear light (BT.2087). Out-of-gamut results go negative and are clamped.
    private const float M00 = 1.6604910f, M01 = -0.5876411f, M02 = -0.0728499f;
    private const float M10 = -0.1245505f, M11 = 1.1328999f, M12 = -0.0083494f;
    private const float M20 = -0.0181508f, M21 = -0.1005789f, M22 = 1.1187297f;

    // Tone-mapping the luma alone keeps hue and saturation; per channel would desaturate highlights.
    private const float LumaR = 0.2627f, LumaG = 0.6780f, LumaB = 0.0593f;
    private const float InvSdrWhite = 1.0f / SdrWhiteNits;

    // 8-bit PQ code → nits.
    private static readonly float[] PqLut = BuildPqLut();

    // Linear [0,1] at 12-bit precision → sRGB byte: well beyond what the 8-bit output resolves.
    private const int SrgbLutMax = 4095;
    private static readonly byte[] SrgbOetfLut = BuildSrgbOetfLut();

    /// <summary>Converts straight-alpha RGBA8 PQ pixels to opaque sRGB RGBA8 in place.</summary>
    public static unsafe void PqToSrgb(Span<byte> rgba, int width, int height)
    {
        if (rgba.Length < (long)width * height * 4) throw new ArgumentException("Buffer smaller than the image");
        fixed (byte* p = rgba)
        {
            byte* pixels = p;
            Parallel.For(0, height, y => Row(pixels + (long)y * width * 4, width));
        }
    }

    // Branch-free and bounds-check-free: clamping branches mispredict on sensor noise (5x slower).
    private static unsafe void Row(byte* row, int width)
    {
        const float lWhite = SourcePeakNits / SdrWhiteNits, invLWhiteSq = 1.0f / (lWhite * lWhite);
        // The matrix's columns, pre-scaled from nits to SDR-white units.
        var colR = Vector128.Create(M00, M10, M20, 0f) * InvSdrWhite;
        var colG = Vector128.Create(M01, M11, M21, 0f) * InvSdrWhite;
        var colB = Vector128.Create(M02, M12, M22, 0f) * InvSdrWhite;
        var lutMax = Vector128.Create((float)SrgbLutMax);
        ref float eotf = ref MemoryMarshal.GetArrayDataReference(PqLut);
        ref byte oetf = ref MemoryMarshal.GetArrayDataReference(SrgbOetfLut);

        for (byte* px = row, end = row + width * 4; px < end; px += 4)
        {
            float r = Unsafe.Add(ref eotf, px[0]), g = Unsafe.Add(ref eotf, px[1]), b = Unsafe.Add(ref eotf, px[2]);

            // Reinhard extended, in SDR-white units: 0 stays 0, the source peak lands on display white.
            float l = (LumaR * r + LumaG * g + LumaB * b) * InvSdrWhite;
            float scale = (1.0f + l * invLWhiteSq) / (1.0f + l);

            var linear = (colR * r + colG * g + colB * b) * scale;
            var index = Vector128.ConvertToInt32(Vector128.Min(Vector128.Max(linear, Vector128<float>.Zero),
                Vector128<float>.One) * lutMax);
            px[0] = Unsafe.Add(ref oetf, index.GetElement(0));
            px[1] = Unsafe.Add(ref oetf, index.GetElement(1));
            px[2] = Unsafe.Add(ref oetf, index.GetElement(2));
            px[3] = 0xFF;
        }
    }

    // SMPTE ST 2084 inverse: nits = 10000 · (max(V^(1/m2) − c1, 0) / (c2 − c3·V^(1/m2)))^(1/m1).
    private static float[] BuildPqLut()
    {
        const double m1 = 2610.0 / 16384.0, m2 = 2523.0 / 4096.0 * 128.0;
        const double c1 = 3424.0 / 4096.0, c2 = 2413.0 / 4096.0 * 32.0, c3 = 2392.0 / 4096.0 * 32.0;
        var lut = new float[256];
        for (int i = 1; i < lut.Length; i++)
        {
            double vm2 = Math.Pow(i / 255.0, 1.0 / m2);
            double den = c2 - c3 * vm2;
            lut[i] = den <= 0 ? 0f : (float)(10000.0 * Math.Pow(Math.Max(vm2 - c1, 0) / den, 1.0 / m1));
        }
        return lut;
    }

    private static byte[] BuildSrgbOetfLut()
    {
        var lut = new byte[SrgbLutMax + 1];
        for (int i = 0; i < lut.Length; i++)
        {
            double linear = (double)i / SrgbLutMax;
            double encoded = linear <= 0.0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055;
            lut[i] = (byte)Math.Clamp((int)Math.Round(encoded * 255.0), 0, 255);
        }
        return lut;
    }
}
