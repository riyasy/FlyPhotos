#nullable enable
using System;
using System.Threading.Tasks;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;
using NLog;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace FlyPhotos.Display.Animators;

/// <summary>
/// Real-time animator for animated WebP files. Reads timing and layout from <see cref="WebpParser"/>
/// (WIC does not expose WebP frame metadata) and handles both pre-composited full-canvas and sub-region codecs.
/// </summary>
internal sealed class WebpAnimator : PatchAnimator
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly WicPatchBuffer _buffer;

    private WebpAnimator(
        ICanvasResourceCreatorWithDpi canvas, WicPatchBuffer buffer, PatchFrame[] frames, uint width, uint height)
        : base(canvas, width, height, frames) => _buffer = buffer;

    internal static async Task<WebpAnimator> CreateAsync(
        byte[] webpData, ICanvasResourceCreatorWithDpi canvas, ColorTransform? color)
    {
        var parsed = WebpParser.Parse(webpData);
        var stream = ClosableStream.Open(webpData);
        WicPatchBuffer? buffer = null;
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.WebpDecoderId, stream.Stream);
            if (decoder.FrameCount == 0) throw new ArgumentException("WebP contains no frames.");

            // Prefer VP8X canvas dimensions; some WIC versions report only the first frame's size.
            uint width = parsed?.CanvasWidth > 0 ? parsed.CanvasWidth : decoder.OrientedPixelWidth;
            uint height = parsed?.CanvasHeight > 0 ? parsed.CanvasHeight : decoder.OrientedPixelHeight;
            var frames = BuildFrames(parsed, decoder);

            buffer = new WicPatchBuffer(canvas.Device, decoder, stream, width, height, color, allowFullCanvasReplace: true);
            return new WebpAnimator(canvas, buffer, frames, width, height);
        }
        catch
        {
            if (buffer != null) buffer.Dispose(); // the stream too
            else stream.Dispose();
            throw;
        }
    }

    protected override Task<DecodedPatch> DecodeAsync(int index, PatchFrame frame) =>
        _buffer.DecodeFrameAsync(index);

    protected override void DisposeResources() => _buffer.Dispose();

    private static PatchFrame[] BuildFrames(WebpParser.WebpData? parsed, BitmapDecoder decoder)
    {
        if (parsed != null && parsed.Frames.Length > 0) return parsed.Frames;

        Logger.Warn("WebpAnimator: ANMF parser found no frames; using defaults for {0} WIC frames.",
            decoder.FrameCount);
        var bounds = new Rect(0, 0, decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        var fallback = new PatchFrame[decoder.FrameCount];
        for (int i = 0; i < fallback.Length; i++)
            fallback[i] = new PatchFrame(bounds, TimeSpan.FromMilliseconds(100), AfterFrame.Keep, Blend: true);
        return fallback;
    }
}
