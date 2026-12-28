using FlyPhotos.Core.Model;

namespace FlyPhotos.Tests.Display;

[TestClass]
public sealed class PhotoTests
{
    [TestMethod]
    [DataRow(".png", true)]
    [DataRow(".apng", true)]
    [DataRow(".gif", true)]
    [DataRow(".webp", true)]
    [DataRow(".tif", true)]
    [DataRow(".tiff", true)]
    [DataRow(".ico", true)]
    [DataRow(".icon", true)]
    [DataRow(".svg", true)]
    [DataRow(".svgz", true)]
    [DataRow(".jxl", true)]
    [DataRow(".psd", true)]
    [DataRow(".psb", true)]
    [DataRow(".avif", true)]
    [DataRow(".avifs", true)]
    [DataRow(".heic", true)]
    [DataRow(".heics", true)]
    [DataRow(".heif", true)]
    [DataRow(".heifs", true)]
    [DataRow(".hif", true)]
    [DataRow(".dds", true)]
    [DataRow(".jpg", false)]
    [DataRow(".bmp", false)]
    public void Supports_transparency_follows_format_table(string ext, bool expected)
    {
        Assert.AreEqual(expected, new Photo($@"c:\f\sample{ext}").SupportsTransparency);
    }
}
