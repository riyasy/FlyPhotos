#nullable enable
using System;
using System.Runtime.InteropServices;

namespace FlyPhotos.Infra.Interop;

/// <summary>
/// A conversion by Windows' colour engine (WCS, mscms.dll) between two ICC profiles of any kind, for the LUT-based
/// ones the matrix/TRC engine can't read. In place on 8-bit pixels; one transform serves parallel row bands.
/// </summary>
internal sealed unsafe partial class WcsTransform : SafeHandle
{
    private const uint BM_xRGBQUADS = 0x0008, BM_xBGRQUADS = 0x0010; // memory order B,G,R,x and R,G,B,x
    private const uint ProfileMemBuffer = 2, ProfileRead = 1, FileShareRead = 1, OpenExisting = 3;
    private const uint IntentRelativeColorimetric = 1, BestMode = 3;

    private WcsTransform() : base(0, true) { }

    public override bool IsInvalid => handle == 0;

    /// <summary>The conversion from <paramref name="source"/> to <paramref name="target"/>, or null when WCS can't
    /// read either profile.</summary>
    public static WcsTransform? Create(ReadOnlySpan<byte> source, ReadOnlySpan<byte> target)
    {
        nint* profiles = stackalloc nint[2];
        fixed (byte* s = source, t = target) // pinned until the transform exists: WCS may read the bytes lazily
        {
            try
            {
                profiles[0] = Open(s, source.Length);
                profiles[1] = Open(t, target.Length);
                if (profiles[0] == 0 || profiles[1] == 0) return null;
                uint intent = IntentRelativeColorimetric; // as the matrix engine: the media white is kept, nothing scaled
                var transform = new WcsTransform();
                transform.SetHandle(CreateMultiProfileTransform(profiles, 2, &intent, 1, BestMode, 0));
                if (!transform.IsInvalid) return transform;
                transform.Dispose();
                return null;
            }
            finally
            {
                if (profiles[0] != 0) CloseColorProfile(profiles[0]);
                if (profiles[1] != 0) CloseColorProfile(profiles[1]);
            }
        }
    }

    /// <summary>Converts rows of premultiplied BGRA8 (or straight RGBA8) in place. WCS reads premultiplied values as
    /// colour, so partly transparent pixels are un-premultiplied around it; it leaves the fourth byte alone.</summary>
    public void Translate(byte* rows, int width, int count, int stride, bool straightRgba)
    {
        if (!straightRgba) Unpremultiply(rows, width, count, stride);
        uint format = straightRgba ? BM_xBGRQUADS : BM_xRGBQUADS;
        if (!TranslateBitmapBits(this, rows,format, (uint)width, (uint)count, (uint)stride, rows, format, (uint)stride, 0, 0))
            Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
        if (!straightRgba) Premultiply(rows, width, count, stride);
    }

    private static void Unpremultiply(byte* rows, int width, int count, int stride)
    {
        for (int y = 0; y < count; y++)
        {
            byte* p = rows + (long)y * stride;
            for (int x = 0; x < width; x++, p += 4)
                if (p[3] is > 0 and < 255 and var a)
                    for (int c = 0; c < 3; c++) p[c] = (byte)Math.Min(255, (p[c] * 255 + a / 2) / a);
        }
    }

    // A transparent pixel is converted too (WCS maps black to the profile's black), so it goes back to all zero.
    private static void Premultiply(byte* rows, int width, int count, int stride)
    {
        for (int y = 0; y < count; y++)
        {
            byte* p = rows + (long)y * stride;
            for (int x = 0; x < width; x++, p += 4)
                if (p[3] < 255 && p[3] is var a)
                    for (int c = 0; c < 3; c++) p[c] = (byte)((p[c] * a + 127) / 255);
        }
    }

    private static nint Open(byte* icc, int length)
    {
        var profile = new Profile { Type = ProfileMemBuffer, Data = icc, Size = (uint)length };
        return OpenColorProfileW(&profile, ProfileRead, FileShareRead, OpenExisting);
    }

    protected override bool ReleaseHandle() => DeleteColorTransform(handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct Profile
    {
        public uint Type;
        public byte* Data;
        public uint Size;
    }

    [LibraryImport("mscms.dll")]
    private static partial nint OpenColorProfileW(Profile* profile, uint access, uint share, uint creation);

    [LibraryImport("mscms.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseColorProfile(nint profile);

    [LibraryImport("mscms.dll")]
    private static partial nint CreateMultiProfileTransform(nint* profiles, uint count, uint* intents, uint intentCount,
        uint flags, uint cmm);

    [LibraryImport("mscms.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteColorTransform(nint transform);

    // The SafeHandle, not its value: the marshaller holds it, so no finalizer can free it mid-call.
    [LibraryImport("mscms.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateBitmapBits(WcsTransform transform, byte* source, uint sourceFormat, uint width, uint height,
        uint sourceStride, byte* target, uint targetFormat, uint targetStride, nint callback, nint data);
}
