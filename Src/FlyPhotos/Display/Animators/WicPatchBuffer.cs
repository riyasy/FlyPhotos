#nullable enable
using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;
using NLog;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace FlyPhotos.Display.Animators;

/// <summary>
/// The WIC decoder of a GIF or WebP, with a reusable CPU buffer, pinned IBuffer and full-canvas GPU staging texture.
/// Decodes straight BGRA8 when ColorTransform is active (disabling conversion on first error), else premultiplied BGRA8.
/// </summary>
internal sealed class WicPatchBuffer : IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly BitmapDecoder _decoder;
    private readonly ClosableStream.Opened _stream; // kept alive while _decoder reads frames on demand
    private readonly bool _allowFullCanvasReplace;
    private readonly uint _canvasWidth;
    private readonly uint _canvasHeight;
    private readonly CanvasBitmap _stagingTexture;
    private ColorTransform? _color;
    private byte[] _pixelBuffer;
    private IBuffer _pinnedBuffer;

    /// <summary>Owns <paramref name="stream"/> once constructed; if this throws, it is still the caller's.</summary>
    public WicPatchBuffer(CanvasDevice device, BitmapDecoder decoder, ClosableStream.Opened stream,
        uint canvasWidth, uint canvasHeight, ColorTransform? color, bool allowFullCanvasReplace)
    {
        _decoder = decoder;
        _stream = stream;
        _allowFullCanvasReplace = allowFullCanvasReplace;
        _canvasWidth = canvasWidth;
        _canvasHeight = canvasHeight;
        _color = color;
        _pixelBuffer = new byte[checked((int)((long)canvasWidth * canvasHeight * 4))];
        _pinnedBuffer = _pixelBuffer.AsBuffer();
        _stagingTexture = CanvasBitmap.CreateFromBytes(
            device, _pixelBuffer, (int)canvasWidth, (int)canvasHeight,
            DirectXPixelFormat.B8G8R8A8UIntNormalized);
    }

    public async Task<DecodedPatch> DecodeFrameAsync(int frameIndex)
    {
        var frame = await _decoder.GetFrameAsync((uint)frameIndex);
        int w = (int)frame.PixelWidth;
        int h = (int)frame.PixelHeight;
        int requiredBytes = checked(w * h * 4);

        if (_pixelBuffer.Length < requiredBytes)
        {
            _pixelBuffer = new byte[requiredBytes];
            _pinnedBuffer = _pixelBuffer.AsBuffer();
        }

        bool decoded = false;
        if (_color != null)
        {
            try
            {
                using var straight = await WicFrame.DecodeUnmanagedAsync(frame);
                straight.CopyToBuffer(_pinnedBuffer);
                _color.Apply(_pixelBuffer.AsSpan(0, requiredBytes), w, h, ColorTransform.Layout.StraightBgra);
                decoded = true;
            }
            catch (Exception ex)
            {
                // Colour never fails a frame: disable conversion so later frames stay consistent and decode once.
                Logger.Warn(ex, "Animation frame conversion failed; continuing without colour conversion");
                _color = null;
            }
        }

        if (!decoded)
        {
            using var bitmap = await frame.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            bitmap.CopyToBuffer(_pinnedBuffer);
        }

        var sourceRect = new Rect(0, 0, w, h);

        // A malformed patch larger than the canvas gets its own one-off texture.
        if (w > _canvasWidth || h > _canvasHeight)
        {
            var owned = PixelUpload.CreateBitmap(
                _stagingTexture.Device, _pixelBuffer.AsSpan(0, requiredBytes), w, h,
                DirectXPixelFormat.B8G8R8A8UIntNormalized);
            return new DecodedPatch(owned, sourceRect, OwnsBitmap: true);
        }

        bool replaceWhole = _allowFullCanvasReplace && w == _canvasWidth && h == _canvasHeight;
        _stagingTexture.SetPixelBytes(_pinnedBuffer, 0, 0, w, h);
        return new DecodedPatch(_stagingTexture, sourceRect, OwnsBitmap: false, ReplaceWholeCanvas: replaceWhole);
    }

    public void Dispose()
    {
        _stagingTexture.Dispose();
        _stream.Dispose();
    }
}
