#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Intrinsics;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Storage.Streams;
using WinRT;

namespace FlyPhotos.Infra.Interop;

/// <summary>
/// Makes a <see cref="CanvasBitmap"/> from pixels where they are, managed or native, with no copy of our own:
/// Win2D reads them through an IBuffer during the call.
/// </summary>
internal static unsafe partial class PixelUpload
{
    private static readonly StrategyBasedComWrappers Wrappers = new();
    private static readonly Guid IID_IBuffer = new("905A0FE0-BC53-11DF-8C49-001E4FC686DA");
    private static readonly Guid IID_IMemoryBufferByteAccess = new("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d");

    public static CanvasBitmap CreateBitmap(ICanvasResourceCreator ctrl, ReadOnlySpan<byte> pixels, int width, int height,
        DirectXPixelFormat format)
    {
        fixed (byte* data = pixels)
        {
            var source = new SpanBuffer(data, (uint)pixels.Length);
            try
            {
                return CanvasBitmap.CreateFromBytes(ctrl, source.Wrap(), width, height, format);
            }
            finally
            {
                // Win2D has copied the pixels; a late read now fails instead of reading freed memory.
                source.Close();
            }
        }
    }

    /// <summary>Straight alpha to premultiplied, as Win2D reads every bitmap; alpha 0 comes out all zero.
    /// Either channel order: alpha is the fourth byte in both.</summary>
    public static void Premultiply(byte* rows, int width, int count, int stride)
    {
        bool useSimd = Vector128.IsHardwareAccelerated;
        var alphaMask = Vector128.Create(0xFF000000u).AsByte(); // selects byte 3 (alpha) of each pixel
        // Duplicates pixel 0's alpha (lane 3) across lanes 0..3 and pixel 1's alpha (lane 7) across lanes 4..7.
        var broadcastA = Vector128.Create((ushort)3, 3, 3, 3, 7, 7, 7, 7);
        var c128 = Vector128.Create((ushort)128);
        int vecEnd = useSimd ? width - 3 : 0;

        for (int y = 0; y < count; y++)
        {
            byte* p = rows + (long)y * stride;
            int x = 0;
            for (; x < vecEnd; x += 4, p += 16)
            {
                var px = Vector128.Load(p);
                var alphas = px & alphaMask;
                if (alphas == alphaMask) continue; // all 4 pixels opaque: nothing to change
                if (alphas == Vector128<byte>.Zero)
                {
                    Vector128<byte>.Zero.Store(p); // all 4 pixels transparent: zero RGB too
                    continue;
                }
                // Widen 16 bytes -> two 8-ushort vectors (2 pixels each) so c * a fits without overflow.
                var (lo, hi) = Vector128.Widen(px);
                // Exact division-free / 255 for all 0..255: t = c * a + 128; (t + (t >> 8)) >> 8 == (c * a + 127) / 255.
                var tLo = lo * Vector128.Shuffle(lo, broadcastA) + c128;
                var tHi = hi * Vector128.Shuffle(hi, broadcastA) + c128;
                var premul = Vector128.Narrow((tLo + (tLo >>> 8)) >>> 8, (tHi + (tHi >>> 8)) >>> 8);
                // Keep each pixel's original alpha byte, taking premultiplied RGB from premul.
                Vector128.ConditionalSelect(alphaMask, px, premul).Store(p);
            }
            // Scalar tail for the last 0..3 pixels when width is not a multiple of 4.
            for (; x < width; x++, p += 4)
            {
                int a = p[3];
                if (a < 255)
                {
                    p[0] = (byte)((p[0] * a + 127) / 255);
                    p[1] = (byte)((p[1] * a + 127) / 255);
                    p[2] = (byte)((p[2] * a + 127) / 255);
                }
            }
        }
    }

    /// <summary>Writes packed pixels into the top-left of <paramref name="target"/>, read where they are.</summary>
    public static void SetPixels(CanvasBitmap target, ReadOnlySpan<byte> pixels, int width, int height)
    {
        fixed (byte* data = pixels)
        {
            var source = new SpanBuffer(data, (uint)pixels.Length);
            try
            {
                target.SetPixelBytes(source.Wrap(), 0, 0, width, height);
            }
            finally
            {
                source.Close();
            }
        }
    }

    /// <summary>The bytes behind a locked <c>SoftwareBitmap</c> buffer; valid while <paramref name="reference"/> is open.</summary>
    public static byte* Bytes(IMemoryBufferReference reference)
    {
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((IWinRTObject)reference).NativeObject.ThisPtr,
            in IID_IMemoryBufferByteAccess, out nint access));
        try
        {
            byte* data;
            uint capacity;
            // IMemoryBufferByteAccess::GetBuffer, the first slot after IUnknown's.
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, int>)(*(nint**)access)[3])(
                access, &data, &capacity));
            return data;
        }
        finally
        {
            Marshal.Release(access);
        }
    }

    /// <summary>The IBuffer, valid for one call: the WinRT wrapper lives until a GC, the pointer until Close.</summary>
    [GeneratedComClass]
    private sealed partial class SpanBuffer(byte* data, uint length) : IBufferAbi, IBufferByteAccess, ClosableStream.IAgileObject
    {
        private const int S_OK = 0, E_FAIL = unchecked((int)0x80004005), E_ACCESSDENIED = unchecked((int)0x80070005);
        private byte* _data = data;

        public IBuffer Wrap()
        {
            nint unknown = Wrappers.GetOrCreateComInterfaceForObject(this, CreateComInterfaceFlags.None);
            try
            {
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in IID_IBuffer, out nint buffer));
                try
                {
                    return MarshalInterface<IBuffer>.FromAbi(buffer);
                }
                finally
                {
                    Marshal.Release(buffer);
                }
            }
            finally
            {
                Marshal.Release(unknown);
            }
        }

        public void Close() => _data = null;

        int IInspectable.GetIids(uint* count, Guid** iids)
        {
            *count = 0;
            *iids = null;
            return S_OK;
        }

        int IInspectable.GetRuntimeClassName(nint* name)
        {
            *name = 0;
            return S_OK;
        }

        int IInspectable.GetTrustLevel(int* level)
        {
            *level = 0;
            return S_OK;
        }

        int IBufferAbi.GetCapacity(uint* value)
        {
            *value = length;
            return S_OK;
        }

        int IBufferAbi.GetLength(uint* value)
        {
            *value = length;
            return S_OK;
        }

        int IBufferAbi.SetLength(uint value) => E_ACCESSDENIED;

        int IBufferByteAccess.Buffer(byte** value)
        {
            *value = _data;
            return _data != null ? S_OK : E_FAIL;
        }
    }

    /// <summary>CsWinRT asks for it before it wraps a pointer as <see cref="IBuffer"/>.</summary>
    [GeneratedComInterface]
    [Guid("AF86E2E0-B12D-4c6a-9C5A-D7AA65101E90")]
    internal partial interface IInspectable
    {
        [PreserveSig] int GetIids(uint* count, Guid** iids);
        [PreserveSig] int GetRuntimeClassName(nint* name);
        [PreserveSig] int GetTrustLevel(int* level);
    }

    /// <summary>Windows.Storage.Streams.IBuffer's vtable.</summary>
    [GeneratedComInterface]
    [Guid("905A0FE0-BC53-11DF-8C49-001E4FC686DA")]
    internal partial interface IBufferAbi : IInspectable
    {
        [PreserveSig] int GetCapacity(uint* value);
        [PreserveSig] int GetLength(uint* value);
        [PreserveSig] int SetLength(uint value);
    }

    /// <summary>How Win2D reaches the bytes behind an IBuffer (robuffer.h).</summary>
    [GeneratedComInterface]
    [Guid("905a0fef-bc53-11df-8c49-001e4fc686da")]
    internal partial interface IBufferByteAccess
    {
        [PreserveSig] int Buffer(byte** value);
    }
}
