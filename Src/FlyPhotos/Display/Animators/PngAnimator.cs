#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;
using NLog;
using Windows.Foundation;

namespace FlyPhotos.Display.Animators;

/// <summary>
/// Real-time animator for animated PNG (APNG) files. Re-assembles each frame into a minimal in-memory PNG
/// using reusable buffers so WIC/Win2D can decode raw IDAT/fdAT sequences.
/// </summary>
internal sealed class PngAnimator : PatchAnimator
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly ICanvasResourceCreatorWithDpi _canvas;
    private readonly PngParser.PngChunk[] _globalChunks;
    private readonly PngParser.PngFrame[] _pngFrames;
    private readonly CanvasRenderTarget? _patch; // reused texture for colour-converted frames that fit in canvas
    private readonly MemoryStream _reusableStream = new();
    private readonly byte[] _ihdrBuffer;
    private ColorTransform? _color;

    private PngAnimator(
        ICanvasResourceCreatorWithDpi canvas,
        PngParser.PngAnimationData parsed,
        ColorTransform? color,
        CanvasRenderTarget? patch)
        : base(canvas, parsed.CanvasWidth, parsed.CanvasHeight, Array.ConvertAll(parsed.Frames, static f => f.Frame))
    {
        _canvas = canvas;
        _globalChunks = parsed.GlobalChunks;
        _pngFrames = parsed.Frames;
        _color = color;
        _patch = patch;
        _ihdrBuffer = parsed.IhdrChunk.Data[..13].ToArray();
    }

    internal static async Task<PngAnimator> CreateAsync(
        byte[] pngData, ICanvasResourceCreatorWithDpi canvas, ColorTransform? color)
    {
        var parsed = await Task.Run(() => PngParser.Parse(pngData));
        // Its empty surface would replace the still picture on screen.
        if (parsed.Frames.Length == 0) throw new ArgumentException("Animated PNG contains no usable frames.");
        var patch = color != null
            ? new CanvasRenderTarget(canvas, parsed.CanvasWidth, parsed.CanvasHeight, 96)
            : null;
        try
        {
            return new PngAnimator(canvas, parsed, color, patch);
        }
        catch
        {
            patch?.Dispose();
            throw;
        }
    }

    protected override async Task<DecodedPatch> DecodeAsync(int index, PatchFrame frame)
    {
        PngParser.AssembleFramePng(
            _reusableStream, _ihdrBuffer, _globalChunks, _pngFrames[index].DataChunks,
            (uint)frame.Bounds.Width, (uint)frame.Bounds.Height);

        // _patch is canvas-sized; the frame may be smaller.
        var sourceRect = new Rect(0, 0, frame.Bounds.Width, frame.Bounds.Height);
        using var png = ClosableStream.Open(_reusableStream);

        if (_color != null)
        {
            try
            {
                using var native = NativeWic.Decode(png.Stream);
                if (native != null)
                {
                    _color.Apply(native.Pixels, native.Width, native.Height, ColorTransform.Layout.StraightBgra);
                    if (native.Width > _patch!.SizeInPixels.Width || native.Height > _patch.SizeInPixels.Height)
                        return new DecodedPatch(native.ToBitmap(_canvas.Device), sourceRect, OwnsBitmap: true);

                    PixelUpload.SetPixels(_patch, native.Pixels, native.Width, native.Height);
                    return new DecodedPatch(_patch, sourceRect, OwnsBitmap: false);
                }
            }
            catch (Exception ex)
            {
                // Colour never fails a frame: disable conversion so later frames stay consistent and decode once.
                Logger.Warn(ex, "PNG frame conversion failed; continuing without colour conversion");
                _color = null;
            }
            png.Stream.Seek(0);
        }

        var bitmap = await CanvasBitmap.LoadAsync(_canvas.Device, png.Stream);
        return new DecodedPatch(bitmap, sourceRect, OwnsBitmap: true);
    }

    protected override void DisposeResources()
    {
        _reusableStream.Dispose();
        _patch?.Dispose();
    }
}
