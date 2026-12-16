using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Infra.Utils;
using ImageMagick;

namespace FlyPhotos.Tests;

[TestClass]
public sealed class SimdPixelTests
{
    [TestMethod]
    public unsafe void Premultiply_matches_scalar_for_all_256x256_pairs_and_odd_widths()
    {
        // Exhaustive check of all 256*256 (channel, alpha) pairs.
        var buf = new byte[256 * 256 * 4];
        var expected = new byte[buf.Length];
        int p = 0;
        for (int a = 0; a < 256; a++)
        {
            for (int c = 0; c < 256; c++, p += 4)
            {
                buf[p] = (byte)c;
                buf[p + 1] = (byte)(255 - c);
                buf[p + 2] = (byte)((c * 7) & 255);
                buf[p + 3] = (byte)a;

                expected[p] = (byte)((buf[p] * a + 127) / 255);
                expected[p + 1] = (byte)((buf[p + 1] * a + 127) / 255);
                expected[p + 2] = (byte)((buf[p + 2] * a + 127) / 255);
                expected[p + 3] = (byte)a;
            }
        }
        fixed (byte* ptr = buf) PixelUpload.Premultiply(ptr, 256, 256, 256 * 4);
        CollectionAssert.AreEqual(expected, buf);

        // Odd widths (1, 2, 3, 5, 17) with stride padding.
        var rng = new Random(123);
        foreach (int w in new[] { 1, 2, 3, 5, 17 })
        {
            int stride = w * 4 + 8;
            var actual = new byte[stride * 3];
            rng.NextBytes(actual);
            var exp = (byte[])actual.Clone();
            for (int y = 0; y < 3; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = y * stride + x * 4;
                    int a = exp[idx + 3];
                    if (a < 255)
                    {
                        exp[idx] = (byte)((exp[idx] * a + 127) / 255);
                        exp[idx + 1] = (byte)((exp[idx + 1] * a + 127) / 255);
                        exp[idx + 2] = (byte)((exp[idx + 2] * a + 127) / 255);
                    }
                }
            }
            fixed (byte* ptr = actual) PixelUpload.Premultiply(ptr, w, 3, stride);
            CollectionAssert.AreEqual(exp, actual);
        }
    }

    [TestMethod]
    public void MagicScalerWrap_ToPremultipliedBgra_matches_scalar_for_odd_and_vector_sizes()
    {
        var rng = new Random(77);
        foreach (int n in new[] { 1, 2, 3, 4, 5, 15, 16, 17, 63, 64, 65 })
        {
            foreach (int bpp in new[] { 1, 3, 4 })
            {
                var src = new byte[n * bpp];
                rng.NextBytes(src);
                var expected = new byte[n * 4];
                for (int i = 0, s = 0, d = 0; i < n; i++, s += bpp, d += 4)
                {
                    if (bpp == 1)
                    {
                        expected[d] = expected[d + 1] = expected[d + 2] = src[s];
                        expected[d + 3] = 255;
                    }
                    else if (bpp == 3)
                    {
                        expected[d] = src[s];
                        expected[d + 1] = src[s + 1];
                        expected[d + 2] = src[s + 2];
                        expected[d + 3] = 255;
                    }
                    else
                    {
                        byte a = src[s + 3];
                        expected[d] = a < 255 ? (byte)((src[s] * a + 127) / 255) : src[s];
                        expected[d + 1] = a < 255 ? (byte)((src[s + 1] * a + 127) / 255) : src[s + 1];
                        expected[d + 2] = a < 255 ? (byte)((src[s + 2] * a + 127) / 255) : src[s + 2];
                        expected[d + 3] = a;
                    }
                }
                var actual = MagicScalerWrap.ToPremultipliedBgra((byte[])src.Clone(), bpp);
                CollectionAssert.AreEqual(expected, actual, $"Mismatch for n={n}, bpp={bpp}");
            }
        }
    }

    [TestMethod]
    public void Crc32_slicing_by_8_matches_known_vectors_and_all_tail_lengths()
    {
        Assert.AreEqual(0xCBF43926u, Crc32.Compute("123456789"u8));
        Assert.AreEqual(0x00000000u, Crc32.Compute(ReadOnlySpan<byte>.Empty));

        var rng = new Random(42);
        var data = new byte[257];
        rng.NextBytes(data);
        for (int len = 0; len <= data.Length; len++)
        {
            uint expected = ReferenceCrc32(data.AsSpan(0, len));
            Assert.AreEqual(expected, Crc32.Compute(data.AsSpan(0, len)), $"Mismatch at len={len}");
        }

        static uint ReferenceCrc32(ReadOnlySpan<byte> span)
        {
            uint c = 0xFFFFFFFF;
            foreach (byte b in span)
            {
                c ^= b;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            }
            return ~c;
        }
    }

    [TestMethod]
    public void MagickExportBgra_simd_matches_scalar_including_fractional_hdri_and_odd_widths()
    {
        // Width 11 exercises both 4-pixel Vector128 chunks and scalar tail; includes half-step HDRI floats (128.5f) and out-of-range values.
        const int w = 11, h = 2;
        foreach (bool hasAlpha in new[] { false, true })
        {
            using var img = new MagickImage(MagickColors.Black, w, h);
            img.Alpha(hasAlpha ? AlphaAction.On : AlphaAction.Off);
            using var pixels = img.GetPixelsUnsafe();
            int ch = (int)pixels.Channels;
            var samples = new float[w * h * ch];
            float[] edgeVals = [-10f, 0f, 128.4f, 128.5f, 128.6f, 257f, 32767.5f, 65406.5f, 65535f, 70000f];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = edgeVals[i % edgeVals.Length];
            pixels.SetPixels(samples);

            var expected = new byte[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                expected[p * 4] = ToByte(samples[p * ch + 2]);
                expected[p * 4 + 1] = ToByte(samples[p * ch + 1]);
                expected[p * 4 + 2] = ToByte(samples[p * ch]);
                expected[p * 4 + 3] = hasAlpha ? ToByte(samples[p * ch + 3]) : (byte)255;
            }
            var actual = new byte[w * h * 4];
            MagickNetWrap.ExportBgra(pixels, 0, w, h, hasAlpha, actual);
            CollectionAssert.AreEqual(expected, actual, $"Mismatch for hasAlpha={hasAlpha}");
        }

        static byte ToByte(float value) => (byte)(Math.Clamp(value, 0, 65535) / 257f + 0.5f);
    }
}
