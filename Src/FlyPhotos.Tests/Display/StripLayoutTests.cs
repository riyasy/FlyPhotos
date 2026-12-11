using FlyPhotos.Display.Canvas;
using FlyPhotos.Display.Controllers;

namespace FlyPhotos.Tests.Display;

/// <summary>The thumbnail strip's layout and slide rules: what is drawn, when it slides or snaps, and what a click hits.</summary>
[TestClass]
public sealed class StripLayoutTests
{
    private const int Box = 40;
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(600);
    private const int Samples = 24;

    [TestMethod]
    public void The_visible_radius_covers_the_whole_strip()
    {
        foreach (int box in new[] { 20, 40, 64, 200 })
            for (double width = 1; width <= 4000; width += 7)
            {
                int radius = StripLayout.VisibleRadius(width, box);
                // Tiles -radius..radius around a centred tile reach this far from the centre.
                Assert.IsTrue(radius * box - box / 2.0 >= width / 2, $"width {width}, box {box}");
            }
    }

    [TestMethod]
    public void The_slide_buffer_has_a_floor_and_grows_with_the_window()
    {
        Assert.AreEqual(StripLayout.SlideBufferBoxes, StripLayout.SlideBuffer(1));
        Assert.AreEqual(StripLayout.SlideBufferBoxes, StripLayout.SlideBuffer(StripLayout.SlideBufferBoxes - 2));
        Assert.AreEqual(52, StripLayout.SlideBuffer(50));
    }

    [TestMethod]
    public void Without_animation_only_the_visible_tiles_are_kept()
    {
        Assert.AreEqual(10, StripLayout.Reach(10, animate: false));
        Assert.AreEqual(10 + StripLayout.SlideBuffer(10), StripLayout.Reach(10, animate: true));
    }

    [TestMethod]
    public void A_new_photo_list_or_the_first_refresh_lays_the_row_out_again()
    {
        Assert.IsTrue(StripLayout.NeedsReset(sameKeys: false, 5, 5, 5, 0, Box, 10));
        // After ResetPosition the old coordinates are -1 and the keys are gone.
        Assert.IsTrue(StripLayout.NeedsReset(sameKeys: false, 0, -1, -1, 0, Box, 10));
    }

    [TestMethod]
    public void A_step_at_rest_slides()
    {
        Assert.IsFalse(StripLayout.NeedsReset(true, position: 6, origin: 5, destination: 5, rowOffset: 0, Box, 10));
        Assert.IsFalse(StripLayout.NeedsReset(true, position: 4, origin: 5, destination: 5, rowOffset: 0, Box, 10));
    }

    [TestMethod]
    public void A_jump_slides_up_to_the_visible_radius_and_snaps_beyond_it()
    {
        Assert.IsFalse(StripLayout.NeedsReset(true, position: 110, origin: 100, destination: 100, 0, Box, 10));
        Assert.IsTrue(StripLayout.NeedsReset(true, position: 111, origin: 100, destination: 100, 0, Box, 10));
        Assert.IsTrue(StripLayout.NeedsReset(true, position: 89, origin: 100, destination: 100, 0, Box, 10));
    }

    [TestMethod]
    public void A_full_visible_radius_slide_fits_the_buffer_at_every_window_width()
    {
        for (int radius = 1; radius <= 300; radius++)
        {
            Assert.IsFalse(StripLayout.NeedsReset(true, 1000 + radius, 1000, 1000, 0, Box, radius), $"radius {radius}");
            Assert.IsFalse(StripLayout.NeedsReset(true, 1000 - radius, 1000, 1000, 0, Box, radius), $"radius {radius}");
        }
    }

    [TestMethod]
    public void A_held_key_keeps_sliding_until_the_row_would_outrun_the_buffer()
    {
        // The row lags at the origin while the destination runs ahead one step at a time.
        int radius = 10, buffer = StripLayout.SlideBuffer(radius);
        int destination = 0, steps = 0;
        while (!StripLayout.NeedsReset(true, destination + 1, origin: 0, destination, rowOffset: 0, Box, radius))
        {
            destination++;
            steps++;
        }
        Assert.AreEqual(buffer - 2, steps);
    }

    [TestMethod]
    public void Whenever_the_row_slides_the_tiles_on_screen_are_already_drawn()
    {
        var random = new Random(290);
        for (int i = 0; i < 100_000; i++)
        {
            int radius = random.Next(1, 60);
            int origin = random.Next(0, 1000), destination = origin + random.Next(-80, 81);
            int position = destination + random.Next(-80, 81);
            float rowOffset = (float)(random.NextDouble() * 160 - 80) * Box;
            if (StripLayout.NeedsReset(true, position, origin, destination, rowOffset, Box, radius)) continue;

            // The row position under the strip's centre, and the tiles drawn around the new position.
            double centre = origin - rowOffset / Box;
            int reach = StripLayout.Reach(radius, animate: true);
            Assert.IsTrue(centre - radius >= position - reach && centre + radius <= position + reach,
                $"radius {radius}, origin {origin}, destination {destination}, position {position}, offset {rowOffset}");
        }
    }

    [TestMethod]
    public void A_click_at_rest_hits_the_tile_under_it()
    {
        const double width = 1000;
        int origin = 10, destination = 13;
        float atRest = (origin - destination) * Box;
        for (int n = -5; n <= 5; n++)
            Assert.AreEqual(destination + n, StripLayout.HitPosition(width / 2 + n * Box, width, atRest, Box, origin));
    }

    [TestMethod]
    public void A_click_changes_tile_exactly_at_the_tile_edge()
    {
        const double width = 1000;
        Assert.AreEqual(0, StripLayout.HitPosition(width / 2 + Box / 2.0 - 0.01, width, 0, Box, 0));
        Assert.AreEqual(1, StripLayout.HitPosition(width / 2 + Box / 2.0, width, 0, Box, 0));
        Assert.AreEqual(0, StripLayout.HitPosition(width / 2 - Box / 2.0, width, 0, Box, 0));
        Assert.AreEqual(-1, StripLayout.HitPosition(width / 2 - Box / 2.0 - 0.01, width, 0, Box, 0));
    }

    [TestMethod]
    public void A_click_mid_slide_hits_the_tile_where_it_is_drawn()
    {
        const double width = 1000;
        // Halfway through a one-step slide from 0 to 1, tile 1 sits half a box right of the centre.
        float rowOffset = -0.5f * Box;
        Assert.AreEqual(1, StripLayout.HitPosition(width / 2 + 0.5 * Box, width, rowOffset, Box, 0));
        Assert.AreEqual(0, StripLayout.HitPosition(width / 2 - 0.5 * Box, width, rowOffset, Box, 0));
    }

    [TestMethod]
    public void A_tile_surface_has_the_tile_pixels_on_screen()
    {
        Assert.AreEqual(36, StripLayout.SurfacePixels(36, 1f));
        Assert.AreEqual(45, StripLayout.SurfacePixels(36, 1.25f));
        Assert.AreEqual(54, StripLayout.SurfacePixels(36, 1.5f));
        Assert.AreEqual(63, StripLayout.SurfacePixels(36, 1.75f));
        Assert.AreEqual(72, StripLayout.SurfacePixels(36, 2f));
        Assert.AreEqual(48, StripLayout.SurfacePixels(38, 1.25f), "47.5 rounds up, never shrinks the tile");
        Assert.AreEqual(1, StripLayout.SurfacePixels(0, 1f), "a surface is never empty");
    }

    [TestMethod]
    public void Snapped_offsets_land_on_whole_pixels_and_move_less_than_half_a_pixel()
    {
        foreach (float scale in new[] { 1f, 1.25f, 1.5f, 1.75f, 2f, 2.25f, 2.5f, 3f })
            for (float dip = -500; dip <= 500; dip += 0.37f)
            {
                float snapped = StripLayout.SnapToPixels(dip, scale);
                float pixels = snapped * scale;
                Assert.AreEqual(MathF.Round(pixels), pixels, 1e-3f, $"{dip} DIP at {scale}");
                Assert.IsTrue(MathF.Abs(snapped - dip) * scale <= 0.5f + 1e-3f, $"{dip} DIP at {scale}");
            }
    }

    [TestMethod]
    public void The_cases_that_were_half_a_pixel_off_now_land_on_the_grid()
    {
        // The 2 DIP padding, and steps of 30 and 50 DIP boxes, at 125% and 175%. Halves round to even.
        Assert.AreEqual(2f, StripLayout.SnapToPixels(2, 1.25f) * 1.25f, 1e-4f);
        Assert.AreEqual(4f, StripLayout.SnapToPixels(2, 1.75f) * 1.75f, 1e-4f);
        Assert.AreEqual(38f, StripLayout.SnapToPixels(30, 1.25f) * 1.25f, 1e-4f);
        Assert.AreEqual(62f, StripLayout.SnapToPixels(50, 1.25f) * 1.25f, 1e-4f);
        Assert.AreEqual(50f, StripLayout.SnapToPixels(40, 1.25f) * 1.25f, 1e-4f, "already whole stays put");
    }

    [TestMethod]
    public void A_step_eases_from_one_box_to_rest_without_overshoot()
    {
        var path = StripLayout.SpringPath(position: 1, velocity: 0, Duration, Samples);
        Assert.AreEqual(Samples + 1, path.Length);
        Assert.AreEqual(1f, path[0]);
        Assert.AreEqual(0f, path[^1]);
        for (int i = 1; i < path.Length; i++)
        {
            Assert.IsTrue(path[i] <= path[i - 1], $"keyframe {i} moves back");
            Assert.IsTrue(path[i] >= 0, $"keyframe {i} overshoots");
        }
        Assert.IsTrue(path[^2] < 0.01f, "the last keyframe must not jump to rest");
    }

    [TestMethod]
    public void A_bounce_leaves_rest_and_comes_back_without_crossing_it()
    {
        var path = StripLayout.SpringPath(position: 0, velocity: 15, Duration, Samples);
        Assert.AreEqual(0f, path[0]);
        Assert.AreEqual(0f, path[^1]);
        float peak = path.Max();
        Assert.IsTrue(peak > 0.1f && peak < 1f, $"peak {peak} boxes");
        Assert.IsTrue(path.All(value => value >= 0), "a bounce never crosses rest");
        Assert.IsTrue(path[^2] < 0.01f, "the last keyframe must not jump to rest");
    }

    [TestMethod]
    public void The_keyframes_follow_the_spring_the_hit_test_uses()
    {
        var path = StripLayout.SpringPath(position: 1, velocity: 0, Duration, Samples);
        var spring = new SpringAxis { Position = 1 };
        float dt = (float)Duration.TotalSeconds / Samples;
        for (int i = 1; i < Samples; i++)
        {
            spring.Step(0, dt);
            Assert.AreEqual(spring.Position, path[i], 1e-6f, $"keyframe {i}");
        }
    }
}
