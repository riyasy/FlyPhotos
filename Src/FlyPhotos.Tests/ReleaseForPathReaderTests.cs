using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace FlyPhotos.Tests;

/// <summary>
/// A reader that opens the file by path must go through ImageFile.ReleaseForPathReader (via FromPath), which closes
/// our stream and drops cached bytes first. Checked against Decoders.cs source so a new decoder is caught without running it.
/// </summary>
[TestClass]
public sealed class ReleaseForPathReaderTests
{
    private static string DecodersSource([CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "FlyPhotos", "Display", "ImageReading", "Decoders.cs"));

    [TestMethod]
    public void No_decoder_descriptor_passes_file_Path_directly()
    {
        var source = DecodersSource();
        var fromPathCount = Regex.Matches(source, @"(PreviewDecoder|HqDecoder)\.FromPath\(").Count;
        Assert.IsTrue(fromPathCount >= 14, $"Expected >=14 FromPath decoders in Decoders.cs, found {fromPathCount}");

        var directPathRefs = Regex.Matches(source, @"\bfile\.Path\b").Select(m => m.Value).ToList();
        CollectionAssert.AreEqual(new List<string>(), directPathRefs);
    }
}
