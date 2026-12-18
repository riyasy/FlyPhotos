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

    /// <summary>Rawler renders Samsung Galaxy DNGs all white (JPEG XL or not). It must fail instead, so the chain
    /// reaches WIC, which shows the phone's image. Inconclusive when FLY_RAW_MODERN_DIR is not set.</summary>
    [TestMethod]
    [DataRow(@"Samsung_SM-S901E\20250305_173647.dng")]
    [DataRow(@"Samsung_Galaxy S23\20230414_115131.dng")]
    public async Task A_flat_render_falls_through_to_wic(string file)
    {
        string? dir = Environment.GetEnvironmentVariable("FLY_RAW_MODERN_DIR");
        if (dir is null) Assert.Inconclusive("FLY_RAW_MODERN_DIR not set");
        string path = Path.Combine(dir, file);

        AppConfig.Settings = new AppSettings { DecodeRawData = true };
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        using var rawlerFile = new ImageFile(path);
        Assert.IsNull(await ImageReader.Run(DecodeStep.Rawler, ctrl, rawlerFile));
        using var wicFile = new ImageFile(path);
        var wic = (StaticHqDisplayItem?)await ImageReader.Run(DecodeStep.WicRawHq, ctrl, wicFile);
        Assert.IsNotNull(wic);
        wic.Release();
    }
}
