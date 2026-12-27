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
            var hq = (StaticHqDisplayItem?)(await Decoders.Rawler.Execute(ctrl, new ImageFile(path), CancellationToken.None)).Item;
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
        Assert.IsNull((await Decoders.Rawler.Execute(ctrl, rawlerFile, CancellationToken.None)).Item);
        using var wicFile = new ImageFile(path);
        var wic = (StaticHqDisplayItem?)(await Decoders.WicRawHq.Execute(ctrl, wicFile, CancellationToken.None)).Item;
        Assert.IsNotNull(wic);
        wic.Release();
    }

    /// <summary>With decode off, WIC's RAW preview turned by its rotation is a portrait for these portrait shots: a
    /// Nikon D3 stores it upright, a D7000 landscape. Inconclusive when FLY_RAW_MODERN_DIR is not set.</summary>
    [TestMethod]
    [DataRow(@"Nikon_D3\Nikon_D3_sample1.nef")]
    [DataRow(@"Nikon_D7000\d7000_adobe_portrait.nef")]
    public async Task A_wic_preview_shows_a_portrait_upright(string file)
    {
        string? dir = Environment.GetEnvironmentVariable("FLY_RAW_MODERN_DIR");
        if (dir is null) Assert.Inconclusive("FLY_RAW_MODERN_DIR not set");

        AppConfig.Settings = new AppSettings { DecodeRawData = false };
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        using var image = new ImageFile(Path.Combine(dir, file));
        var hq = (StaticHqDisplayItem?)(await Decoders.WicRawHq.Execute(ctrl, image, CancellationToken.None)).Item;
        Assert.IsNotNull(hq);
        var size = hq.Bitmap.SizeInPixels;
        int rotation = hq.Rotation;
        hq.Release();
        Assert.AreEqual(size.Width < size.Height, rotation is 0 or 180, $"{size.Width}x{size.Height} r{rotation}");
    }
}
