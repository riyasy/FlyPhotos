#nullable enable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Graphics.DirectX;

namespace FlyPhotos.Infra.Interop;

/// <summary>Mirror of the C++ <c>JxlError</c> enum in FlyNativeLibJxl (JxlReader.h).</summary>
public enum JxlError
{
    /// <summary>Decoded.</summary>
    Ok = 0,
    /// <summary>A null or out-of-range argument.</summary>
    InvalidInput,
    /// <summary>Missing or unreadable file, or not a JPEG XL file.</summary>
    FileReadError,
    /// <summary>libjxl rejected the file, or it is truncated.</summary>
    DecodeError,
    /// <summary>The output buffer could not be allocated.</summary>
    OutOfMemory,
    /// <summary>Over the caller's size limit; the primary size is still filled in.</summary>
    TooLarge,
    /// <summary>The caller's cancel flag was set.</summary>
    Cancelled
}

/// <summary>P/Invoke declarations for FlyNativeLibJxl.dll, the libjxl-based JPEG XL decoder.</summary>
internal static partial class NativeJxlBridge
{
    /// <summary>Mirror of the C++ <c>PixelBuffer</c> struct in FlyNativeLibJxl (same layout as FlyNativeLibHeif's).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PixelBuffer
    {
        /// <summary>RGBA8 pixels, rows packed, then the ICC profile; owned by the native side until FreePixelBuffer.</summary>
        public IntPtr data;
        /// <summary>Bytes of pixels in <see cref="data"/> (the ICC profile follows them).</summary>
        public int dataSize;
        /// <summary>Width of the decoded image (smaller for previews).</summary>
        public int width;
        /// <summary>Height of the decoded image.</summary>
        public int height;
        /// <summary>Width of the full image, orientation applied.</summary>
        public int primaryImageWidth;
        /// <summary>Height of the full image, orientation applied.</summary>
        public int primaryImageHeight;
        /// <summary>ICC profile bytes right after the pixels (0: none, or described by nclx).</summary>
        public int iccSize;
        /// <summary>(1, 13) when the pixels are sRGB; else 0.</summary>
        public ushort nclxPrimaries, nclxTransfer;
        /// <summary>1: straight alpha, to be premultiplied before the upload.</summary>
        public byte straightAlpha;
    }

    private const string DllName = "FlyNativeLibJxl.dll";

    /// <summary>The full image's size, orientation applied, from the header only.</summary>
    [LibraryImport(DllName, EntryPoint = "GetJxlSize", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial JxlError GetJxlSize(string jxlPath, out int width, out int height);

    /// <summary>
    /// Decodes the first frame to straight RGBA8. <paramref name="previewMax"/> 0 for the full image (multithreaded),
    /// else a single-threaded preview whose longer side is at most it, reduced from the DC pass when that is enough.
    /// </summary>
    [LibraryImport(DllName, EntryPoint = "ExtractJxlImage", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial JxlError ExtractJxlImage(string jxlPath, int previewMax, int fullLimit, IntPtr cancel,
        out PixelBuffer outBuffer);

    /// <summary>Decodes the full first frame straight into <c>cols * rows</c> TileLevel tiles; <paramref name="outColor"/>'s
    /// data holds only the ICC profile.</summary>
    [LibraryImport(DllName, EntryPoint = "ExtractJxlTiles", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial JxlError ExtractJxlTiles(string jxlPath, IntPtr tiles, int cols, int rows, int width,
        int height, IntPtr cancel, out PixelBuffer outColor);

    /// <summary>Frees the data allocated by <see cref="ExtractJxlImage"/> or <see cref="ExtractJxlTiles"/>.</summary>
    [LibraryImport(DllName, EntryPoint = "FreePixelBuffer")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FreePixelBuffer(ref PixelBuffer buffer);
}

/// <summary>Managed wrapper over <see cref="NativeJxlBridge"/>. Throws on failure; null only where noted.</summary>
internal static class NativeJxlWrapper
{
    /// <summary>The full image's size, orientation applied, or null when the header can't be read.</summary>
    public static (int Width, int Height)? Size(string path) =>
        NativeJxlBridge.GetJxlSize(path, out int w, out int h) == JxlError.Ok && w > 0 && h > 0 ? (w, h) : null;

    /// <summary>
    /// Decodes <paramref name="path"/>; see <see cref="NativeJxlBridge.ExtractJxlImage"/>. Null when the full image is
    /// over <paramref name="fullLimit"/>: <paramref name="primarySize"/> still holds its size. Dispose the result.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> stopped it.</exception>
    public static NativeImage? Decode(string path, int previewMax, int fullLimit, out (int Width, int Height) primarySize,
        CancellationToken ct = default)
    {
        NativeJxlBridge.PixelBuffer buffer = default;
        var rc = NativeCancelFlag.Run(ct, cancel =>
            NativeJxlBridge.ExtractJxlImage(path, previewMax, fullLimit, cancel, out buffer));
        primarySize = (buffer.primaryImageWidth, buffer.primaryImageHeight);
        if (rc == JxlError.TooLarge) return null;
        Check(rc, ct);
        if (buffer.data == IntPtr.Zero || buffer.dataSize == 0)
        {
            NativeJxlBridge.FreePixelBuffer(ref buffer);
            throw new Exception("Native JXL decoder returned no pixels.");
        }
        return Own(buffer, buffer.dataSize);
    }

    /// <summary>
    /// Decodes the full image straight into <paramref name="tiles"/>' memory, straight RGBA8. Returns its colour
    /// description as a pixel-less <see cref="NativeImage"/> (the ICC profile only); dispose it.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> stopped it.</exception>
    public static unsafe NativeImage DecodeToTiles(string path, ReadOnlySpan<nint> tiles, int cols, int rows,
        int width, int height, CancellationToken ct)
    {
        NativeJxlBridge.PixelBuffer buffer = default;
        JxlError rc;
        fixed (nint* p = tiles)
        {
            var pointers = (IntPtr)p;
            rc = NativeCancelFlag.Run(ct, cancel =>
                NativeJxlBridge.ExtractJxlTiles(path, pointers, cols, rows, width, height, cancel, out buffer));
        }
        Check(rc, ct);
        return Own(buffer, 0);
    }

    private static void Check(JxlError rc, CancellationToken ct)
    {
        if (rc == JxlError.Cancelled) throw new OperationCanceledException(ct);
        if (rc != JxlError.Ok) throw new Exception($"Native JXL decoder failed. Error: {rc}");
    }

    /// <summary>The buffer as a <see cref="NativeImage"/> that frees it, with <paramref name="length"/> bytes of pixels.</summary>
    private static NativeImage Own(in NativeJxlBridge.PixelBuffer b, int length) =>
        new(NativeImage.Owner.Jxl, DirectXPixelFormat.R8G8B8A8UIntNormalized, b.data, length, b.width, b.height,
            b.primaryImageWidth, b.primaryImageHeight)
        {
            IccLength = b.iccSize,
            Nclx = (b.nclxPrimaries, b.nclxTransfer),
            StraightAlpha = b.straightAlpha != 0
        };
}
