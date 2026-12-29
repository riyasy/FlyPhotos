#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace FlyPhotos.Display.Animators;

/// <summary>Real-time animator for GIF89a files using WIC frame metadata and <see cref="PatchAnimator"/>.</summary>
internal sealed class GifAnimator : PatchAnimator
{
    private const double GifDelayUnitMs = 10.0;
    private const double GifDefaultDelayMs = 100.0;

    private readonly WicPatchBuffer _buffer;

    private GifAnimator(
        ICanvasResourceCreatorWithDpi canvas, WicPatchBuffer buffer, PatchFrame[] frames, uint width, uint height)
        : base(canvas, width, height, frames) => _buffer = buffer;

    internal static async Task<GifAnimator> CreateAsync(
        byte[] gifData, ICanvasResourceCreatorWithDpi canvas, ColorTransform? color)
    {
        // ClosableStream avoids AsRandomAccessStream()'s ~38 us/read cost on small GIF reads.
        var stream = ClosableStream.Open(gifData);
        WicPatchBuffer? buffer = null;
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(stream.Stream);
            var frames = await ReadAllFrameMetadataAsync(decoder);
            var size = await GifCanvas.ReadAsync(decoder, canvas.Device.MaximumBitmapSizeInPixels);
            uint width = (uint)size.Width, height = (uint)size.Height;
            buffer = new WicPatchBuffer(canvas.Device, decoder, stream, width, height, color, allowFullCanvasReplace: false);
            return new GifAnimator(canvas, buffer, frames, width, height);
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

    private static async Task<PatchFrame[]> ReadAllFrameMetadataAsync(BitmapDecoder decoder)
    {
        // MUST be List<string>, never string[] or []: GetPropertiesAsync needs CsWinRT IIterable<string> marshaling.
        // ReSharper disable once UseCollectionExpression
        var propertyKeys = new List<string>
        {
            "/grctlext/Delay",
            "/imgdesc/Left",
            "/imgdesc/Top",
            "/imgdesc/Width",
            "/imgdesc/Height",
            "/grctlext/Disposal"
        };

        var frames = new PatchFrame[decoder.FrameCount];
        for (uint i = 0; i < decoder.FrameCount; i++)
        {
            var frame = await decoder.GetFrameAsync(i);
            var props = await frame.BitmapProperties.GetPropertiesAsync(propertyKeys);

            var rawDelay = props.TryGetValue("/grctlext/Delay", out var d) ? (ushort)d.Value : (ushort)0;
            var disposal = props.TryGetValue("/grctlext/Disposal", out var disp) ? (byte)disp.Value : (byte)1;

            frames[i] = new PatchFrame(
                Bounds: new Rect(
                    props.TryGetValue("/imgdesc/Left", out var l) ? (ushort)l.Value : 0,
                    props.TryGetValue("/imgdesc/Top", out var t) ? (ushort)t.Value : 0,
                    props.TryGetValue("/imgdesc/Width", out var w) ? (ushort)w.Value : decoder.PixelWidth,
                    props.TryGetValue("/imgdesc/Height", out var h) ? (ushort)h.Value : decoder.PixelHeight),
                Delay: TimeSpan.FromMilliseconds(rawDelay > 1 ? rawDelay * GifDelayUnitMs : GifDefaultDelayMs),
                After: disposal switch
                {
                    2 => AfterFrame.Clear,
                    3 => AfterFrame.Restore,
                    _ => AfterFrame.Keep
                },
                Blend: true);
        }
        return frames;
    }
}
