using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Tests.Display.Harness;
using ImageMagick;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

[TestClass]
public sealed class MagickExportTests
{
    [TestMethod]
    [DataRow("p3-v4.jpg", false, false)]
    [DataRow("p3-v4.gif", false, false)]
    [DataRow("p3-v4-alpha.png", false, false)]
    [DataRow("p3-v4-alpha.png", false, true)]
    [DataRow("p3-v4.jpg", true, false)]
    [DataRow("p3-v4-alpha.png", true, true)]
    public void Strip_matches_magick_bgra(string file, bool gray, bool premultiply)
    {
        using var image = new MagickImage(Path.Combine(AppContext.BaseDirectory, "TestData", "Color", file));
        if (gray) image.ColorSpace = ColorSpace.Gray;
        bool alpha = MagickNetWrap.PrepareForExport(image, premultiply);
        using var pixels = image.GetPixelsUnsafe();
        var expected = pixels.ToByteArray(0, 1, image.Width, 3, "BGRA")!;
        var actual = new byte[expected.Length];
        MagickNetWrap.ExportBgra(pixels, 1, (int)image.Width, 3, alpha, actual);
        CollectionAssert.AreEqual(expected, actual);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Hq_does_not_allocate_managed_frames_or_strips(bool tiled)
    {
        AppConfig.Settings = new AppSettings();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        string path = Path.Combine(Path.GetTempPath(), $"fly_export_{Guid.NewGuid():N}.psd");
        try
        {
            // Three tile rows exercise both gutters and a short last strip.
            using (var image = new MagickImage(MagickColors.Red, 1024, 2051))
                image.Write(path);
            Decode();

            long start = GC.GetAllocatedBytesForCurrentThread();
            Decode();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            // Allow the tiled overview (256 × 513), well below a single 4 MiB strip.
            Assert.IsLessThan(1024 * 1024L, allocated, $"Allocated {allocated} managed bytes");
        }
        finally
        {
            File.Delete(path);
        }

        void Decode()
        {
            var item = tiled
                ? LargeImageReader.DecodeMagick(ctrl, path, CancellationToken.None)
                : MagickNetWrap.GetHq(ctrl, path);
            item.Release();
        }
    }
}
