using FlyPhotos.Display.Animators;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace FlyPhotos.Tests.Display;

/// <summary>Contract tests for <see cref="PatchAnimator"/> using a headless fake subclass on <see cref="TestGpu.Device"/>.</summary>
[TestClass]
public sealed class PatchAnimatorTests
{
    private static readonly CanvasRenderTarget Ctrl = new(TestGpu.Device, 1, 1, 96);
    private static readonly Color Blue = Color.FromArgb(255, 0, 0, 255);
    private static readonly Color Red = Color.FromArgb(255, 255, 0, 0);
    private static readonly Color Green = Color.FromArgb(255, 0, 255, 0);

    private sealed class FakePatchAnimator : PatchAnimator
    {
        private readonly Func<int, PatchFrame, DecodedPatch> _decode;
        public List<int> DecodedIndices { get; } = [];
        public bool ResourcesDisposed { get; private set; }

        public FakePatchAnimator(uint w, uint h, PatchFrame[] frames, Func<int, PatchFrame, DecodedPatch> decode)
            : base(Ctrl, w, h, frames) => _decode = decode;

        protected override Task<DecodedPatch> DecodeAsync(int index, PatchFrame frame)
        {
            DecodedIndices.Add(index);
            return Task.FromResult(_decode(index, frame));
        }

        protected override void DisposeResources() => ResourcesDisposed = true;
    }

    private static CanvasBitmap SolidBitmap(int w, int h, Color c)
    {
        // Premultiplied BGRA8.
        byte b = (byte)((c.B * c.A + 127) / 255);
        byte g = (byte)((c.G * c.A + 127) / 255);
        byte r = (byte)((c.R * c.A + 127) / 255);
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) (px[i], px[i + 1], px[i + 2], px[i + 3]) = (b, g, r, c.A);
        return CanvasBitmap.CreateFromBytes(TestGpu.Device, px, w, h, DirectXPixelFormat.B8G8R8A8UIntNormalized);
    }

    private static DecodedPatch Patch(PatchFrame f, Color c) =>
        new(SolidBitmap((int)f.Bounds.Width, 1, c), new Rect(0, 0, f.Bounds.Width, 1), OwnsBitmap: true);

    [TestMethod]
    public void Backup_surface_is_allocated_only_when_a_frame_uses_Restore()
    {
        PatchFrame[] noRestore =
        [
            new(new Rect(0, 0, 8, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Keep, true),
            new(new Rect(0, 0, 2, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Clear, true),
        ];
        using var without = new FakePatchAnimator(8, 1, noRestore, (_, f) => Patch(f, Blue));
        Assert.IsFalse(without.HasBackupSurface);

        PatchFrame[] withRestore =
        [
            new(new Rect(0, 0, 8, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Keep, true),
            new(new Rect(0, 0, 2, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Restore, true),
        ];
        using var with = new FakePatchAnimator(8, 1, withRestore, (_, f) => Patch(f, Blue));
        Assert.IsTrue(with.HasBackupSurface);
    }

    [TestMethod]
    public async Task Zero_frame_and_zero_duration_animations_set_TimeToNextFrame_MaxValue_without_decoding()
    {
        using var empty = new FakePatchAnimator(8, 1, [], (_, _) => throw new InvalidOperationException());
        Assert.AreEqual("........", TestGpu.Row(empty.Surface), "surface starts transparent");
        await empty.UpdateAsync(TimeSpan.FromMilliseconds(50));
        Assert.AreEqual(TimeSpan.MaxValue, empty.TimeToNextFrame);
        Assert.AreEqual(0, empty.DecodedIndices.Count);

        PatchFrame[] zeroDelay = [new(new Rect(0, 0, 8, 1), TimeSpan.Zero, AfterFrame.Keep, true)];
        using var zeroDur = new FakePatchAnimator(8, 1, zeroDelay, (_, _) => throw new InvalidOperationException());
        Assert.AreEqual(TimeSpan.Zero, zeroDur.LoopDuration);
        await zeroDur.UpdateAsync(TimeSpan.FromMilliseconds(50));
        Assert.AreEqual(TimeSpan.MaxValue, zeroDur.TimeToNextFrame);
        Assert.AreEqual(0, zeroDur.DecodedIndices.Count);
    }

    [TestMethod]
    public async Task Binary_search_boundaries_fractional_delays_and_catch_up_work_as_specified()
    {
        var third = TimeSpan.FromMilliseconds(1000.0 / 3.0);
        // Sub-region frame 0 ensures loop wrap-around actually clears frame 2's leftovers at [4..5].
        PatchFrame[] frames =
        [
            new(new Rect(0, 0, 4, 1), third, AfterFrame.Keep, true),
            new(new Rect(0, 0, 2, 1), third, AfterFrame.Keep, true),
            new(new Rect(4, 0, 2, 1), third, AfterFrame.Keep, true),
        ];
        Color[] colors = [Blue, Red, Green];
        using var animator = new FakePatchAnimator(8, 1, frames, (i, f) => Patch(f, colors[i]));

        Assert.AreEqual(third + third + third, animator.LoopDuration);

        // Exact boundary at frame 0 start.
        await animator.UpdateAsync(TimeSpan.Zero);
        Assert.AreEqual(third, animator.TimeToNextFrame);
        Assert.AreEqual("bbbb....", TestGpu.Row(animator.Surface));

        // 1 tick before frame 0 ends: stays on frame 0.
        await animator.UpdateAsync(third - TimeSpan.FromTicks(1));
        Assert.AreEqual(TimeSpan.FromTicks(1), animator.TimeToNextFrame);
        CollectionAssert.AreEqual(new[] { 0 }, animator.DecodedIndices);

        // Jump straight past frame 1 to frame 2: catch-up must render frame 1 then frame 2 in order.
        await animator.UpdateAsync(third + third);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, animator.DecodedIndices);
        Assert.AreEqual("DDbbgg..", TestGpu.Row(animator.Surface));
        Assert.AreEqual(third, animator.TimeToNextFrame);

        // 1 tick before the loop ends: still on frame 2 with 1 tick left.
        await animator.UpdateAsync(animator.LoopDuration - TimeSpan.FromTicks(1));
        Assert.AreEqual(TimeSpan.FromTicks(1), animator.TimeToNextFrame);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, animator.DecodedIndices);

        // Exact LoopDuration wraps to frame 0 and clears prior loop's leftovers outside frame 0's rect.
        await animator.UpdateAsync(animator.LoopDuration);
        Assert.AreEqual("bbbb....", TestGpu.Row(animator.Surface));
        Assert.AreEqual(third, animator.TimeToNextFrame);
    }

    [TestMethod]
    public async Task Sub_region_keep_clear_restore_and_loop_wrap_work_in_single_session()
    {
        PatchFrame[] frames =
        [
            new(new Rect(0, 0, 8, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Keep, true),
            new(new Rect(0, 0, 2, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Clear, true),
            new(new Rect(2, 0, 2, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Restore, true),
            new(new Rect(4, 0, 2, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Restore, true),
            new(new Rect(6, 0, 2, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Keep, true),
        ];
        Color[] colors = [Blue, Red, Red, Red, Green];
        using var animator = new FakePatchAnimator(8, 1, frames, (i, f) => Patch(f, colors[i]));

        string[] expected = ["bbbbbbbb", "DDbbbbbb", "..DDbbbb", "..bbDDbb", "..bbbbgg"];
        for (int i = 0; i < 2 * frames.Length; i++)
        {
            await animator.UpdateAsync(TimeSpan.FromMilliseconds(i * 100 + 50));
            Assert.AreEqual(expected[i % frames.Length], TestGpu.Row(animator.Surface), $"step {i}");
        }
    }

    [TestMethod]
    public async Task Blend_false_replaces_region_without_compounding_or_punching_holes_elsewhere()
    {
        var semiRed = Color.FromArgb(128, 255, 0, 0);
        PatchFrame[] frames =
        [
            new(new Rect(0, 0, 8, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Keep, true),
            new(new Rect(2, 0, 4, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Keep, Blend: false),
        ];
        using var animator = new FakePatchAnimator(8, 1, frames, (i, f) => Patch(f, i == 0 ? Blue : semiRed));

        await animator.UpdateAsync(TimeSpan.FromMilliseconds(150));

        var px = TestGpu.Pixels(animator.Surface, 8, 1);

        Assert.AreEqual(Blue, px[0], "outside untouched");
        Assert.AreEqual(Blue, px[7], "outside untouched");
        // Inside [2..5]: old blue was cleared before SourceOver, so blue channel is 0 and alpha is ~128.
        Assert.AreEqual(0, px[2].B, "old blue must not compound");
        Assert.IsTrue(px[2].A is >= 127 and <= 129 && px[2].R > 0, $"got {px[2]}");
    }

    [TestMethod]
    public async Task ReplaceWholeCanvas_stamps_full_canvas_ignoring_bounds_and_blend()
    {
        var semiGreen = Color.FromArgb(128, 0, 255, 0);
        PatchFrame[] frames =
        [
            new(new Rect(0, 0, 8, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Keep, true),
            // Sub-region bounds + Blend=true, but codec returned a translucent full-canvas bitmap:
            // SourceOver would keep Blue underneath; CanvasBlend.Copy replaces every pixel and its alpha.
            new(new Rect(2, 0, 2, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Keep, Blend: true),
        ];
        using var animator = new FakePatchAnimator(8, 1, frames, (i, _) =>
            i == 0
                ? new DecodedPatch(SolidBitmap(8, 1, Blue), new Rect(0, 0, 8, 1), OwnsBitmap: true)
                : new DecodedPatch(SolidBitmap(8, 1, semiGreen), new Rect(0, 0, 8, 1), OwnsBitmap: true, ReplaceWholeCanvas: true));

        await animator.UpdateAsync(TimeSpan.FromMilliseconds(150));
        var px = TestGpu.Pixels(animator.Surface, 8, 1);
        foreach (int x in new[] { 0, 2, 7 })
        {
            Assert.AreEqual(0, px[x].B, $"pixel {x}: old blue must be replaced, not blended");
            Assert.IsTrue(px[x].A is >= 127 and <= 129 && px[x].G > 0, $"pixel {x}: got {px[x]}");
        }
    }

    [TestMethod]
    public async Task Wrap_around_when_last_and_first_frames_both_use_Restore_clears_cleanly()
    {
        PatchFrame[] frames =
        [
            new(new Rect(0, 0, 4, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Restore, true),
            new(new Rect(4, 0, 4, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Restore, true),
        ];
        using var animator = new FakePatchAnimator(8, 1, frames, (i, f) => Patch(f, i == 0 ? Blue : Red));

        string[] expected = ["bbbb....", "....DDDD"];
        for (int i = 0; i < 4; i++)
        {
            await animator.UpdateAsync(TimeSpan.FromMilliseconds(i * 100 + 50));
            Assert.AreEqual(expected[i % 2], TestGpu.Row(animator.Surface), $"step {i}");
        }
    }

    [TestMethod]
    public async Task Owned_bitmaps_are_disposed_after_draw_while_reused_bitmaps_survive()
    {
        using var shared = SolidBitmap(8, 1, Blue);
        CanvasBitmap? owned = null;
        PatchFrame[] frames =
        [
            new(new Rect(0, 0, 8, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Restore, true),
            new(new Rect(0, 0, 8, 1), TimeSpan.FromMilliseconds(100), AfterFrame.Keep, true),
        ];
        var animator = new FakePatchAnimator(8, 1, frames, (i, _) =>
        {
            if (i == 0) return new DecodedPatch(shared, new Rect(0, 0, 8, 1), OwnsBitmap: false);
            owned = SolidBitmap(8, 1, Red);
            return new DecodedPatch(owned, new Rect(0, 0, 8, 1), OwnsBitmap: true);
        });
        Assert.IsTrue(animator.HasBackupSurface);

        await animator.UpdateAsync(TimeSpan.FromMilliseconds(50));
        Assert.AreEqual(8u, shared.SizeInPixels.Width, "reused bitmap stays alive");

        await animator.UpdateAsync(TimeSpan.FromMilliseconds(150));
        Assert.Throws<ObjectDisposedException>(() => _ = owned!.SizeInPixels);
        Assert.AreEqual(8u, shared.SizeInPixels.Width, "reused bitmap still alive");

        var surface = (CanvasRenderTarget)animator.Surface;
        animator.Dispose();
        Assert.IsTrue(animator.ResourcesDisposed);
        Assert.Throws<ObjectDisposedException>(() => _ = surface.SizeInPixels);
    }
}
