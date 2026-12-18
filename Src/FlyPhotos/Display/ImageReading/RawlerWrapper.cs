#nullable enable
using System;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// High-level wrapper around the Rust rawler_bridge DLL.
/// P/Invoke declarations live in <see cref="NativeRustBridge"/>; this class contains
/// only managed orchestration logic.
/// </summary>
internal static class RawlerWrapper
{
    /// <summary>
    /// Uploads an unmanaged Rust pixel buffer into a Win2D <see cref="CanvasBitmap"/>
    /// and unconditionally frees the buffer afterwards.
    /// </summary>
    private static CanvasBitmap? CreateBitmapAndFree(ICanvasResourceCreatorWithDpi ctrl, nint ptr, int width, int height,
        ColorTransform? color)
    {
        using var image = NativeImage.FromRust(ptr, width, height);
        try
        {
            if (image != null) color?.Apply(image.Pixels, width, height, ColorTransform.Layout.StraightRgba);
            return image?.ToBitmap(ctrl);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Shared internal logic to extract the embedded JPEG preview and related metadata from a RAW file.
    /// </summary>
    private static (bool success, CanvasBitmap? bitmap, int rotation, int primaryWidth, int primaryHeight)
        LoadEmbeddedPreview(ICanvasResourceCreatorWithDpi ctrl, string inputPath, bool colorManaged = false)
    {
        nint ptr = NativeRustBridge.rawler_get_embedded_preview_from_raw(
            inputPath, out var width, out var height,
            out var rotation, out var primaryWidth, out var primaryHeight);

        var color = colorManaged && ptr != 0 ? ColorManagement.ForRawPreview(inputPath) : null;
        var bitmap = CreateBitmapAndFree(ctrl, ptr, width, height, color);

        return bitmap != null
            ? (true, bitmap, rotation, primaryWidth, primaryHeight)
            : (false, null, 0, 0, 0);
    }

    /// <summary>
    /// Extracts the embedded JPEG preview from a RAW file if available.
    /// </summary>
    public static PreviewDisplayItem? GetEmbeddedPreview(ICanvasResourceCreatorWithDpi ctrl, string inputPath)
    {
        var (success, bitmap, rotation, pWidth, pHeight) = LoadEmbeddedPreview(ctrl, inputPath);
        if (!success || bitmap == null) return null;

        var metadata = new ImageMetadata(pWidth, pHeight);
        return new PreviewDisplayItem(bitmap, Origin.Disk, metadata, rotation);
    }

    /// <summary>
    /// Fully decodes a RAW file into a high-quality render; null if it can't.
    /// Falls back to the embedded preview if high-quality decoding is disabled in settings.
    /// </summary>
    public static HqDisplayItem? GetHq(ICanvasResourceCreatorWithDpi ctrl, string inputPath)
    {
        // Skip full decode when the user has opted for preview-only mode.
        if (!AppConfig.Settings.DecodeRawData)
        {
            var (success, bitmap, rotation1, _, _) = LoadEmbeddedPreview(ctrl, inputPath, colorManaged: true);
            if (success && bitmap != null)
                return new StaticHqDisplayItem(bitmap, Origin.Disk, rotation1);

            // Rawler can't decode a Canon HDR CR3's HEVC previews.
            if (NativeRawReader.GetHevcHq(ctrl, inputPath) is { } hevc) return hevc;
        }

        nint ptr = NativeRustBridge.rawler_render_raw(inputPath, out var width, out var height, out var rotation2);
        // Rawler renders to sRGB.
        var canvasBitmap = CreateBitmapAndFree(ctrl, ptr, width, height, ColorManagement.FromSrgb);
        return canvasBitmap != null ? new StaticHqDisplayItem(canvasBitmap, Origin.Disk, rotation2) : null;
    }
}