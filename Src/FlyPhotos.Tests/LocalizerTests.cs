using FlyPhotos.Infra.Localization;

namespace FlyPhotos.Tests;

[TestClass]
public sealed class LocalizerTests
{
    [TestMethod]
    [DataRow("pt-BR", "pt-BR")]
    [DataRow("pt-PT", "pt-PT")]
    [DataRow("pt-AO", "pt-PT")]
    [DataRow("zh-TW", "zh-TW")]
    [DataRow("zh-HK", "zh-TW")]
    [DataRow("zh-Hant-TW", "zh-TW")]
    [DataRow("zh-Hant-HK", "zh-TW")]
    [DataRow("zh-CN", "zh-CN")]
    [DataRow("zh-SG", "zh-CN")]
    [DataRow("zh-Hans-CN", "zh-CN")]
    [DataRow("zh-Hans-HK", "zh-CN")]
    [DataRow("de-AT", "de-DE")]
    [DataRow("zh-TW-u-ca-roc", "zh-TW")]
    [DataRow("zh-Hans-TW", "zh-CN")]
    [DataRow("ZH-hant", "zh-TW")]
    [DataRow("PT-ao", "pt-PT")]
    [DataRow("fil-PH", null)] // not Finnish
    [DataRow("FIL-PH", null)]
    public void The_first_launch_language_is_the_closest_supported_one(string windows, string? expected) =>
        Assert.AreEqual(expected, Localizer.Match(windows));
}
