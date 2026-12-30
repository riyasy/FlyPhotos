#nullable enable
using System;
using System.IO;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Services;

namespace FlyPhotos.Core.Model;

/// <summary>
/// One photo in the list: its file and what its format implies, plus its decoded <see cref="Slots"/>.
/// Decoding lives in <c>PhotoDecoder</c>. The list and the canvas know a photo by an int key (see <c>PhotoList</c>).
/// </summary>
internal sealed class Photo
{
    /// <summary>The file on disk. Changes only through <see cref="Rename"/>.</summary>
    public string FilePath { get; private set; }

    /// <summary>The decoded preview, HQ and thumbnail; filled and emptied by the prefetch cache.</summary>
    public DisplaySlots Slots { get; } = new();

    /// <summary>The format can carry alpha, so the canvas draws the checkered background behind it.</summary>
    public bool SupportsTransparency { get; }

    /// <summary>An SVG: drawn as vectors, and has no pixel size to show in the filename bar.</summary>
    public bool IsVector { get; }

    /// <summary>
    /// The longer side above which this photo opens at the fit, enlarged if needed (<c>ViewRules.OpensAtFit</c>).
    /// </summary>
    public int OpensAtFitAbove { get; }

    /// <summary>A camera RAW file: its HQ is reloaded when the RAW decode settings change.</summary>
    public bool IsRaw { get; }

    /// <summary>Derives the format flags from the extension of <paramref name="selectedFilePath"/>, once.</summary>
    public Photo(string selectedFilePath)
    {
        FilePath = selectedFilePath;
        string extension = Path.GetExtension(FilePath);
        var format = ImageFormats.FromExtension(extension);
        SupportsTransparency = format is ImageFormat.Png or ImageFormat.Gif
            or ImageFormat.Webp or ImageFormat.Tiff or ImageFormat.Ico or ImageFormat.Heif or ImageFormat.Avif
            or ImageFormat.Psd or ImageFormat.Svg or ImageFormat.Dds or ImageFormat.Jxl;
        OpensAtFitAbove = format switch
        {
            ImageFormat.Svg => SvgReader.MaxOwnSize,
            ImageFormat.Pdf => 0,
            _ => int.MaxValue
        };
        IsVector = format == ImageFormat.Svg;
        IsRaw = !string.IsNullOrEmpty(extension) && CodecDiscovery.Support.Raw(extension);
    }

    /// <summary>
    /// The file was renamed: the photo keeps its key and its loaded images. UI thread (the one that changes the list).
    /// </summary>
    /// <remarks>
    /// The extension is never changed by a rename (the UI keeps it fixed, and the folder watcher reports an
    /// extension change as remove + add), so the format-derived flags above stay valid.
    /// </remarks>
    public void Rename(string newFilePath) => FilePath = newFilePath;
}
