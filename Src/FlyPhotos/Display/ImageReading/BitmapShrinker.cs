#nullable enable
using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI;

namespace FlyPhotos.Display.ImageReading;

/// <summary>Shrinks a bitmap on the GPU: for previews made from a larger bitmap, and for the disk cache.</summary>
internal static class BitmapShrinker
{
    /// <summary>
    /// A new bitmap of its own with <paramref name="source"/> scaled to fit <paramref name="maxSize"/> on the longest
    /// side (never enlarged) and turned by <paramref name="rotation"/>. The caller disposes it.
    /// </summary>
    /// <param name="device">The device to create it on: the source's own.</param>
    /// <param name="source">The bitmap to shrink.</param>
    /// <param name="maxSize">The longest side allowed, in pixels.</param>
    /// <param name="rotation">Clockwise rotation in degrees: 0, 90, 180 or 270.</param>
    public static CanvasRenderTarget Shrink(CanvasDevice device, CanvasBitmap source, uint maxSize, int rotation = 0)
    {
        var px = source.SizeInPixels;
        bool quarterTurn = rotation is 90 or 270;
        var (width, height) = WicFrame.Fit(quarterTurn ? px.Height : px.Width, quarterTurn ? px.Width : px.Height, maxSize);

        // The bitmap draws at its size in DIPs; the 96-dpi target's DIPs are pixels.
        float w = (float)source.Size.Width, h = (float)source.Size.Height;
        var rotate = rotation switch
        {
            90 => Matrix3x2.CreateRotation(MathF.PI / 2) * Matrix3x2.CreateTranslation(h, 0),
            180 => Matrix3x2.CreateRotation(MathF.PI) * Matrix3x2.CreateTranslation(w, h),
            270 => Matrix3x2.CreateRotation(3 * MathF.PI / 2) * Matrix3x2.CreateTranslation(0, w),
            _ => Matrix3x2.Identity
        };
        // HighQualityCubic makes large intermediate surfaces when it shrinks a huge bitmap.
        var interpolation = (long)px.Width * px.Height > 4096L * 4096L
            ? CanvasImageInterpolation.MultiSampleLinear
            : CanvasImageInterpolation.HighQualityCubic;

        var target = new CanvasRenderTarget(device, width, height, 96);
        try
        {
            // Clamped edges: otherwise the filter blends transparency from outside the bitmap into the outermost
            // rows and columns (they come out darker once JPEG drops the alpha).
            using var clamped = new BorderEffect
            {
                Source = source, ExtendX = CanvasEdgeBehavior.Clamp, ExtendY = CanvasEdgeBehavior.Clamp
            };
            using var ds = target.CreateDrawingSession();
            ds.Clear(Colors.Transparent); // a new target isn't guaranteed to be empty
            // Each axis scaled to fill the target exactly: Fit rounds the short side, so one shared factor
            // can leave the last row or column only partly covered.
            ds.Transform = rotate * Matrix3x2.CreateScale(width / (quarterTurn ? h : w), height / (quarterTurn ? w : h));
            ds.DrawImage(clamped, 0, 0, source.Bounds, 1, interpolation);
            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }
}
