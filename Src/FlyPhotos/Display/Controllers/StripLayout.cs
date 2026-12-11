using System;
using FlyPhotos.Display.Canvas;

namespace FlyPhotos.Display.Controllers;

/// <summary>The thumbnail strip's layout and slide rules, as pure math. No Composition: tested headless.</summary>
internal static class StripLayout
{
    // Tiles kept beyond the viewport, so motion reveals drawn tiles before the next refresh.
    public const int SlideBufferBoxes = 12;

    /// <summary>Tiles each side of the centre that can show in <paramref name="width"/>, plus a partial one.</summary>
    public static int VisibleRadius(double width, int boxSize) => (int)Math.Ceiling(width / (2 * boxSize)) + 1;

    // A slide can travel the visible width, so the buffer must cover that far ahead.
    public static int SlideBuffer(int visibleRadius) => Math.Max(SlideBufferBoxes, visibleRadius + 2);

    /// <summary>Tiles kept each side of the centre: the visible ones, plus the slide buffer while animating.</summary>
    public static int Reach(int visibleRadius, bool animate) =>
        visibleRadius + (animate ? SlideBuffer(visibleRadius) : 0);

    /// <summary>
    /// Whether to lay the row out again around <paramref name="position"/> instead of sliding: the keys changed, the jump
    /// is longer than the visible half, or the row would show tiles beyond the buffer.
    /// </summary>
    /// <param name="rowOffset">The row's offset now, in DIPs; <c>(origin - destination) * boxSize</c> at rest.</param>
    public static bool NeedsReset(bool sameKeys, int position, int origin, int destination, float rowOffset,
        int boxSize, int visibleRadius) =>
        !sameKeys ||
        Math.Abs(position - destination) > visibleRadius ||
        Math.Abs(position - origin + rowOffset / boxSize) > SlideBuffer(visibleRadius) - 2;

    /// <summary>The row position under <paramref name="x"/>, a DIP offset from the strip's left edge.</summary>
    public static int HitPosition(double x, double stripWidth, float rowOffset, int boxSize, int origin) =>
        origin + (int)Math.Floor((x - stripWidth / 2 - rowOffset) / boxSize + 0.5);

    /// <summary>Rounds a DIP offset to the nearest whole physical pixel, so a 1:1 tile isn't smoothed across two.</summary>
    public static float SnapToPixels(float dip, float pixelScale) => MathF.Round(dip * pixelScale) / pixelScale;

    /// <summary>A tile surface's side in pixels, so the compositor shows it 1:1.</summary>
    public static int SurfacePixels(float tileSize, float pixelScale) =>
        Math.Max(1, (int)Math.Ceiling(tileSize * pixelScale));

    /// <summary>
    /// A spring's path from <paramref name="position"/> and <paramref name="velocity"/> toward 0, sampled at
    /// <paramref name="samples"/> even steps over <paramref name="duration"/>; the last value is exactly 0. The
    /// compositor plays these as keyframes.
    /// </summary>
    public static float[] SpringPath(float position, float velocity, TimeSpan duration, int samples)
    {
        var spring = new SpringAxis { Position = position, Velocity = velocity };
        var path = new float[samples + 1];
        path[0] = spring.Position;
        float dt = (float)duration.TotalSeconds / samples;
        for (int i = 1; i < samples; i++)
        {
            spring.Step(0, dt);
            path[i] = spring.Position;
        }
        return path;
    }
}
