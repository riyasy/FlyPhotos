#nullable enable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Graphics.DirectX;

namespace FlyPhotos.Infra.Interop;

/// <summary>Mirror of the C++ <c>RawError</c> enum in FlyNativeLibRaw (RawReader.cpp).</summary>
public enum RawError
{
    Ok = 0,
    InvalidInput,
    /// <summary>Missing file, or not a RAW LibRaw knows.</summary>
    OpenFailed,
    /// <summary>No embedded JPEG big enough to stand in for the image.</summary>
    NoImage,
    DecodeFailed,
    OutOfMemory,
    Cancelled
}

/// <summary>P/Invoke declarations for FlyNativeLibRaw.dll, the LibRaw-based camera RAW reader.</summary>
internal static partial class NativeRawBridge
{
    /// <summary>Mirror of the C++ <c>RawEmbedded</c> struct.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RawEmbedded
    {
        public IntPtr data;
        public int dataSize;
        public int rotation;
        public int fullWidth;
        public int fullHeight;
    }

    /// <summary>Mirror of the C++ <c>RawImage</c> struct: opaque BGRA8, stored orientation.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RawImage
    {
        public IntPtr pixels;
        public int dataSize;
        public int width;
        public int height;
        public int rotation;
        public int fullWidth;
        public int fullHeight;
    }

    private const string DllName = "FlyNativeLibRaw.dll";

    /// <summary>The extensions LibRaw is tried for, ';'-separated with dots. Static: never freed.</summary>
    [LibraryImport(DllName, EntryPoint = "fly_raw_extensions")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr fly_raw_extensions();

    /// <summary>The smallest embedded JPEG whose long side is at least <paramref name="minLongSide"/>, else the largest.</summary>
    [LibraryImport(DllName, EntryPoint = "fly_raw_embedded", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RawError fly_raw_embedded(string path, int minLongSide, out RawEmbedded result);

    /// <summary>Develops the RAW data; <paramref name="maxSide"/> 0 for full size, else a half-size preview fitting it.</summary>
    [LibraryImport(DllName, EntryPoint = "fly_raw_develop", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RawError fly_raw_develop(string path, int maxSide, IntPtr cancel, out RawImage result);

    [LibraryImport(DllName, EntryPoint = "fly_raw_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void fly_raw_free(IntPtr p);
}

/// <summary>Managed wrapper over <see cref="NativeRawBridge"/>. Throws on failure; null only where noted.</summary>
internal static class NativeRawWrapper
{
    /// <summary>The extensions LibRaw is tried for: fly_raw_extensions' list, copied so startup needn't load the DLL.
    /// A test checks they match.</summary>
    public static readonly string[] Extensions =
    [
        ".3fr", ".ari", ".arw", ".bay", ".cap", ".cr2", ".cr3", ".crm", ".crw", ".dcr", ".dcs", ".dng", ".drf",
        ".eip", ".erf", ".fff", ".iiq", ".k25", ".kdc", ".mef", ".mos", ".mrw", ".nef", ".nrw", ".orf", ".ori",
        ".pef", ".ptx", ".pxn", ".qtk", ".raf", ".raw", ".rw2", ".rwl", ".sr2", ".srf", ".srw"
    ];

    public static string[] NativeExtensions() =>
        Marshal.PtrToStringUni(NativeRawBridge.fly_raw_extensions())!.Split(';');

    /// <summary>An embedded JPEG (see <see cref="NativeRawBridge.fly_raw_embedded"/>); null when there is none usable.</summary>
    public static RawJpeg? Embedded(string path, int minLongSide)
    {
        var rc = NativeRawBridge.fly_raw_embedded(path, minLongSide, out var result);
        if (rc == RawError.NoImage) return null;
        return rc == RawError.Ok ? new RawJpeg(result) : throw new Exception($"LibRaw embedded image failed: {rc}");
    }

    /// <summary>Develops <paramref name="path"/>; dispose the result to free the pixels.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> stopped it.</exception>
    public static (NativeImage Image, int Rotation) Develop(string path, int maxSide, CancellationToken ct)
    {
        // The flag LibRaw polls; the registration is disposed (waiting out a running callback) before it is freed.
        var cancel = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(cancel, 0);
        RawError rc;
        NativeRawBridge.RawImage img;
        try
        {
            using (ct.Register(() => Marshal.WriteInt32(cancel, 1)))
                rc = NativeRawBridge.fly_raw_develop(path, maxSide, cancel, out img);
        }
        finally
        {
            Marshal.FreeHGlobal(cancel);
        }
        if (rc == RawError.Cancelled) throw new OperationCanceledException(ct);
        if (rc != RawError.Ok) throw new Exception($"LibRaw develop failed: {rc}");
        var image = new NativeImage(NativeImage.Owner.Raw, DirectXPixelFormat.B8G8R8A8UIntNormalized, img.pixels,
            img.dataSize, img.width, img.height, img.fullWidth, img.fullHeight);
        return (image, img.rotation);
    }
}

/// <summary>An embedded JPEG in LibRaw's buffer; dispose after the decode that reads it.</summary>
internal sealed class RawJpeg(NativeRawBridge.RawEmbedded raw) : IDisposable
{
    public int Rotation => raw.rotation;
    public int FullWidth => raw.fullWidth;
    public int FullHeight => raw.fullHeight;

    // Over the native bytes, not copied.
    public unsafe ClosableStream.Opened Open() => ClosableStream.Open((byte*)raw.data, raw.dataSize);

    public void Dispose()
    {
        if (raw.data == IntPtr.Zero) return;
        NativeRawBridge.fly_raw_free(raw.data);
        raw.data = IntPtr.Zero;
    }
}
