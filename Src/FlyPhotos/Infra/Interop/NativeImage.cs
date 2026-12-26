#nullable enable
using System;
using Microsoft.Graphics.Canvas;
using Windows.Graphics.DirectX;

namespace FlyPhotos.Infra.Interop;

/// <summary>
/// Pixels a native decoder allocated, read where they are instead of copied into a managed array. Dispose frees
/// them: keep the decode and the upload inside one <c>using</c>.
/// </summary>
/// <remarks>No finalizer: a span from <see cref="Pixels"/> does not keep this object alive, so a finalizer could
/// free memory that is still being read.</remarks>
public sealed unsafe class NativeImage : IDisposable
{
    internal enum Owner { Heif, Dds, Rust, NativeMemory, Raw, Jxl }

    private readonly Owner _owner;
    private readonly int _length;
    private byte* _data;

    internal NativeImage(Owner owner, DirectXPixelFormat format, nint data, int length, int width, int height,
        int primaryWidth, int primaryHeight)
    {
        (_owner, _length, Format) = (owner, length, format);
        _data = (byte*)data;
        (Width, Height, PrimaryImageWidth, PrimaryImageHeight) = (width, height, primaryWidth, primaryHeight);
    }

    /// <summary>A Rust buffer of RGBA8 pixels (rawler, resvg); null for a null pointer.</summary>
    internal static NativeImage? FromRust(nint data, int width, int height) => data == 0 ? null :
        new NativeImage(Owner.Rust, DirectXPixelFormat.R8G8B8A8UIntNormalized, data, width * height * 4, width, height, width, height);

    /// <summary>An unfilled BGRA8 buffer for the caller to write; the caller disposes it.</summary>
    internal static NativeImage AllocateBgra(int width, int height)
    {
        int length = checked(width * height * 4);
        var image = new NativeImage(Owner.NativeMemory, DirectXPixelFormat.B8G8R8A8UIntNormalized,
            0, length, width, height, width, height);
        image._data = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)length);
        return image;
    }

    /// <summary>The layout the decoder wrote, set where the image is made so no caller can mismatch it (#273).</summary>
    public DirectXPixelFormat Format { get; }

    /// <summary>Width of the decoded image (a thumbnail or smaller mip level for previews).</summary>
    public int Width { get; }
    /// <summary>Height of the decoded image.</summary>
    public int Height { get; }
    /// <summary>Width of the full image the file holds.</summary>
    public int PrimaryImageWidth { get; }
    /// <summary>Height of the full image the file holds.</summary>
    public int PrimaryImageHeight { get; }

    /// <summary>The pixels, rows packed. Valid until Dispose.</summary>
    public Span<byte> Pixels =>
        _data != null ? new Span<byte>(_data, _length) : throw new ObjectDisposedException(nameof(NativeImage));

    /// <summary>libheif: the ICC profile's length, stored right after the pixels in their allocation.</summary>
    internal int IccLength { private get; init; }

    /// <summary>The decoder's embedded ICC profile (libheif only); empty when there is none. Valid until Dispose.</summary>
    public ReadOnlySpan<byte> Icc => IccLength > 0 && _data != null ? new ReadOnlySpan<byte>(_data + _length, IccLength) : default;

    /// <summary>libheif: the nclx colour primaries and transfer characteristics, (0, 0) without an nclx profile.</summary>
    public (ushort Primaries, ushort Transfer) Nclx { get; init; }

    /// <summary>libheif: the alpha is still straight; a colour conversion premultiplies it, else the upload does.</summary>
    internal bool StraightAlpha { get; set; }

    /// <summary>The pixels on the GPU; this image can be disposed as soon as it returns.</summary>
    public CanvasBitmap ToBitmap(ICanvasResourceCreator ctrl)
    {
        if (StraightAlpha) fixed (byte* p = Pixels) PixelUpload.Premultiply(p, Width, Height, Width * 4);
        return PixelUpload.CreateBitmap(ctrl, Pixels, Width, Height, Format);
    }

    public void Dispose()
    {
        var data = (nint)_data;
        if (data == 0) return;
        _data = null;
        switch (_owner)
        {
            case Owner.Heif:
                var heif = new NativeHeifBridge.PixelBuffer { data = data, dataSize = _length };
                NativeHeifBridge.FreePixelBuffer(ref heif);
                break;
            case Owner.Dds:
                var dds = new NativeDdsBridge.PixelBuffer { data = data, dataSize = _length };
                NativeDdsBridge.FreePixelBuffer(ref dds);
                break;
            case Owner.Rust:
                // (uint) keeps the exact usize Rust allocated, even when width * height * 4 overflowed int.
                NativeRustBridge.free_rust_buffer(data, (uint)_length);
                break;
            case Owner.NativeMemory:
                System.Runtime.InteropServices.NativeMemory.Free((void*)data);
                break;
            case Owner.Raw:
                NativeRawBridge.fly_raw_free(data);
                break;
            case Owner.Jxl:
                var jxl = new NativeJxlBridge.PixelBuffer { data = data, dataSize = _length };
                NativeJxlBridge.FreePixelBuffer(ref jxl);
                break;
        }
    }
}
