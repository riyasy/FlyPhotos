using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Services;

namespace FlyPhotos.Tests;

[TestClass]
public sealed class NativeRawTests
{
    [TestMethod]
    public void Extension_list_matches_the_dll() =>
        CollectionAssert.AreEqual(NativeRawWrapper.NativeExtensions(), NativeRawWrapper.Extensions);

    [TestMethod]
    public void Rawler_snapshot_matches_the_crate() =>
        CollectionAssert.AreEquivalent(
            CodecDiscovery.GetRawlerSupportedExtensions().Where(e => e != ".x3f").ToList(),
            CodecDiscovery.RawlerSupportedFormatsSnapshot);

    // The installers may list more than these, so an extension dropped from a reader can't be caught here.
    [TestMethod]
    public void Installers_associate_every_raw_and_known_extension()
    {
        var manifest = Extensions("FlyPhotos/Package.appxmanifest", @"<uap:FileType>([^<]+)<");
        var wxs = File.ReadAllText(SrcPath("FlyPhotosSetup/Registry.wxs"));
        var supported = Matches(wxs, @"Key=""SupportedTypes"" Name=""([^""]+)""");
        var associated = Matches(wxs, @"Key=""FileAssociations"" Name=""([^""]+)""");

        Assert.IsTrue(manifest.Count > 50, "manifest FileTypes not found; the regex needs updating");
        CollectionAssert.AreEquivalent(manifest, supported, "Package.appxmanifest vs Registry.wxs SupportedTypes");
        CollectionAssert.AreEquivalent(manifest, associated, "Package.appxmanifest vs Registry.wxs FileAssociations");
        CollectionAssert.IsSubsetOf(NativeRawWrapper.Extensions, manifest, "a RAW extension missing from the installers");
        CollectionAssert.IsSubsetOf(ImageFormats.Extensions.ToList(), manifest, "a format's extension missing from the installers");
    }

    private static List<string> Extensions(string path, string pattern) => Matches(File.ReadAllText(SrcPath(path)), pattern);

    private static List<string> Matches(string text, string pattern) =>
        Regex.Matches(text, pattern).Select(m => m.Groups[1].Value.ToLowerInvariant()).ToList();

    private static string SrcPath(string relative, [CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", relative);
}
