using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using FlyPhotos.Tests.Display.Harness;
using ImageMagick;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

/// <summary>ImageMagick as the WebP fallback for PCs without a working Windows WebP codec (#159, #249).</summary>
[TestClass]
public sealed class WebpFallbackTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "TestData", "Color");

    [TestMethod]
    public async Task Magick_decodes_static_and_animated_webp_as_a_still()
    {
        AppConfig.Settings = new AppSettings();
        var animated = Path.Combine(Path.GetTempPath(), "fly_webp_fallback_anim.webp");
        await File.WriteAllBytesAsync(animated, AnimatedWebp(Path.Combine(Dir, "p3-v4-anim.gif")));

        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        foreach (var (path, isAnimated) in new[] { (Path.Combine(Dir, "untagged.webp"), false), (animated, true) })
        {
            var name = Path.GetFileName(path);
            using var wicFile = new ImageFile(path);
            var wic = await WebpReader.GetHq(ctrl, wicFile);
            Assert.AreEqual(isAnimated, wic is AnimatedHqDisplayItem, name);
            var expected = wic.Bitmap.SizeInPixels;
            wic.Release();

            using var hqFile = new ImageFile(path);
            var hq = (await Decoders.MagickHq.Execute(ctrl, hqFile, CancellationToken.None)).Item;
            Assert.IsInstanceOfType<StaticHqDisplayItem>(hq, name);
            Assert.AreEqual(expected, hq.Bitmap.SizeInPixels, name);
            hq.Release();

            using var previewFile = new ImageFile(path);
            var preview = (await Decoders.MagickResized.Execute(ctrl, previewFile, CancellationToken.None)).Item;
            Assert.IsInstanceOfType<PreviewDisplayItem>(preview, name);
            preview.Release();
        }
    }

    [TestMethod]
    public async Task Misnamed_animated_gif_switches_chains_before_magick_and_keeps_animating()
    {
        AppConfig.Settings = new AppSettings();
        var real = FormatRegistry.For(ImageIdentity.FromExtension(".webp", CodecDiscovery.Support),
            new ReadOptions(false, []), CodecDiscovery.Support).Hq;
        CollectionAssert.Contains(real, Decoders.MagickHq, "ImageMagick reads .webp on this machine");

        var misnamed = Path.Combine(Path.GetTempPath(), "fly_webp_fallback_gif.webp");
        File.Copy(Path.Combine(Dir, "p3-v4-anim.gif"), misnamed, overwrite: true);

        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        using var file = new ImageFile(misnamed);
        var steps = new List<string>();
        var (outcome, _) = await ImagePipeline.DecodeHqWithTraceAsync(ctrl, file, onAttempt: steps.Add);

        CollectionAssert.AreEqual(new[] { "Webp", "Gif" }, steps);
        Assert.IsInstanceOfType<AnimatedHqDisplayItem>(outcome.Item);
        outcome.Item.Release();
    }

    /// <summary>The GIF's frames as an animated WebP.</summary>
    internal static byte[] AnimatedWebp(string gif)
    {
        using var frames = new MagickImageCollection(gif);
        frames.Coalesce();
        return AnimatedWebp(frames);
    }

    /// <summary>
    /// Full-canvas frames of 100 ms as an animated WebP. This ImageMagick build writes only still WebP, so each frame
    /// is written as one and its image chunks are wrapped in VP8X + ANIM + ANMF (the WebP container spec).
    /// </summary>
    internal static byte[] AnimatedWebp(MagickImageCollection frames)
    {
        int w = (int)frames[0].Width, h = (int)frames[0].Height;

        var body = new List<byte>("WEBP"u8.ToArray());
        body.AddRange(Chunk("VP8X", [0x12, 0, 0, 0, .. U24(w - 1), .. U24(h - 1)])); // animation + alpha
        body.AddRange(Chunk("ANIM", [0, 0, 0, 0, 0, 0])); // transparent background, loop forever
        foreach (var frame in frames)
        {
            var still = frame.ToByteArray(MagickFormat.WebP);
            var anmf = new List<byte>([.. U24(0), .. U24(0), .. U24(w - 1), .. U24(h - 1), .. U24(100), 0]);
            for (int at = 12; at + 8 <= still.Length;)
            {
                string id = System.Text.Encoding.ASCII.GetString(still, at, 4);
                int size = 8 + BitConverter.ToInt32(still, at + 4);
                size += size & 1;
                if (id is "ALPH" or "VP8 " or "VP8L") anmf.AddRange(still.AsSpan(at, size));
                at += size;
            }
            body.AddRange(Chunk("ANMF", [.. anmf]));
        }
        return [.. "RIFF"u8, .. BitConverter.GetBytes(body.Count), .. body];

        static byte[] U24(int v) => [(byte)v, (byte)(v >> 8), (byte)(v >> 16)];
        static byte[] Chunk(string id, byte[] data) =>
            [.. System.Text.Encoding.ASCII.GetBytes(id), .. BitConverter.GetBytes(data.Length), .. data,
             .. data.Length % 2 == 1 ? new byte[] { 0 } : []];
    }
}
