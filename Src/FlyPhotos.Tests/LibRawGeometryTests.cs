using FlyPhotos.Infra.Interop;

namespace FlyPhotos.Tests;

[TestClass]
public class LibRawGeometryTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("Fujifilm_FinePixE550_RAW_FUJI_E550.RAF", 2894, 2177)]
    [DataRow("Fujifilm_FinePixS5Pro_2018_06150003.RAF", 3008, 2013)]
    [DataRow("Nikon_D1X_DSC_0494.NEF", 4024, 2648)]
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
        CheckGeometry(Path.Combine(dir, "a6400_srgb_landscape.arw"), 6000, 4000);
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
