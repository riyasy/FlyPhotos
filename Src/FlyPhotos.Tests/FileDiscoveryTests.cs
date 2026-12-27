using FlyPhotos.Services;

namespace FlyPhotos.Tests;

/// <summary>Where the opened photo goes in the listing (an Explorer search can hold the same name twice).</summary>
[TestClass]
public sealed class FileDiscoveryTests
{
    [TestMethod]
    public void The_same_name_in_another_folder_is_not_the_opened_photo()
    {
        string[] listed = [@"C:\a\x.jpg", @"C:\b\x.jpg"];
        var (files, position) = FileDiscovery.PlaceSelectedFile(@"C:\B\X.jpg", listed);
        CollectionAssert.AreEqual(listed, files.ToArray());
        Assert.AreEqual(1, position);
    }

    [TestMethod]
    public void A_path_written_another_way_is_found_by_name()
    {
        string[] listed = [@"\\nas\photos\w.jpg", @"\\nas\photos\x.jpg"];
        var (files, position) = FileDiscovery.PlaceSelectedFile(@"Z:\x.jpg", listed);
        CollectionAssert.AreEqual(listed, files.ToArray());
        Assert.AreEqual(1, position);
    }

    [TestMethod]
    public void A_photo_missing_from_the_listing_is_added_and_replaces_nothing()
    {
        var (files, position) = FileDiscovery.PlaceSelectedFile(@"C:\b\new.jpg", [@"C:\a\1.jpg", @"C:\a\2.jpg"]);
        CollectionAssert.AreEqual(new[] { @"C:\b\new.jpg", @"C:\a\1.jpg", @"C:\a\2.jpg" }, files.ToArray());
        Assert.AreEqual(0, position);
    }
}
