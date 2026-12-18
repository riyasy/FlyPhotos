using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

/// <summary>
/// With RAW decoding off, Rawler's HQ of every colour-check DNG under FLY_RAW_COLOR_DIR is the camera's large preview, not the
/// 160x120 IFD0 thumbnail a Pentax DNG also carries. Inconclusive when the variable is not set.
/// </summary>
[TestClass]
public sealed class RawlerPreviewTests
{
    [TestMethod]
    public async Task A_dng_hq_is_its_large_preview()
    {
        string? dir = Environment.GetEnvironmentVariable("FLY_RAW_COLOR_DIR");
        if (dir is null) Assert.Inconclusive("FLY_RAW_COLOR_DIR not set");

        AppConfig.Settings = new AppSettings { DecodeRawData = false };
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        foreach (var path in Directory.GetFiles(dir, "*.dng", SearchOption.AllDirectories).Where(ColorManagementTests.ModeNamed))
        {
            var hq = (StaticHqDisplayItem?)await ImageReader.Run(DecodeStep.Rawler, ctrl, new ImageFile(path));
            Assert.IsNotNull(hq, path);
            var size = hq.Bitmap.SizeInPixels;
            hq.Release();
            Assert.IsTrue(Math.Max(size.Width, size.Height) > WicFrame.PreviewMaxSize,
                $"{Path.GetFileName(path)}: {size.Width}x{size.Height}");
        }
    }
}
