using FlyPhotos.Infra.Interop;

namespace FlyPhotos.Tests;

[TestClass]
public class LibRawGeometryTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(@"Fujifilm_E550\Fujifilm_FinePixE550_RAW_FUJI_E550.RAF", 2894, 2177)]
    [DataRow(@"Fujifilm_S5Pro\Fujifilm_FinePixS5Pro_2018_06150003.RAF", 3008, 2013)]
    [DataRow(@"Nikon_D1X\Nikon_D1X_DSC_0494.NEF", 4024, 2648)]
    public void CorrectedGeometry_MatchesFullDevelop(string file, int width, int height)
    {
        string? dir = Environment.GetEnvironmentVariable("FLY_RAW_GEOMETRY_DIR");
        if (dir is null) Assert.Inconclusive("FLY_RAW_GEOMETRY_DIR not set");
        CheckGeometry(Path.Combine(dir, file), width, height);
    }

    [TestMethod]
    public void BayerDefaultCrop_AppliesToFullDevelop()
    {
        string? dir = Environment.GetEnvironmentVariable("FLY_RAW_COLOR_DIR");
        if (dir is null) Assert.Inconclusive("FLY_RAW_COLOR_DIR not set");
        CheckGeometry(Path.Combine(dir, @"Sony_ILCE-6400\a6400_srgb_landscape.arw"), 6000, 4000);
    }

    /// <summary>LibRaw lists a CR3's full-size JPEG as 0x0; the HQ pick must still be that JPEG, not the 1620 px PRVW.</summary>
    [TestMethod]
    [DataRow(@"Canon_EOS R5\r5_srgb_landscape.cr3", 8192u)]
    [DataRow(@"Canon_EOS R100\r100_adobe_landscape.cr3", 6000u)]
    public async Task Cr3HqEmbedded_IsTheFullSizeJpeg(string file, uint width)
    {
        var jpeg = await HqEmbedded("FLY_RAW_COLOR_DIR", file);
        Assert.AreEqual(width, jpeg.Width);
    }

    /// <summary>The embedded JPEG, turned by its rotation, is oriented like the full image. A Nikon D3 stores its JPEG
    /// already upright, so it must not be turned; a D7000 portrait's is stored landscape and must be. A Fujifilm or
    /// phone JPEG carries its own orientation, which the decoder applies, so it must not be turned either.</summary>
    [TestMethod]
    [DataRow("FLY_RAW_GEOMETRY_DIR", @"Nikon_D3\Nikon_D3_sample1.nef", 0)]
    [DataRow("FLY_RAW_COLOR_DIR", @"Nikon_D7000\d7000_adobe_portrait.nef", 270)]
    [DataRow("FLY_RAW_MODERN_DIR", @"Fujifilm_X100VI\DSCF0074.RAF", 0)]
    [DataRow("FLY_RAW_MODERN_DIR", @"Fujifilm_X-H2\Fuji-X-H2-Compressed-Raw.RAF", 0)]
    [DataRow("FLY_RAW_MODERN_DIR", @"Apple_iPhone 12 Pro\iphone12pro_srgb_portrait.dng", 0)]
    public async Task EmbeddedJpegRotation_MatchesTheFullImage(string variable, string file, int rotation)
    {
        var jpeg = await HqEmbedded(variable, file);
        var (width, height) = jpeg.Rotation is 90 or 270 ? (jpeg.Height, jpeg.Width) : (jpeg.Width, jpeg.Height);
        Assert.AreEqual(rotation, jpeg.Rotation);
        Assert.AreEqual(jpeg.FullWidth < jpeg.FullHeight, width < height);
    }

    /// <summary>A high-res body's screen-sized JPEG is under a quarter of its width, but it stands in for the image:
    /// decode off shows it rather than developing. FLY_RAW_MODERN_DIR: the raw.pixls.us corpus (raw_modern).</summary>
    [TestMethod]
    [DataRow(@"Sony_ILCE-7RM3\DSC03791.ARW", 1616u)]
    [DataRow(@"Sony_ILCE-7RM4\DSC00395.ARW", 1616u)]
    [DataRow(@"Panasonic_DC-S5\dc-s5_hr_96MP.RW2", 1920u)]
    public async Task ScreenSizedJpeg_StandsInForAHighResRaw(string file, uint width)
    {
        var jpeg = await HqEmbedded("FLY_RAW_MODERN_DIR", file);
        Assert.AreEqual(width, jpeg.Width);
    }

    // The HQ embedded pick of a file in the folder the variable names: its rotation, the full size, and its decoded
    // size, after the JPEG's own EXIF orientation as the app's decoders apply it.
    private static async Task<(int Rotation, int FullWidth, int FullHeight, uint Width, uint Height)> HqEmbedded(
        string variable, string file)
    {
        string? dir = Environment.GetEnvironmentVariable(variable);
        if (dir is null) Assert.Inconclusive($"{variable} not set");
        using var jpeg = NativeRawWrapper.Embedded(Path.Combine(dir, file), 1 << 20);
        Assert.IsNotNull(jpeg);
        using var stream = jpeg.Open();
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream.Stream);
        return (jpeg.Rotation, jpeg.FullWidth, jpeg.FullHeight, decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
    }

    private void CheckGeometry(string path, int width, int height)
    {
        var full = Develop(path, 0);
        var half = Develop(path, 800);
        using var jpeg = NativeRawWrapper.Embedded(path, 800);
        var fullSize = OrientedSize(full);
        var halfSize = OrientedSize(half);
        TestContext.WriteLine($"{Path.GetFileName(path)}: full {fullSize}, half {halfSize}, " +
            $"develop reports ({full.fullWidth}, {full.fullHeight}), " +
            $"embedded reports ({jpeg?.FullWidth}, {jpeg?.FullHeight}).");

        Assert.AreEqual((width, height), fullSize, path);
        Assert.AreEqual(fullSize, (full.fullWidth, full.fullHeight), "Full develop metadata");
        Assert.AreEqual(fullSize, (half.fullWidth, half.fullHeight), "Half-size develop metadata");
        Assert.IsNotNull(jpeg, "The fixture must have a usable JPEG.");
        Assert.AreEqual(fullSize, (jpeg.FullWidth, jpeg.FullHeight), "Embedded preview metadata");

        double heightError = Math.Abs(halfSize.Height - (double)halfSize.Width * height / width);
        Assert.IsTrue(heightError <= 1, $"Half-size aspect error {heightError:F3} px for {path}");
    }

    private static NativeRawBridge.RawImage Develop(string path, int maxSide)
    {
        var rc = NativeRawBridge.fly_raw_develop(path, maxSide, IntPtr.Zero, out var image);
        NativeRawBridge.fly_raw_free(image.pixels);
        Assert.AreEqual(RawError.Ok, rc, path);
        return image;
    }

    private static (int Width, int Height) OrientedSize(NativeRawBridge.RawImage image) =>
        image.rotation is 90 or 270 ? (image.height, image.width) : (image.width, image.height);
}
