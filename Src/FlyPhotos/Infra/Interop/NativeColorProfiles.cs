#nullable enable
using System;
using System.Runtime.InteropServices;
using Windows.Storage.Streams;
using WinRT;

namespace FlyPhotos.Infra.Interop;

/// <summary>
/// Where ICC profiles come from: an image's (WIC <c>IWICBitmapFrameDecode::GetColorContexts</c>, through raw
/// vtables because WinRT's BitmapDecoder doesn't expose it) and a monitor's (GDI <c>GetICMProfile</c>).
/// </summary>
internal static unsafe partial class NativeColorProfiles
{
    private const uint WINCODEC_SDK_VERSION2 = 0x0237;
    private const int WICColorContextProfile = 1;
    /// <summary>Larger profiles are treated as malformed.</summary>
    public const int MaxProfileSize = 4 << 20;
    private static readonly Guid IID_IStream = new("0000000c-0000-0000-C000-000000000046");

    /// <summary>The WIC factory, made once: it is free-threaded and lives as long as the process.</summary>
    private static readonly nint Factory = CreateFactory();

    /// <summary>The ICC profile of page <paramref name="index"/>, or null: none (EXIF colour spaces don't count), or no
    /// codec. WIC, not a parser of ours, so every container WIC reads (JXL included) works. Moves the stream.</summary>
    public static byte[]? FromImage(IRandomAccessStream stream, uint index = 0)
    {
        nint ras = MarshalInterface<IRandomAccessStream>.FromManaged(stream);
        nint istream = 0, decoder = 0, frame = 0;
        try
        {
            var iid = IID_IStream;
            Marshal.ThrowExceptionForHR(CreateStreamOverRandomAccessStream(ras, &iid, &istream));
            // IWICImagingFactory::CreateDecoderFromStream (slot 4), metadata on demand. No codec: no profile.
            if (((delegate* unmanaged[Stdcall]<nint, nint, Guid*, int, nint*, int>)VTable(Factory)[4])(
                    Factory, istream, null, 0, &decoder) < 0) return null;
            // IWICBitmapDecoder::GetFrame (slot 13).
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)VTable(decoder)[13])(decoder, index, &frame));
            return FirstIccProfile(frame);
        }
        finally
        {
            Release(frame);
            Release(decoder);
            Release(istream);
            Release(ras);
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
