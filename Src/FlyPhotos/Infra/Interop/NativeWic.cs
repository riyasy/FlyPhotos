#nullable enable
using System;
using System.Runtime.InteropServices;
using Windows.Storage.Streams;
using WinRT;

namespace FlyPhotos.Infra.Interop;

/// <summary>
/// Native WIC through raw vtables, for what WinRT's BitmapDecoder doesn't expose: an image's ICC profile
/// (<c>GetColorContexts</c>) and its pixels in memory of our own. Also the monitor's profile (GDI <c>GetICMProfile</c>).
/// </summary>
internal static unsafe partial class NativeWic
{
    private const uint WINCODEC_SDK_VERSION2 = 0x0237;
    private const int WICColorContextProfile = 1;
    private const ushort VT_UI2 = 18, VT_LPSTR = 30;
    private const int Rotate90 = 1, Rotate180 = 2, Rotate270 = 3, FlipHorizontal = 8, FlipVertical = 16;
    /// <summary>Larger profiles are treated as malformed.</summary>
    public const int MaxProfileSize = 4 << 20;
    private static readonly Guid IID_IStream = new("0000000c-0000-0000-C000-000000000046");
    private static readonly Guid PixelFormat32bppPBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc910");

    /// <summary>The WIC factory, made once: it is free-threaded and lives as long as the process.</summary>
    private static readonly nint Factory = CreateFactory();

    /// <summary>The ICC profile of page <paramref name="index"/>, or null and whether its EXIF says Adobe RGB (a camera's
    /// mode: ColorSpace uncalibrated, Interop R03). WIC, so every container WIC reads works. Moves the stream.</summary>
    public static (byte[]? Icc, bool AdobeRgb) FromImage(IRandomAccessStream stream, uint index = 0) =>
        OnFrame(stream, index, &Profile);

    /// <summary>Page <paramref name="index"/> as premultiplied BGRA8 in memory of our own, EXIF-oriented, with no
    /// colour management: no SoftwareBitmap, so the pixels exist once. Null for CMYK or no codec. Moves the stream.</summary>
    public static NativeImage? Decode(IRandomAccessStream stream, uint index = 0) => OnFrame(stream, index, &Pixels);

    // Opens page index of the stream for read; default when no codec takes it.
    private static T? OnFrame<T>(IRandomAccessStream stream, uint index, delegate*<nint, T> read)
    {
        nint ras = MarshalInterface<IRandomAccessStream>.FromManaged(stream);
        nint istream = 0, decoder = 0, frame = 0;
        try
        {
            var iid = IID_IStream;
            Marshal.ThrowExceptionForHR(CreateStreamOverRandomAccessStream(ras, &iid, &istream));
            // IWICImagingFactory::CreateDecoderFromStream (slot 4), metadata on demand.
            if (((delegate* unmanaged[Stdcall]<nint, nint, Guid*, int, nint*, int>)VTable(Factory)[4])(
                    Factory, istream, null, 0, &decoder) < 0) return default;
            // IWICBitmapDecoder::GetFrame (slot 13).
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)VTable(decoder)[13])(decoder, index, &frame));
            return read(frame);
        }
        finally
        {
            Release(frame);
            Release(decoder);
            Release(istream);
            Release(ras);
        }
    }

    private static (byte[]? Icc, bool AdobeRgb) Profile(nint frame) =>
        FirstIccProfile(frame) is { } icc ? (icc, false) : (null, ExifSaysAdobeRgb(frame));

    // Through a flip/rotator (EXIF orientation) and a converter to PBGRA; IWICBitmapSource is GetSize (slot 3),
    // GetPixelFormat (4) and CopyPixels (7), and both helpers' Initialize is slot 8.
    private static NativeImage? Pixels(nint frame)
    {
        Guid format;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)VTable(frame)[4])(frame, &format));
        if (IsCmyk(format)) return null; // WinRT applies a CMYK profile; a format converter alone would not
        nint rotator = 0, converter = 0;
        byte* pixels = null;
        try
        {
            nint source = frame;
            if (Orientation(frame) is var options and not 0)
            {
                // IWICImagingFactory::CreateBitmapFlipRotator (slot 13).
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)VTable(Factory)[13])(Factory, &rotator));
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int, int>)VTable(rotator)[8])(rotator, frame, options));
                source = rotator;
            }
            // IWICImagingFactory::CreateFormatConverter (slot 10): no dither, palette or alpha threshold.
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)VTable(Factory)[10])(Factory, &converter));
            var pbgra = PixelFormat32bppPBGRA;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, int, nint, double, int, int>)VTable(converter)[8])(
                converter, source, &pbgra, 0, 0, 0.0, 0));
            uint width, height;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)VTable(converter)[3])(converter, &width, &height));
            long length = (long)width * height * 4;
            if (length > int.MaxValue) return null; // over 2 GB: too big for one buffer, the WinRT route decides
            pixels = (byte*)NativeMemory.Alloc((nuint)length);
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, void*, uint, uint, byte*, int>)VTable(converter)[7])(
                converter, null, width * 4, (uint)length, pixels));
            var image = new NativeImage(NativeImage.Owner.Wic, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
                (nint)pixels, (int)length, (int)width, (int)height, (int)width, (int)height);
            pixels = null;
            return image;
        }
        finally
        {
            if (pixels != null) NativeMemory.Free(pixels);
            Release(converter);
            Release(rotator);
        }
    }

    // GUID_WICPixelFormat32bppCMYK, 64bppCMYK, 40bppCMYKAlpha and 80bppCMYKAlpha differ from PBGRA in the last byte only.
    private static bool IsCmyk(Guid format)
    {
        Span<byte> f = stackalloc byte[16], pbgra = stackalloc byte[16];
        format.TryWriteBytes(f);
        PixelFormat32bppPBGRA.TryWriteBytes(pbgra);
        return f[..15].SequenceEqual(pbgra[..15]) && f[15] is 0x1c or 0x1f or 0x2c or 0x2d;
    }

    // EXIF orientation 1–8 as WIC flip/rotate options, which flip and then rotate clockwise.
    private static int Orientation(nint frame)
    {
        nint reader = QueryReader(frame);
        if (reader == 0) return 0;
        try
        {
            return UInt16(reader, "System.Photo.Orientation") switch
            {
                2 => FlipHorizontal, 3 => Rotate180, 4 => FlipVertical, 5 => Rotate270 | FlipHorizontal,
                6 => Rotate90, 7 => Rotate90 | FlipHorizontal, 8 => Rotate270, _ => 0
            };
        }
        finally
        {
            Release(reader);
        }
    }

    /// <summary>The path of the ICC profile Windows uses for <paramref name="monitor"/> (an HMONITOR), or null.</summary>
    public static string? MonitorProfilePath(nint monitor)
    {
        var info = new MonitorInfoEx { Size = sizeof(MonitorInfoEx) };
        if (!GetMonitorInfo(monitor, &info)) return null;
        nint dc = CreateDC(info.Device, info.Device, 0, 0);
        if (dc == 0) return null;
        try
        {
            const int maxPath = 260;
            char* path = stackalloc char[maxPath];
            uint size = maxPath;
            return GetICMProfile(dc, &size, path) ? new string(path) : null;
        }
        finally
        {
            Win32Methods.DeleteDC(dc);
        }
    }

    // IWICBitmapFrameDecode::GetColorContexts (slot 9) asks for the count first, then fills contexts we create.
    private static byte[]? FirstIccProfile(nint frame)
    {
        var getColorContexts = (delegate* unmanaged[Stdcall]<nint, uint, nint*, uint*, int>)VTable(frame)[9];
        uint count;
        if (getColorContexts(frame, 0, null, &count) < 0 || count is 0 or > 16) return null;

        nint* contexts = stackalloc nint[(int)count]; // zeroed: the finally releases only what was created
        try
        {
            for (int i = 0; i < count; i++) // IWICImagingFactory::CreateColorContext (slot 15)
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)VTable(Factory)[15])(Factory, &contexts[i]));
            uint filled;
            Marshal.ThrowExceptionForHR(getColorContexts(frame, count, contexts, &filled));

            for (int i = 0; i < Math.Min(filled, count); i++)
            {
                // IWICColorContext::GetType (slot 6) and GetProfileBytes (slot 7).
                int type;
                if (((delegate* unmanaged[Stdcall]<nint, int*, int>)VTable(contexts[i])[6])(contexts[i], &type) < 0 ||
                    type != WICColorContextProfile) continue;
                var getBytes = (delegate* unmanaged[Stdcall]<nint, uint, byte*, uint*, int>)VTable(contexts[i])[7];
                uint size;
                if (getBytes(contexts[i], 0, null, &size) < 0 || size is 0 or > (uint)MaxProfileSize) return null;
                var icc = new byte[size];
                fixed (byte* p = icc) Marshal.ThrowExceptionForHR(getBytes(contexts[i], size, p, &size));
                return icc;
            }
            return null;
        }
        finally
        {
            for (int i = 0; i < count; i++) Release(contexts[i]);
        }
    }

    // DCF's Adobe RGB marking: EXIF ColorSpace uncalibrated and Interop index "R03". WIC only maps the
    // non-standard ColorSpace 2 to a profile. JPEG keeps EXIF under /app1, TIFF at the root.
    private static bool ExifSaysAdobeRgb(nint frame)
    {
        nint reader = QueryReader(frame);
        if (reader == 0) return false;
        try
        {
            return MarksAdobeRgb(reader, "/app1/ifd/exif/{ushort=40961}", "/app1/ifd/exif/interop/{ushort=1}") ||
                   MarksAdobeRgb(reader, "/ifd/exif/{ushort=40961}", "/ifd/exif/interop/{ushort=1}");
        }
        finally
        {
            Release(reader);
        }
    }

    // ColorSpace is 0xFFFF and the Interop index "R03".
    private static bool MarksAdobeRgb(nint reader, string colorSpace, string interopIndex)
    {
        if (UInt16(reader, colorSpace) != 0xFFFF) return false;
        PropVariant v = default;
        try
        {
            fixed (char* name = interopIndex)
                if (GetMetadataByName(reader, name, &v) < 0 || v.Type != VT_LPSTR || v.Value == 0) return false;
            var s = (byte*)v.Value;
            return s[0] == 'R' && s[1] == '0' && s[2] == '3' && s[3] == 0;
        }
        finally
        {
            PropVariantClear(&v);
        }
    }

    // IWICBitmapFrameDecode::GetMetadataQueryReader (slot 8); 0 when the frame has no metadata.
    private static nint QueryReader(nint frame)
    {
        nint reader = 0;
        return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)VTable(frame)[8])(frame, &reader) < 0 ? 0 : reader;
    }

    // The value at name when it is a 16-bit number, else -1.
    private static int UInt16(nint reader, string name)
    {
        PropVariant v = default;
        try
        {
            fixed (char* n = name)
                return GetMetadataByName(reader, n, &v) >= 0 && v.Type == VT_UI2 ? (ushort)v.Value : -1;
        }
        finally
        {
            PropVariantClear(&v);
        }
    }

    // IWICMetadataQueryReader::GetMetadataByName (slot 5); the PROPVARIANT must come in empty.
    private static int GetMetadataByName(nint reader, char* name, PropVariant* value) =>
        ((delegate* unmanaged[Stdcall]<nint, char*, PropVariant*, int>)VTable(reader)[5])(reader, name, value);

    private static nint CreateFactory()
    {
        Marshal.ThrowExceptionForHR(WICCreateImagingFactory_Proxy(WINCODEC_SDK_VERSION2, out var factory));
        return factory;
    }

    private static nint* VTable(nint com) => *(nint**)com;

    private static void Release(nint com)
    {
        if (com != 0) Marshal.Release(com);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Win32Methods.RECT Monitor, Work;
        public uint Flags;
        public fixed char Device[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public ulong Value, Value2;
    }

    [LibraryImport("ole32.dll")]
    private static partial int PropVariantClear(PropVariant* value);

    // Needs no COM initialisation on the calling thread, unlike CoCreateInstance.
    [LibraryImport("windowscodecs.dll")]
    private static partial int WICCreateImagingFactory_Proxy(uint sdkVersion, out nint factory);

    [LibraryImport("shcore.dll")]
    private static partial int CreateStreamOverRandomAccessStream(nint randomAccessStream, Guid* riid, nint* stream);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(nint monitor, MonitorInfoEx* info);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateDCW")]
    private static partial nint CreateDC(char* driver, char* device, nint output, nint initData);

    [LibraryImport("gdi32.dll", EntryPoint = "GetICMProfileW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetICMProfile(nint dc, uint* size, char* path);
}
