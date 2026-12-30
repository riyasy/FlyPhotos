using System.Numerics;
using Windows.Foundation;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Display.ImageRendering;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests.Display;

/// <summary>
/// The SVG GPU scene and its display item, on the headless software device with real SVG files: the item reports
/// its size and rasterizes, and the scene's device resources live until its last owner (the item, or a renderer still
/// drawing it) lets go.
/// </summary>
[TestClass]
public sealed class SvgSceneTests
{
    // What the reader draws with: a render target is a resource creator with a DPI, like the app's canvas.
    private static readonly CanvasRenderTarget Ctrl = new(TestGpu.Device, 1, 1, 96);
    private string _folder = null!;

    [TestInitialize]
    public void Setup()
    {
        AppConfig.Settings = new AppSettings();
        _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlySvg_" + Guid.NewGuid().ToString("N"))).FullName;
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // A 200 x 100 SVG: red on the left half, blue on the right.
    private string RedBlueSvg() => WriteSvg("""
            <svg xmlns="http://www.w3.org/2000/svg" width="200" height="100" viewBox="0 0 200 100">
              <rect x="0" y="0" width="100" height="100" fill="#ff0000"/>
              <rect x="100" y="0" width="100" height="100" fill="#0000ff"/>
            </svg>
            """);

    private string WriteSvg(string content)
    {
        var path = Path.Combine(_folder, "test.svg");
        File.WriteAllText(path, content);
        return path;
    }

    private async Task<SvgHqDisplayItem> LoadHq()
    {
        var hq = await SvgReader.GetHq(Ctrl, RedBlueSvg());
        Assert.IsInstanceOfType<SvgHqDisplayItem>(hq, "drawn as a GPU scene, not resvg's bitmap");
        return (SvgHqDisplayItem)hq;
    }

    [TestMethod]
    public async Task An_svg_item_rasterizes_at_2000_px_whatever_size_it_reports()
    {
        var item = await LoadHq();
        Assert.AreEqual((200.0, 100.0), (item.Width, item.Height), "its own size");

        using (var bitmap = item.Rasterize())
        {
            Assert.AreEqual(2000u, bitmap.SizeInPixels.Width);
            Assert.AreEqual(1000u, bitmap.SizeInPixels.Height);
            var left = bitmap.GetPixelColors(500, 500, 1, 1)[0];
            var right = bitmap.GetPixelColors(1500, 500, 1, 1)[0];
            Assert.IsTrue(left.R > 200 && left.B < 50, $"left is red: {left}");
            Assert.IsTrue(right.B > 200 && right.R < 50, $"right is blue: {right}");
        }

        item.Release();
        Assert.IsTrue(item.IsFreed);
        Assert.IsNull(item.Scene.TryAcquire(), "the scene's resources went with the item");
        Assert.IsNull(item.Rasterize(), "nothing left to draw");
    }

    [TestMethod]
    public async Task A_renderer_holding_the_scene_keeps_it_after_the_item_is_freed()
    {
        var item = await LoadHq();
        var renderer = item.Scene.TryAcquire()!; // as SvgVectorRenderer does while it draws

        item.Release();
        Assert.IsTrue(item.IsFreed);
        using (var bitmap = item.Rasterize())
            Assert.IsNotNull(bitmap, "the renderer's lease keeps the scene drawable");

        renderer.Dispose();
        Assert.IsNull(item.Scene.TryAcquire(), "the last owner released the scene");
    }

    [TestMethod]
    public async Task A_scene_lease_disposed_twice_drops_one_ownership()
    {
        var item = await LoadHq();
        var extra = item.Scene.TryAcquire()!;
        extra.Dispose();
        extra.Dispose();
        using (var bitmap = item.Rasterize())
            Assert.IsNotNull(bitmap, "the item's own ownership still holds the scene");

        item.Release();
        Assert.IsNull(item.Scene.TryAcquire());
    }

    [TestMethod]
    public async Task An_svg_preview_is_800_px_and_reports_the_hq_size()
    {
        var preview = await SvgReader.GetResized(Ctrl, RedBlueSvg());
        Assert.IsNotNull(preview);
        Assert.AreEqual(800u, preview.Bitmap.SizeInPixels.Width);
        Assert.AreEqual(400u, preview.Bitmap.SizeInPixels.Height);
        Assert.AreEqual(new ImageMetadata(200, 100), preview.Metadata);
        preview.Release();
        Assert.IsTrue(preview.IsFreed);
    }

    [TestMethod]
    [DataRow("width='24' height='12'", 24, 12, DisplayName = "an icon")]
    [DataRow("width='48' height='24' viewBox='0 0 24 12'", 48, 24, DisplayName = "width and height win over the viewBox")]
    [DataRow("viewBox='0 0 24 12'", 24, 12, DisplayName = "the viewBox alone")]
    [DataRow("width='100%' height='100%' viewBox='0 0 24 12'", 24, 12, DisplayName = "percentages: the viewBox")]
    [DataRow("viewBox='0 0 24 10.4'", 24, 10.4, DisplayName = "a fraction is kept: rounded, the image would be cut")]
    [DataRow("viewBox='0 0 512 511.61'", 512, 511.61, DisplayName = "the largest that keeps its size")]
    [DataRow("width='513' height='513'", 2000, 2000, DisplayName = "just over: 2000 px")]
    [DataRow("viewBox='0 0 900 450'", 2000, 1000, DisplayName = "a larger viewBox: 2000 px")]
    public async Task The_preview_and_the_hq_report_the_same_size(string size, double width, double height)
    {
        var path = WriteSvg($"<svg xmlns='http://www.w3.org/2000/svg' {size}><rect width='5' height='5'/></svg>");

        var hq = (SvgHqDisplayItem)(await SvgReader.GetHq(Ctrl, path))!;
        var preview = (await SvgReader.GetResized(Ctrl, path))!;
        Assert.AreEqual(width, hq.Width, 1e-3);
        Assert.AreEqual(height, hq.Height, 1e-3);
        Assert.AreEqual(new ImageMetadata(hq.Width, hq.Height), preview.Metadata);
        hq.Release();
        preview.Release();
    }

    [TestMethod]
    public void A_bitmap_of_a_far_zoomed_icon_covers_it_to_half_a_screen_pixel()
    {
        // A 24 px icon at 200x; the bitmap holds its first 10 image pixels.
        var bitmap = new Rect(0, 0, 2000, 4800);
        var zoom = Matrix3x2.CreateScale(200);
        Assert.IsTrue(SnapshotMath.Covers(bitmap, zoom, new Rect(0, 0, 10.002, 24)));
        Assert.IsFalse(SnapshotMath.Covers(bitmap, zoom, new Rect(0, 0, 10.4, 24)), "80 screen pixels short");
    }

    [TestMethod]
    public async Task An_svg_resvg_has_to_draw_is_a_2000_px_bitmap_whatever_its_size()
    {
        var path = WriteSvg("""
            <svg xmlns="http://www.w3.org/2000/svg" width="20" height="10"><filter id="f"><feTile/></filter>
            <rect width="20" height="10" fill="red"/><rect x="15" y="5" width="5" height="5" filter="url(#f)"/></svg>
            """);
        var hq = await SvgReader.GetHq(Ctrl, path);
        Assert.IsInstanceOfType<StaticHqDisplayItem>(hq);
        Assert.AreEqual((2000u, 1000u), (hq.Bitmap.SizeInPixels.Width, hq.Bitmap.SizeInPixels.Height));
        var preview = (await SvgReader.GetResized(Ctrl, path))!;
        Assert.AreEqual(new ImageMetadata(2000, 1000), preview.Metadata);
        hq.Release();
        preview.Release();
    }
}
