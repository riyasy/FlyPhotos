using FlyPhotos.Core.Model;
using FlyPhotos.Display.Controllers;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace FlyPhotos.Tests.Display;

/// <summary>
/// The real <see cref="PhotoDecoder"/> on the headless software device, with real PNG files and the SQLite disk cache
/// in a temp folder (<see cref="TestSetup.DiskCacheFolder"/>): the first photo's two ways in, the thumbnail crop, the
/// disk-cache round trip, and an image over the device's maximum bitmap size.
/// </summary>
[TestClass]
public sealed class PhotoDecoderTests
{
    // What the decoder draws with: a render target is a resource creator with a DPI, like the app's canvas.
    private static readonly CanvasRenderTarget Ctrl = new(TestGpu.Device, 1, 1, 96);
    private string _folder = null!;
    private PhotoDecoder _decoder = null!;
    private readonly List<Photo> _photos = [];

    [TestInitialize]
    public void Setup()
    {
        AppConfig.Settings = new AppSettings();
        _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyDecoder_" + Guid.NewGuid().ToString("N"))).FullName;
        _decoder = new PhotoDecoder(Ctrl);
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var photo in _photos) photo.Slots.Retire();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private Photo NewPhoto(string path)
    {
        var photo = new Photo(path);
        _photos.Add(photo);
        return photo;
    }

    // A PNG of width x height whose pixel colour is colorAt(x): red, green or blue.
    private async Task<string> Png(string name, int width, int height, Func<int, (byte R, byte G, byte B)>? colorAt = null)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var (r, g, b) = colorAt?.Invoke(x) ?? ((byte)0, (byte)128, (byte)0);
                int i = (y * width + x) * 4;
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (b, g, r, 255);
            }
        var path = Path.Combine(_folder, name);
        using (var file = File.Create(path))
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
            await encoder.FlushAsync();
        }
        return path;
    }

    [TestMethod]
    public async Task A_png_with_nothing_cached_opens_with_its_hq_straight_away()
    {
        var photo = NewPhoto(await Png("plain.png", 300, 100));
        Assert.IsFalse(await _decoder.LoadFirstPreview(photo), "no preview step: the HQ is all there is");
        Assert.IsNotNull(photo.Slots.Hq);
        Assert.IsNull(photo.Slots.Preview);
        Assert.AreEqual(300u, photo.Slots.Hq.Bitmap.SizeInPixels.Width);
    }

    [TestMethod]
    [DataRow(300, 100)]
    [DataRow(24, 10.4)] // an SVG icon: rounded, it would open at 96%
    public async Task A_cached_preview_opens_first_with_the_real_size(double width, double height)
    {
        var path = await Png("cached.png", 300, 100);
        var loaded = await _decoder.LoadPreview(NewPhoto(path), PreviewCost.Light, ct: CancellationToken.None);
        Assert.AreEqual(PreviewOutcomeKind.Loaded, loaded.Kind);
        var preview = loaded.Item!;
        await _decoder.PutPreviewInDiskCache(path, preview, width, height);
        preview.Release();

        var photo = NewPhoto(path);
        Assert.IsTrue(await _decoder.LoadFirstPreview(photo), "a preview on screen, the HQ still to load");
        Assert.AreEqual(Origin.DiskCache, photo.Slots.Preview!.Origin);
        Assert.AreEqual(new ImageMetadata(width, height), photo.Slots.Preview.Metadata);
        Assert.IsNull(photo.Slots.Hq);
    }

    [TestMethod]
    public async Task A_preview_released_before_its_disk_cache_write_is_not_written()
    {
        var path = await Png("released.png", 300, 100);
        var preview = (await _decoder.LoadPreview(NewPhoto(path), PreviewCost.Light, ct: CancellationToken.None)).Item!;
        preview.Release();
        Assert.IsTrue(preview.IsFreed);

        await _decoder.PutPreviewInDiskCache(path, preview, 300, 100); // must not touch the freed bitmap

        Assert.IsFalse(await _decoder.LoadFirstPreview(NewPhoto(path)), "nothing cached: the HQ straight away");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task A_missing_or_unreadable_file_shows_its_error_picture(bool missing)
    {
        var path = Path.Combine(_folder, "bad.png");
        if (!missing) File.WriteAllText(path, "not an image");

        var first = NewPhoto(path);
        Assert.IsFalse(await _decoder.LoadFirstPreview(first), "nothing more to load");
        var expected = missing ? Indicators.HqFileNotFound() : Indicators.HqFailed();
        Assert.AreSame(expected.Bitmap, first.Slots.Hq!.Bitmap);
        var hq = await _decoder.LoadHq(NewPhoto(path), allowLarge: true, CancellationToken.None);
        Assert.AreSame(expected.Bitmap, hq!.Bitmap);
        Assert.IsTrue(hq.IsErrorOrUndefined());

        // A failed preview is only reported: the prefetch cache picks its picture.
        var preview = await _decoder.LoadPreview(NewPhoto(path), PreviewCost.Heavy, ct: CancellationToken.None);
        if (missing) Assert.AreSame(Indicators.PreviewFileNotFound().Bitmap, preview.Item!.Bitmap);
        else Assert.AreEqual(PreviewOutcomeKind.Failed, preview.Kind);
    }

    [TestMethod]
    public async Task The_thumbnail_is_the_centre_square()
    {
        // Thirds: red, green, blue. The centre square of a 300 x 100 image is the green third.
        var path = await Png("thirds.png", 300, 100, x => x < 100 ? ((byte)255, (byte)0, (byte)0)
            : x < 200 ? ((byte)0, (byte)255, (byte)0) : ((byte)0, (byte)0, (byte)255));
        var preview = (await _decoder.LoadPreview(NewPhoto(path), PreviewCost.Light, ct: CancellationToken.None)).Item!;
        try
        {
            using var target = new CanvasRenderTarget(Ctrl, 40, 40);
            using var brush = new CanvasImageBrush(Ctrl);
            using (var session = target.CreateDrawingSession())
                ThumbnailDrawing.Draw(session, brush, preview.Bitmap,
                    new Rect(0, 0, 40, 40), 0, preview.Rotation);

            foreach (var pixel in target.GetPixelColors(4, 20, 32, 1))
                Assert.IsTrue(pixel.G > 200 && pixel.R < 60 && pixel.B < 60);
        }
        finally { preview.Release(); }
    }

    [TestMethod]
    [DataRow("tif")]
    [DataRow("png")]
    [DataRow("bmp")]
    [DataRow("jpg")]
    public async Task Oversized_images_start_hq_without_waiting_for_a_resized_preview(string extension)
    {
        using var gpu = new CanvasDevice();
        int max = gpu.MaximumBitmapSizeInPixels;
        if (max > 65536) Assert.Inconclusive($"This device takes bitmaps up to {max} px: too big to test cheaply");
        using var target = new CanvasRenderTarget(gpu, 1, 1, 96);
        _decoder = new PhotoDecoder(target);

        var path = Path.Combine(_folder, $"wide.{extension}");
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, (uint)(max + 16), 17))
            image.Write(path);
        var photo = NewPhoto(path);

        Assert.IsTrue(await _decoder.LoadFirstPreview(photo));
        // Only JPEG/JXR get a scaled-decode preview first; the rest would repeat the tiled HQ's work.
        if (extension == "jpg") Assert.IsNotNull(photo.Slots.Preview);
        else Assert.IsNull(photo.Slots.Preview);
        Assert.IsTrue(photo.Slots.IsKnownOversized(max));

        var hq = await _decoder.LoadHq(photo, allowLarge: true, CancellationToken.None);
        try
        {
            Assert.IsInstanceOfType<TiledHqDisplayItem>(hq);
            var pyramid = ((TiledHqDisplayItem)hq).Pyramid;
            Assert.AreEqual((max + 16, 17), (pyramid.FullWidth, pyramid.FullHeight));
        }
        finally
        {
            hq?.Release();
        }
    }

    [TestMethod]
    public async Task An_oversized_image_is_marked_and_deferred_for_a_neighbour()
    {
        // The software device takes bitmaps up to 8 million pixels a side; a GPU's limit (16384 typically) is what
        // makes an image oversized in the app, and an image just past it is cheap to make.
        using var gpu = new CanvasDevice();
        int max = gpu.MaximumBitmapSizeInPixels;
        if (max > 65536) Assert.Inconclusive($"This device takes bitmaps up to {max} px: too big to test cheaply");
        using var gpuCtrl = new CanvasRenderTarget(gpu, 1, 1, 96);
        _decoder = new PhotoDecoder(gpuCtrl);

        var path = await Png("wide.png", max + 16, 1);
        var photo = NewPhoto(path);
        Assert.IsNull(await _decoder.LoadHq(photo, allowLarge: false, CancellationToken.None), "deferred as a neighbour");
        Assert.IsTrue(photo.Slots.KnownOversized, "next time the doomed normal decode is skipped");

        var hq = await _decoder.LoadHq(photo, allowLarge: true, CancellationToken.None);
        Assert.IsInstanceOfType<TiledHqDisplayItem>(hq);
        Assert.AreEqual(max + 16, ((TiledHqDisplayItem)hq).Pyramid.FullWidth);
        hq.Release();
    }

    [TestMethod]
    public async Task Backfill_preview_from_tiled_hq_owns_independent_bitmap()
    {
        using var gpu = new CanvasDevice();
        int max = gpu.MaximumBitmapSizeInPixels;
        if (max > 65536) Assert.Inconclusive($"This device takes bitmaps up to {max} px: too big to test cheaply");
        using var gpuCtrl = new CanvasRenderTarget(gpu, 1, 1, 96);
        _decoder = new PhotoDecoder(gpuCtrl);

        var path = await Png("backfill.png", max + 16, 16);
        var photo = NewPhoto(path);
        var hq = await _decoder.LoadHq(photo, allowLarge: true, CancellationToken.None);
        Assert.IsInstanceOfType<TiledHqDisplayItem>(hq);

        var preview = await _decoder.CreatePreviewFromHqAsync(hq);
        Assert.IsNotNull(preview);
        Assert.AreEqual(new ImageMetadata(max + 16, 16), preview.Metadata);
        Assert.IsTrue(preview.Bitmap.SizeInPixels.Width <= WicFrame.PreviewMaxSize);

        // Releasing the tiled HQ must not dispose the backfilled preview bitmap.
        hq.Release();
        Assert.IsTrue(hq.IsFreed);
        Assert.IsFalse(preview.IsFreed);
        Assert.IsTrue(preview.Bitmap.SizeInPixels.Width > 0);
        preview.Release();
        Assert.IsTrue(preview.IsFreed);
    }

    [TestMethod]
    public async Task Backfill_leases_the_hq_before_it_returns_so_the_cache_can_unload_it_at_once()
    {
        var hq = new StaticHqDisplayItem(new CanvasRenderTarget(Ctrl, 64, 32, 96), Origin.Disk);
        var backfill = _decoder.CreatePreviewFromHqAsync(hq);
        hq.Release(); // the cache unloads it
        var preview = await backfill;
        Assert.IsNotNull(preview);
        Assert.IsTrue(hq.IsFreed, "the backfill's own lease has ended");
        preview.Release();
    }

    [TestMethod]
    public async Task Backfill_from_a_static_hq_keeps_transparency_and_downscales_a_huge_one()
    {
        // Left half opaque red, right half transparent: the transparent half must stay alpha 0.
        var colors = new Windows.UI.Color[64 * 32];
        for (int i = 0; i < colors.Length; i++)
            colors[i] = i % 64 < 32 ? Windows.UI.Color.FromArgb(255, 255, 0, 0) : default;
        var small = new StaticHqDisplayItem(CanvasBitmap.CreateFromColors(Ctrl, colors, 64, 32), Origin.Disk);
        var preview = (await _decoder.CreatePreviewFromHqAsync(small))!;
        try
        {
            Assert.AreEqual(new ImageMetadata(64, 32), preview.Metadata);
            var px = preview.Bitmap.GetPixelColors();
            int w = (int)preview.Bitmap.SizeInPixels.Width;
            Assert.IsTrue(px[16 * w + 4].R > 200 && px[16 * w + 4].A == 255, "opaque half");
            Assert.AreEqual(0, px[16 * w + w - 4].A, "transparent half");
        }
        finally { preview.Release(); small.Release(); }

        // Over 4096² takes the MultiSampleLinear path; a 90° rotation swaps the full size.
        var bigBitmap = new CanvasRenderTarget(Ctrl, 4400, 4200, 96);
        using (var ds = bigBitmap.CreateDrawingSession()) ds.Clear(Windows.UI.Color.FromArgb(255, 0, 0, 255));
        var big = new StaticHqDisplayItem(bigBitmap, Origin.Disk, rotation: 90);
        var bigPreview = (await _decoder.CreatePreviewFromHqAsync(big))!;
        try
        {
            Assert.AreEqual(new ImageMetadata(4200, 4400), bigPreview.Metadata);
            Assert.AreEqual(WicFrame.PreviewMaxSize, bigPreview.Bitmap.SizeInPixels.Width);
            Assert.AreEqual(90, bigPreview.Rotation);
            var c = bigPreview.Bitmap.GetPixelColors(400, 380, 1, 1)[0];
            Assert.IsTrue(c.B > 200 && c.R < 30 && c.A == 255);
        }
        finally { bigPreview.Release(); big.Release(); }
    }
}
