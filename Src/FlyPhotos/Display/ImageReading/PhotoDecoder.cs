#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Services;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI;
using Windows.Foundation;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Where the display pipeline (the controller and the prefetch cache) gets its images: decodes, the disk cache and
/// the shared indicator items. Every load returns at once and decodes off the calling thread; what it returns carries
/// its lease, for the caller to store in the photo's <see cref="DisplaySlots"/> or release. Tests use a scripted one.
/// </summary>
internal interface IPhotoDecoder
{
    /// <summary>Opens the disk cache ahead of the first lookup. The startup thread, before the listing.</summary>
    void WarmUp();

    /// <summary>
    /// The first photo's fast path, which may bring the HQ straight away; stores what it loads in the photo. True when
    /// a preview was stored and the HQ is still to load.
    /// </summary>
    Task<bool> LoadFirstPreview(Photo photo);

    /// <summary>
    /// The HQ item. Null when an oversized image is not allowed here (<paramref name="allowLarge"/> false: prefetching
    /// a neighbour) or its decode was cancelled (<paramref name="ct"/>). A decoder that reports a failure returns the
    /// error item; one that throws is the caller's to handle.
    /// </summary>
    Task<HqDisplayItem?> LoadHq(Photo photo, bool allowLarge, CancellationToken ct);

    /// <summary>
    /// The preview outcome: loaded bitmap, hand-off to the heavy lane, deferred to HQ (too large to resize), or failed.
    /// <paramref name="maxCost"/> selects the light lane or heavy follow-up lane; <paramref name="ct"/> stops a RAW develop.
    /// </summary>
    Task<PreviewOutcome> LoadPreview(Photo photo, PreviewCost maxCost, PreviewHint hint, CancellationToken ct);

    /// <summary>True when <paramref name="size"/> exceeds the GPU's maximum bitmap dimension.</summary>
    bool IsOversized(ImageSize size);

    /// <summary>
    /// Creates an independent &lt;= 800 px preview bitmap from a loaded HQ item under its own lease (used to backfill
    /// photos whose preview resize was deferred to HQ). Returns null when the HQ has no bitmap, was freed, or fails.
    /// </summary>
    PreviewDisplayItem? TryCreatePreviewFromHq(HqDisplayItem hq);

    /// <summary>Writes a preview to the disk cache under its own lease (it may be released meanwhile).</summary>
    Task PutPreviewInDiskCache(string path, PreviewDisplayItem preview, int width, int height);

    /// <summary>The placeholder shown while nothing is loaded. Shared, never freed: needs no lease.</summary>
    DisplayItem LoadingIndicator { get; }

    /// <summary>The error screen for an HQ decode that threw. Shared bitmap, never freed.</summary>
    HqDisplayItem HqFailed();

    /// <summary>The error screen for a preview decode that threw. Shared bitmap, never freed.</summary>
    PreviewDisplayItem PreviewFailed();
}

/// <summary>
/// The real <see cref="IPhotoDecoder"/>: <see cref="ImagePipeline"/> and the SQLite disk cache. Stateless apart
/// from the device, so any number of loads may run at once on the thread pool; the prefetch cache's job limits decide
/// how many do. See <see cref="IPhotoDecoder"/> for what each member does.
/// </summary>
internal sealed class PhotoDecoder : IPhotoDecoder
{
    // The main canvas's Win2D device: every bitmap is created on it, so the canvas can draw it directly.
    private readonly ICanvasResourceCreatorWithDpi _device;

    /// <param name="device">The main canvas's device.</param>
    public PhotoDecoder(ICanvasResourceCreatorWithDpi device)
    {
        _device = device;
        ImagePipeline.Initialize(device); // the indicators are made lazily, once the device is up
    }

    // Touching the instance opens the SQLite database.
    public void WarmUp() => _ = DiskCacherWithSqlite.Instance;

    // The special first-photo path may bring the HQ straight away (a small file is decoded in full at once).
    public async Task<bool> LoadFirstPreview(Photo photo)
    {
        var outcome = await Task.Run(() => ImagePipeline.LoadFirstPhotoAsync(_device, photo.FilePath));
        if (outcome.IsOversized) photo.Slots.KnownOversized = true;
        switch (outcome.Kind)
        {
            case FirstLoadKind.PreviewLoaded:
                photo.Slots.TryAttachPreview((PreviewDisplayItem)outcome.Item!);
                return true;
            case FirstLoadKind.DeferToTiledHq:
                return true;
            case FirstLoadKind.HqLoaded:
            case FirstLoadKind.Failed:
                photo.Slots.TryAttachHq((HqDisplayItem)outcome.Item!);
                return false;
            default:
                return false;
        }
    }

    // Thread pool. Goes straight to the tiled reader when the photo is already known to be too large for the GPU.
    public Task<HqDisplayItem?> LoadHq(Photo photo, bool allowLarge, CancellationToken ct) => Task.Run(async () =>
    {
        var slots = photo.Slots;
        var outcome = await ImagePipeline.LoadHqAsync(_device, photo.FilePath,
            slots.IsKnownOversized(_device.Device.MaximumBitmapSizeInPixels), allowLarge, ct);
        if (outcome.IsOversized) slots.KnownOversized = true; // a deferred neighbour skips the doomed normal decode next time
        if (outcome.Item is TiledHqDisplayItem tiled) await HealCachedPreviewSize(photo, tiled);
        return outcome.Item;
    });

    public Task<PreviewOutcome> LoadPreview(Photo photo, PreviewCost maxCost, PreviewHint hint = default,
        CancellationToken ct = default) =>
        Task.Run(() => ImagePipeline.LoadPreviewAsync(_device, photo.FilePath, maxCost, hint, ct));

    public bool IsOversized(ImageSize size) => size.IsOversized(_device.Device.MaximumBitmapSizeInPixels);

    public PreviewDisplayItem? TryCreatePreviewFromHq(HqDisplayItem hq)
    {
        if (hq.Bitmap is not { } src || hq.IsErrorOrUndefined() || !hq.TryAcquire()) return null;
        try
        {
            int fullW, fullH;
            if (hq is TiledHqDisplayItem tiled)
            {
                fullW = tiled.Pyramid.FullWidth;
                fullH = tiled.Pyramid.FullHeight;
            }
            else
            {
                fullW = (int)src.SizeInPixels.Width;
                fullH = (int)src.SizeInPixels.Height;
                if (hq.Rotation is 90 or 270) (fullW, fullH) = (fullH, fullW);
            }

            var (w, h) = WicFrame.Fit(src.SizeInPixels.Width, src.SizeInPixels.Height, WicFrame.PreviewMaxSize);
            // Own an independent GPU bitmap so evicting TiledHqDisplayItem (and its Overview) never frees the preview.
            var target = new CanvasRenderTarget(_device.Device, w, h, 96);
            try
            {
                using var clamped = new BorderEffect
                {
                    Source = src,
                    ExtendX = CanvasEdgeBehavior.Clamp,
                    ExtendY = CanvasEdgeBehavior.Clamp
                };
                // Clear before source-over draw (Direct2D render targets aren't guaranteed zeroed), and avoid
                // HighQualityCubic's intermediate surfaces when downscaling a huge static HQ to 800 px.
                var interpolation = (long)src.SizeInPixels.Width * src.SizeInPixels.Height > 4096L * 4096L
                    ? CanvasImageInterpolation.MultiSampleLinear
                    : CanvasImageInterpolation.HighQualityCubic;
                using (var ds = target.CreateDrawingSession())
                {
                    ds.Clear(Colors.Transparent);
                    ds.DrawImage(clamped, new Rect(0, 0, w, h), src.Bounds, 1, interpolation);
                }
                return new PreviewDisplayItem(target, Origin.Disk, new ImageMetadata(fullW, fullH), hq.Rotation);
            }
            catch
            {
                target.Dispose();
                return null;
            }
        }
        finally
        {
            hq.Release();
        }
    }

    public Task PutPreviewInDiskCache(string path, PreviewDisplayItem preview, int width, int height) =>
        Task.Run(() => PutInDiskCache(path, preview, width, height));

    // The shared indicator items, made once by ImagePipeline.
    public DisplayItem LoadingIndicator => ImagePipeline.GetLoadingIndicator();
    public HqDisplayItem HqFailed() => ImagePipeline.GetHqFailedIndicator();
    public PreviewDisplayItem PreviewFailed() => ImagePipeline.GetPreviewFailedIndicator();

    /// <summary>
    /// Older builds cached a failed large image's preview with the error icon's size as the photo's size,
    /// which fools size-based routing and the initial fit. Rewrite that entry with the real size.
    /// </summary>
    // One-off migration for disk-cache entries written before large-image support; delete once
    // those builds are a few releases old (a stale entry otherwise only costs a wrong first fit).
    private static async Task HealCachedPreviewSize(Photo photo, TiledHqDisplayItem tiled)
    {
        if (photo.Slots.Preview is not { Origin: Origin.DiskCache, Bitmap: not null } p) return;
        int w = tiled.Pyramid.FullWidth, h = tiled.Pyramid.FullHeight;
        if (p.Metadata is { } m && (int)Math.Round(m.FullWidth) == w && (int)Math.Round(m.FullHeight) == h) return;
        await PutInDiskCache(photo.FilePath, p, w, h);
    }

    // Thread pool. Encodes and stores the preview under its own lease: the prefetch cache may unload the preview while
    // the write runs, and the lease keeps the bitmap alive until the write is done.
    private static async Task PutInDiskCache(string path, PreviewDisplayItem preview, int width, int height)
    {
        if (!preview.TryAcquire()) return; // already released
        try { await DiskCacherWithSqlite.Instance.PutInCache(path, preview.Bitmap, width, height, preview.Rotation); }
        finally { preview.Release(); }
    }
}
