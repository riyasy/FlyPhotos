#nullable enable
using System;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Windows.Foundation;

namespace FlyPhotos.Display.Animators;

internal enum AfterFrame { Keep, Clear, Restore }

/// <summary>One animation frame: canvas bounds, display duration, post-frame disposal, and alpha blending.</summary>
internal readonly record struct PatchFrame(Rect Bounds, TimeSpan Delay, AfterFrame After, bool Blend);

/// <summary>A decoded patch ready to draw onto the compositor surface.</summary>
internal readonly record struct DecodedPatch(
    CanvasBitmap Bitmap,
    Rect SourceRect,
    bool OwnsBitmap,
    bool ReplaceWholeCanvas = false);

/// <summary>
/// Shared compositor and timeline for patch-based animators (GIF, PNG, WebP).
/// Caller serializes UpdateAsync (AnimatedImageRenderer._animatorLock).
/// </summary>
internal abstract class PatchAnimator : IAnimator
{
    public uint PixelWidth { get; }
    public uint PixelHeight { get; }
    public ICanvasImage Surface => _compositedSurface;
    public TimeSpan TimeToNextFrame { get; private set; }
    public TimeSpan LoopDuration { get; }

    internal bool HasBackupSurface => _previousFrameBackup != null;

    private readonly PatchFrame[] _frames;
    private readonly TimeSpan[] _frameCumulativeTime;
    private readonly Rect _canvasRect;
    private readonly CanvasRenderTarget _compositedSurface;
    private readonly CanvasRenderTarget? _previousFrameBackup;

    private int _currentFrameIndex = -1;
    private PatchFrame _previous; // After == Keep initially, matching the cleared surface

    protected PatchAnimator(
        ICanvasResourceCreatorWithDpi canvas,
        uint width,
        uint height,
        PatchFrame[] frames)
    {
        PixelWidth = width;
        PixelHeight = height;
        _canvasRect = new Rect(0, 0, width, height);
        _frames = frames;

        _frameCumulativeTime = new TimeSpan[frames.Length];
        var cumulative = TimeSpan.Zero;
        for (int i = 0; i < frames.Length; i++)
        {
            cumulative += frames[i].Delay;
            _frameCumulativeTime[i] = cumulative;
        }
        LoopDuration = cumulative;

        _compositedSurface = new CanvasRenderTarget(canvas, width, height, 96);
        try
        {
            bool needsBackup = Array.Exists(frames, static f => f.After == AfterFrame.Restore);
            _previousFrameBackup = needsBackup ? new CanvasRenderTarget(canvas, width, height, 96) : null;

            // A new render target holds undefined GPU memory; a transparent frame 0 would show it.
            using var ds = _compositedSurface.CreateDrawingSession();
            ds.Clear(Colors.Transparent);
        }
        catch
        {
            _previousFrameBackup?.Dispose();
            _compositedSurface.Dispose();
            throw;
        }
    }

    protected abstract Task<DecodedPatch> DecodeAsync(int index, PatchFrame frame);

    /// <summary>Subclasses release their own decode resources here.</summary>
    protected virtual void DisposeResources() { }

    public async Task UpdateAsync(TimeSpan totalElapsedTime)
    {
        if (LoopDuration == TimeSpan.Zero)
        {
            TimeToNextFrame = TimeSpan.MaxValue;
            return;
        }

        var elapsedInLoop = TimeSpan.FromTicks(totalElapsedTime.Ticks % LoopDuration.Ticks);
        int idx = Array.BinarySearch(_frameCumulativeTime, elapsedInLoop);
        int target = Math.Min(idx >= 0 ? idx + 1 : ~idx, _frames.Length - 1);

        if (target < _currentFrameIndex)
        {
            // Defer clearing _compositedSurface into frame 0's single drawing session so the render loop sees no flash.
            _currentFrameIndex = -1;
            _previous = new PatchFrame(_canvasRect, TimeSpan.Zero, AfterFrame.Clear, Blend: true);
        }

        for (int i = _currentFrameIndex + 1; i <= target; i++)
            await RenderFrameAsync(i);

        _currentFrameIndex = target;
        TimeToNextFrame = _frameCumulativeTime[target] - elapsedInLoop;
    }

    private async Task RenderFrameAsync(int frameIndex)
    {
        var frame = _frames[frameIndex];
        var decoded = await DecodeAsync(frameIndex, frame);
        using var owned = decoded.OwnsBitmap ? decoded.Bitmap : null;

        // Back up before opening _compositedSurface's session so the render loop never sees a half-disposed frame (#153).
        // Consecutive Restore frames reuse the existing snapshot; a pending Clear is punched out in the backup.
        if (frame.After == AfterFrame.Restore && _previous.After != AfterFrame.Restore)
        {
            using var backupDs = _previousFrameBackup!.CreateDrawingSession();
            backupDs.Clear(Colors.Transparent);
            backupDs.DrawImage(_compositedSurface, _canvasRect, _canvasRect);
            if (_previous.After == AfterFrame.Clear) ClearRect(backupDs, _previous.Bounds);
        }

        using (var ds = _compositedSurface.CreateDrawingSession())
        {
            if (_previous.After == AfterFrame.Clear)
            {
                ClearRect(ds, _previous.Bounds);
            }
            else if (_previous.After == AfterFrame.Restore)
            {
                // Full canvas: CanvasComposite.Copy clears everything outside its destination rect.
                ds.DrawImage(_previousFrameBackup!, _canvasRect, _canvasRect, 1.0f,
                    CanvasImageInterpolation.NearestNeighbor, CanvasComposite.Copy);
            }

            if (decoded.ReplaceWholeCanvas)
            {
                ds.Blend = CanvasBlend.Copy;
                ds.DrawImage(decoded.Bitmap, _canvasRect, decoded.SourceRect);
                ds.Blend = CanvasBlend.SourceOver;
            }
            else
            {
                // Clear first then SourceOver; CanvasBlend.Copy would punch holes where patch alpha < 255.
                if (!frame.Blend) ClearRect(ds, frame.Bounds);
                ds.DrawImage(decoded.Bitmap, frame.Bounds, decoded.SourceRect);
            }
        }

        _previous = frame;
    }

    private static void ClearRect(CanvasDrawingSession ds, Rect rect)
    {
        ds.Blend = CanvasBlend.Copy;
        ds.FillRectangle(rect, Colors.Transparent);
        ds.Blend = CanvasBlend.SourceOver;
    }

    public void Dispose()
    {
        DisposeResources();
        _previousFrameBackup?.Dispose();
        _compositedSurface.Dispose();
        GC.SuppressFinalize(this);
    }
}
