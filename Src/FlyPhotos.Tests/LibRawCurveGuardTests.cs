using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FlyPhotos.Infra.Interop;

namespace FlyPhotos.Tests;

[TestClass]
public partial class LibRawCurveGuardTests
{
    public TestContext TestContext { get; set; } = null!;

    [StructLayout(LayoutKind.Sequential)]
    private struct RawReference
    {
        public IntPtr Pixels;
        public int DataSize;
        public int Width;
        public int Height;
        public int Bits;
        public int CropX;
        public int CropY;
    }

    [LibraryImport("FlyNativeLibRaw.dll", EntryPoint = "fly_raw_develop_reference",
        StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial RawError DevelopReference(string path, out RawReference image);

    [TestMethod]
    public unsafe void FullDevelop_MatchesLibRawAutoBrightCurve()
    {
        string? dir = Environment.GetEnvironmentVariable("FLY_RAW_COLOR_DIR");
        if (dir is null) Assert.Inconclusive("FLY_RAW_COLOR_DIR not set");
        string path = Path.Combine(dir, @"Sony_ILCE-6400\a6400_srgb_landscape.arw");

        var result = NativeRawBridge.fly_raw_develop(path, 0, IntPtr.Zero, out var actual);
        try
        {
            Assert.AreEqual(RawError.Ok, result, path);
            result = DevelopReference(path, out var reference);
            try
            {
                Assert.AreEqual(RawError.Ok, result, path);
                Assert.AreEqual(8, reference.Bits);
                Assert.AreEqual(0, actual.rotation, "The fixture must be in stored orientation.");
                Assert.IsTrue(reference.CropX >= 0 && reference.CropY >= 0 &&
                    reference.CropX + actual.width <= reference.Width &&
                    reference.CropY + actual.height <= reference.Height, "The crop must fit the reference.");

                var bgra = new ReadOnlySpan<byte>((void*)actual.pixels, actual.dataSize);
                var rgb = new ReadOnlySpan<byte>((void*)reference.Pixels, reference.DataSize);
                int maxDifference = 0, worstX = 0, worstY = 0, worstChannel = 0;
                for (int y = 0; y < actual.height; y++)
                {
                    int actualRow = y * actual.width * 4;
                    int referenceRow = ((y + reference.CropY) * reference.Width + reference.CropX) * 3;
                    for (int x = 0; x < actual.width; x++)
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int difference = Math.Abs(bgra[actualRow + x * 4 + 2 - channel] -
                                                  rgb[referenceRow + x * 3 + channel]);
                        if (difference <= maxDifference) continue;
                        (maxDifference, worstX, worstY, worstChannel) = (difference, x, y, channel);
                    }
                }

                string measurement = $"Max difference {maxDifference} at ({worstX}, {worstY}), " +
                    $"channel {"RGB"[worstChannel]}. Crop {actual.width}x{actual.height} at " +
                    $"({reference.CropX}, {reference.CropY}) in {reference.Width}x{reference.Height}.";
                TestContext.WriteLine(measurement);
                Assert.IsTrue(maxDifference <= 1, measurement);
            }
            finally
            {
                NativeRawBridge.fly_raw_free(reference.Pixels);
            }
        }
        finally
        {
            NativeRawBridge.fly_raw_free(actual.pixels);
        }
    }
}
