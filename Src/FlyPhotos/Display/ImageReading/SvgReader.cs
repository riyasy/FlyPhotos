#nullable enable
using System;
using System.Text;
using System.Threading.Tasks;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Infra.Utils;
using Microsoft.Graphics.Canvas;
using NLog;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Reads SVGs for the decoder chain: a GPU scene (<see cref="SvgScene"/>, drawn as vectors) when the file can
/// be drawn that way, otherwise resvg's CPU raster from the same parse (both from fly_rust_bridge).
/// </summary>
internal static partial class SvgReader
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private const int PreviewMaxDimension = 800;

    /// <summary>The longer side of an SVG that doesn't keep its own size, and of any SVG drawn to a bitmap.</summary>
    public const int HqMaxDimension = 2000;

    /// <summary>An SVG up to this on its longer side keeps its own size, so an icon opens like a small photo.</summary>
    public const int MaxOwnSize = 512;

    /// <summary>
    /// The preview: the SVG rasterised to 800 px on the longer side, on the GPU when the scene can be built,
    /// otherwise by resvg on the CPU. Its metadata reports the HQ's size.
    /// </summary>
    public static async Task<PreviewDisplayItem?> GetResized(ICanvasResourceCreatorWithDpi ctrl, string inputPath)
    {
        var (lease, bmp) = await LoadScene(ctrl, inputPath, PreviewMaxDimension);
        using (lease)
        {
            if (lease != null) bmp = RasterizeOrRender(ctrl, lease.Scene, inputPath);
            if (bmp == null) return null;
            var (width, height) = lease != null ? ReportedSize(lease.Scene) : HqBitmapSize(bmp.SizeInPixels);
            return new PreviewDisplayItem(bmp, Origin.Disk, new ImageMetadata(width, height));
        }
    }

    /// <summary>The size of the HQ bitmap resvg will draw, from its preview: it doesn't say what size the SVG declares.</summary>
    private static (double Width, double Height) HqBitmapSize(BitmapSize preview)
    {
        var scale = (double)HqMaxDimension / Math.Max(preview.Width, preview.Height);
        return (Math.Round(preview.Width * scale), Math.Round(preview.Height * scale));
    }

    /// <summary>
    /// The full-quality item: an <see cref="SvgHqDisplayItem"/> (GPU scene, redrawn as vectors at any zoom)
    /// when the scene can be built, otherwise a 2000 px resvg bitmap as a <see cref="StaticHqDisplayItem"/>.
    /// </summary>
    public static async Task<HqDisplayItem?> GetHq(ICanvasResourceCreatorWithDpi ctrl, string inputPath)
    {
        // GPU path: the scene is kept and drawn as vectors by the renderer; nothing is drawn here.
        var (lease, bmp) = await LoadScene(ctrl, inputPath, HqMaxDimension);
        if (lease != null)
        {
            var (w, h) = ReportedSize(lease.Scene);
            return new SvgHqDisplayItem(Origin.Disk, lease, w, h);
        }
        return bmp == null ? null : new StaticHqDisplayItem(bmp, Origin.Disk);
    }

    /// <summary>
    /// The size 100% shows: up to <see cref="MaxOwnSize"/> the SVG's own (width and height, else the viewBox), not
    /// rounded, as the image is cut to it; else fitted to <see cref="HqMaxDimension"/>.
    /// </summary>
    private static (double Width, double Height) ReportedSize(SvgScene scene)
    {
        if (Math.Max(scene.Width, scene.Height) <= MaxOwnSize) return (scene.Width, scene.Height);
        var (width, height, _) = scene.FitTo(HqMaxDimension);
        return (width, height);
    }

    /// <summary>
    /// Reads and parses the SVG once. Returns a lease on a GPU scene (owned by the caller), or, when the file uses
    /// something the GPU path can't draw yet, resvg's raster fitted to <paramref name="maxDimension"/> from the
    /// same parse. If building the scene throws, resvg renders the file instead (a second read, but rare). Both
    /// null if the file can't be read or parsed (resvg would fail on the same parse).
    /// </summary>
    private static async Task<(SvgScene.Lease? Scene, CanvasBitmap? Bitmap)> LoadScene(
        ICanvasResourceCreatorWithDpi ctrl, string inputPath, int maxDimension)
    {
        nint ptr = NativeRustBridge.svg_build_scene(inputPath, maxDimension, out int len);
        if (ptr == nint.Zero || len <= 0)
        {
            Logger.Warn("SVG could not be read or parsed: {InputPath}", inputPath);
            return (null, null);
        }
        var built = false;
        try
        {
            if (!IsStream(ctrl, inputPath, maxDimension, ptr, len, out var raster)) return (null, raster);
            // The scene is read in place from the reply, which is freed only once the load is done.
            var lease = await SvgScene.LoadAsync(ctrl, ptr + 2, len - 2);
            built = true;
            return (lease, null);
        }
        catch (Exception ex) when (!built)
        {
            Logger.Error(ex, "SVG scene build failed, using the resvg bitmap: {InputPath}", inputPath);
        }
        finally
        {
            NativeRustBridge.free_rust_buffer(ptr, (nuint)(uint)len);
        }
        return (null, RenderSvg(ctrl, inputPath, maxDimension));
    }

    /// <summary>
    /// Reads svg_build_scene's reply at <paramref name="ptr"/>: true when it holds a draw stream this build can
    /// read (from <c>ptr + 2</c>, after the status and version bytes). Otherwise <paramref name="raster"/> is
    /// resvg's bitmap: the one in the reply (status 1), or a fresh render when the stream version doesn't match.
    /// </summary>
    private static unsafe bool IsStream(ICanvasResourceCreatorWithDpi ctrl, string inputPath, int maxDimension,
        nint ptr, int len, out CanvasBitmap? raster)
    {
        raster = null;
        var data = new ReadOnlySpan<byte>((void*)ptr, len);
        if (data[0] == 0)
        {
            if (len > 1 && data[1] == SvgScene.StreamVersion) return true;
            // A fly_rust_bridge.dll out of step with this build: its stream can't be read safely.
            Logger.Error("SVG scene stream version {Version} from fly_rust_bridge, expected {Expected}; using resvg: {InputPath}",
                len > 1 ? data[1] : -1, SvgScene.StreamVersion, inputPath);
            raster = RenderSvg(ctrl, inputPath, maxDimension);
            return false;
        }

        int w = BitConverter.ToInt32(data[1..]), h = BitConverter.ToInt32(data[5..]);
        var pixels = data.Slice(9, w * h * 4);
        Logger.Info("SVG GPU path not used for {InputPath}: {Reason}", inputPath, Encoding.UTF8.GetString(data[(9 + pixels.Length)..]));
        raster = CreateBitmap(ctrl, pixels, w, h, inputPath);
        return false;
    }

    /// <summary>The preview bitmap: the scene drawn on the GPU at 800 px, or resvg's if that throws.</summary>
    private static CanvasBitmap? RasterizeOrRender(ICanvasResourceCreatorWithDpi ctrl, SvgScene scene, string inputPath)
    {
        try
        {
            return scene.Rasterize(PreviewMaxDimension, AppConfig.Settings.ImageScalingQuality.ToCanvasInterpolation(false));
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "SVG GPU rasterize failed, using the resvg bitmap: {InputPath}", inputPath);
            return RenderSvg(ctrl, inputPath, PreviewMaxDimension);
        }
    }

    /// <summary>
    /// Calls the Rust resvg_render_svg entry point, uploads the resulting RGBA8 pixels into a
    /// <see cref="CanvasBitmap"/>, and unconditionally frees the native buffer — mirroring the contract in
    /// <see cref="RawlerWrapper"/>.
    /// </summary>
    private static CanvasBitmap? RenderSvg(ICanvasResourceCreatorWithDpi ctrl, string inputPath, int maxDimension)
    {
        nint pixelPtr = NativeRustBridge.resvg_render_svg(inputPath, maxDimension, out int width, out int height);
        if (pixelPtr == nint.Zero || width <= 0 || height <= 0)
        {
            Logger.Warn("Rust failed to render SVG or returned empty dimensions: {InputPath}", inputPath);
            // pixelPtr is either null or unusable — nothing to free.
            return null;
        }

        using var image = NativeImage.FromRust(pixelPtr, width, height)!;
        return CreateBitmap(ctrl, image.Pixels, width, height, inputPath);
    }

    /// <summary>
    /// Uploads premultiplied RGBA8 <paramref name="pixels"/> (from a Rust buffer the caller frees) into a
    /// <see cref="CanvasBitmap"/>; null on failure, logged.
    /// </summary>
    private static CanvasBitmap? CreateBitmap(ICanvasResourceCreatorWithDpi ctrl, ReadOnlySpan<byte> pixels, int width, int height, string inputPath)
    {
        try
        {
            return PixelUpload.CreateBitmap(ctrl, pixels, width, height, DirectXPixelFormat.R8G8B8A8UIntNormalized);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to create CanvasBitmap from SVG render: {InputPath}", inputPath);
            return null;
        }
    }
}
