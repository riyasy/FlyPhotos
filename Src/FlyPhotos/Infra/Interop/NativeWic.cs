#nullable enable
using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Storage.Streams;
using WinRT;

namespace FlyPhotos.Infra.Interop;

/// <summary>
/// Native WIC through raw vtables, for what WinRT's BitmapDecoder doesn't expose: an image's ICC profile
/// (<c>GetColorContexts</c>) and its pixels in memory of our own.
/// </summary>
internal static unsafe partial class NativeWic
{
    private const uint WINCODEC_SDK_VERSION2 = 0x0237;
    private const int WICColorContextProfile = 1;
    private const ushort VT_UI2 = 18, VT_UI4 = 19, VT_LPSTR = 30, VT_LPWSTR = 31, VT_BLOB = 65;
    private const uint GenericRead = 0x80000000;
    private const int Rotate90 = 1, Rotate180 = 2, Rotate270 = 3, FlipHorizontal = 8, FlipVertical = 16;
    /// <summary>Larger profiles are treated as malformed.</summary>
    public const int MaxProfileSize = 4 << 20;
    private static readonly Guid IID_IStream = new("0000000c-0000-0000-C000-000000000046");
    private static readonly Guid PixelFormat24bppBGR = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");
    private static readonly Guid PixelFormat32bppBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
    private static readonly Guid PixelFormat32bppPBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc910");

    /// <summary>The WIC factory, made once: it is free-threaded and lives as long as the process.</summary>
    private static readonly nint Factory = CreateFactory();

    /// <summary>The ICC profile of page <paramref name="index"/>, or null and whether its EXIF says Adobe RGB (a camera's
    /// mode: ColorSpace uncalibrated, Interop R03). WIC, so every container WIC reads works. Moves the stream.</summary>
    public static (byte[]? Icc, bool AdobeRgb) FromImage(IRandomAccessStream stream, uint index = 0) =>
        OnFrame(stream, index, Profile);

    /// <summary>Page <paramref name="index"/> as BGRA8 with straight alpha in memory of our own, EXIF-oriented, with no
    /// colour management, for a conversion that premultiplies (<c>Layout.StraightBgra</c>): no SoftwareBitmap, so the
    /// pixels exist once. Null for CMYK or no codec. Moves the stream.</summary>
    public static NativeImage? Decode(IRandomAccessStream stream, uint index = 0) => OnFrame(stream, index, Pixels);

    internal delegate void CopyRows(int y, int count, Span<byte> pixels);

    public static bool HasIdentityOrientation(IRandomAccessStream stream) =>
        OnFrame(stream, 0, frame => Orientation(frame) == 0);

    public static bool SupportsTiffBands(IRandomAccessStream stream, int maxRowsPerStrip = 1024) => OnFrame(stream, 0, frame =>
    {
        Guid format;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)VTable(frame)[4])(frame, &format));
        if (format != PixelFormat24bppBGR && format != PixelFormat32bppBGRA && format != PixelFormat32bppPBGRA)
            return false;
        if (Orientation(frame) != 0) return false;

        uint width, height;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)VTable(frame)[3])(frame, &width, &height));
        return HasIndependentTiffBands(frame, height, maxRowsPerStrip);
    });

    // Parallel band reads only help when WIC can seek to strips/tiles independently: uncompressed, tiled, or small strips.
    private static bool HasIndependentTiffBands(nint frame, uint height, int maxRowsPerStrip)
    {
        nint reader = QueryReader(frame);
        if (reader == 0) return false;
        try
        {
            if (ReadUInt(reader, "/ifd/{ushort=259}") == 1) return true; // Compression: uncompressed
            if (ReadUInt(reader, "/ifd/{ushort=322}") > 0) return true;  // TileWidth: tiled TIFF
            int rowsPerStrip = ReadUInt(reader, "/ifd/{ushort=278}");    // RowsPerStrip
            return rowsPerStrip > 0 && rowsPerStrip <= maxRowsPerStrip && (uint)rowsPerStrip < height;
        }
        finally
        {
            Release(reader);
        }
    }

    /// <summary>Reads an unrotated RGB or grayscale JPEG through one WIC source. Callers must request
    /// consecutive rows to keep WIC from restarting the JPEG decode.</summary>
    public static bool WithJpegRows(IRandomAccessStream stream, int width, Action<CopyRows> read) =>
        OnFrame(stream, 0, frame =>
        {
            Guid format;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)VTable(frame)[4])(frame, &format));
            if (IsCmyk(format) || Orientation(frame) != 0) return false;

            var converter = CreateBgraConverter(frame);
            try
            {
                read((y, count, pixels) => CopyBgraRows(converter, width, y, count, pixels));
                return true;
            }
            finally
            {
                Release(converter);
            }
        });

    public static void DecodeJpegBand(ReadOnlySpan<byte> jpeg, int width, int y, int count, Span<byte> pixels)
    {
        fixed (byte* data = jpeg)
        {
            nint stream = CreateMemoryStream(data, (uint)jpeg.Length);
            nint decoder = 0;
            try
            {
                decoder = DecoderFromStream(stream);
                if (decoder == 0) throw new System.IO.InvalidDataException("WIC could not open the JPEG band.");
                DecodeBgraBand(decoder, width, y, count, pixels);
            }
            finally
            {
                Release(decoder);
                Release(stream);
            }
        }
    }

    public static void DecodeTiffBand(string path, int width, int y, int count, Span<byte> pixels)
    {
        var decoder = DecoderFromFile(path);
        try { DecodeBgraBand(decoder, width, y, count, pixels, premultiplied: true); }
        finally { Release(decoder); }
    }

    private static void DecodeBgraBand(nint decoder, int width, int y, int count, Span<byte> pixels,
        bool premultiplied = false)
    {
        nint frame = GetFrame(decoder, 0), converter = 0;
        try
        {
            converter = CreateBgraConverter(frame, premultiplied);
            CopyBgraRows(converter, width, y, count, pixels);
        }
        finally
        {
            Release(converter);
            Release(frame);
        }
    }

    private static void CopyBgraRows(nint source, int width, int y, int count, Span<byte> pixels)
    {
        int* bounds = stackalloc int[4] { 0, y, width, count };
        fixed (byte* p = pixels)
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int*, uint, uint, byte*, int>)VTable(source)[7])(
                source, bounds, (uint)width * 4, (uint)pixels.Length, p));
    }

    /// <summary>Whether the RAW at <paramref name="path"/> was shot in the camera's Adobe RGB mode, which its embedded
    /// preview is then encoded in. False when no codec reads it.</summary>
    public static bool RawSaysAdobeRgb(string path)
    {
        nint decoder = 0;
        try
        {
            // IWICImagingFactory::CreateDecoderFromFilename (slot 3): read access, metadata on demand.
            fixed (char* name = path)
                if (((delegate* unmanaged[Stdcall]<nint, char*, Guid*, uint, int, nint*, int>)VTable(Factory)[3])(
                        Factory, name, null, GenericRead, 0, &decoder) < 0) return false;
            return OnFrame(decoder, 0, RawFrameSaysAdobeRgb);
        }
        finally
        {
            Release(decoder);
        }
    }

    // Opens page index of the stream for read; default when no codec takes it.
    private static T? OnFrame<T>(IRandomAccessStream stream, uint index, Func<nint, T> read)
    {
        nint ras = MarshalInterface<IRandomAccessStream>.FromManaged(stream);
        nint istream = 0, decoder = 0;
        try
        {
            var iid = IID_IStream;
            Marshal.ThrowExceptionForHR(CreateStreamOverRandomAccessStream(ras, &iid, &istream));
            decoder = DecoderFromStream(istream);
            return decoder == 0 ? default : OnFrame(decoder, index, read);
        }
        finally
        {
            Release(decoder);
            Release(istream);
            Release(ras);
        }
    }

    // IWICImagingFactory::CreateDecoderFromStream (slot 4), metadata on demand; 0 when no codec takes the stream.
    private static nint DecoderFromStream(nint stream)
    {
        nint decoder = 0;
        return ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, int, nint*, int>)VTable(Factory)[4])(
            Factory, stream, null, 0, &decoder) < 0 ? 0 : decoder;
    }

    private static nint DecoderFromFile(string path)
    {
        nint decoder;
        fixed (char* name = path)
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, char*, Guid*, uint, int, nint*, int>)VTable(Factory)[3])(
                Factory, name, null, GenericRead, 0, &decoder));
        return decoder;
    }

    private static T OnFrame<T>(nint decoder, uint index, Func<nint, T> read)
    {
        nint frame = GetFrame(decoder, index);
        try
        {
            return read(frame);
        }
        finally
        {
            Release(frame);
        }
    }

    private static nint GetFrame(nint decoder, uint index)
    {
        nint frame;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)VTable(decoder)[13])(decoder, index, &frame));
        return frame;
    }

    private static (byte[]? Icc, bool AdobeRgb) Profile(nint frame) =>
        FirstIccProfile(frame) is { } icc ? (icc, false) : (null, ExifSaysAdobeRgb(frame));

    // Through a converter to BGRA, then a flip/rotator (EXIF orientation) read in one call: a converter over a
    // rotator reads it in strips, and each strip of a quarter turn decodes the whole frame again.
    // IWICBitmapSource is GetSize (slot 3), GetPixelFormat (4) and CopyPixels (7); both helpers' Initialize is slot 8.
    private static NativeImage? Pixels(nint frame)
    {
        Guid format;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)VTable(frame)[4])(frame, &format));
        if (IsCmyk(format)) return null; // WinRT applies a CMYK profile; a format converter alone would not
        nint rotator = 0, converter = 0;
        byte* pixels = null;
        try
        {
            converter = CreateBgraConverter(frame);
            nint source = converter;
            if (Orientation(frame) is var options and not 0)
            {
                // IWICImagingFactory::CreateBitmapFlipRotator (slot 13).
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)VTable(Factory)[13])(Factory, &rotator));
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int, int>)VTable(rotator)[8])(rotator, converter, options));
                source = rotator;
            }
            uint width, height;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)VTable(source)[3])(source, &width, &height));
            long length = (long)width * height * 4;
            if (length > int.MaxValue) return null; // over 2 GB: too big for one buffer, the WinRT route decides
            pixels = (byte*)NativeMemory.Alloc((nuint)length);
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, void*, uint, uint, byte*, int>)VTable(source)[7])(
                source, null, width * 4, (uint)length, pixels));
            var image = new NativeImage(NativeImage.Owner.NativeMemory, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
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

    private static nint CreateBgraConverter(nint frame, bool premultiplied = false)
    {
        nint converter;
        // IWICImagingFactory::CreateFormatConverter (slot 10): no dither, palette or alpha threshold.
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)VTable(Factory)[10])(Factory, &converter));
        var bgra = premultiplied ? PixelFormat32bppPBGRA : PixelFormat32bppBGRA;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, int, nint, double, int, int>)VTable(converter)[8])(
            converter, frame, &bgra, 0, 0, 0.0, 0);
        if (hr >= 0) return converter;
        Release(converter);
        Marshal.ThrowExceptionForHR(hr);
        return 0;
    }

    // GUID_WICPixelFormat32bppCMYK, 64bppCMYK, 40bppCMYKAlpha and 80bppCMYKAlpha differ from BGRA in the last byte only.
    private static bool IsCmyk(Guid format)
    {
        Span<byte> f = stackalloc byte[16], bgra = stackalloc byte[16];
        format.TryWriteBytes(f);
        PixelFormat32bppBGRA.TryWriteBytes(bgra);
        return f[..15].SequenceEqual(bgra[..15]) && f[15] is 0x1c or 0x1f or 0x2c or 0x2d;
    }

    // EXIF orientation 1–8 as WIC flip/rotate options, which flip and then rotate clockwise.
    private static int Orientation(nint frame)
    {
        nint reader = QueryReader(frame);
        if (reader == 0) return 0;
        try
        {
            return ReadUInt(reader, "System.Photo.Orientation") switch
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

    private static bool MarksAdobeRgb(nint reader, string colorSpace, string interopIndex)
    {
        Span<byte> index = stackalloc byte[4];
        return ReadUInt(reader, colorSpace) == 0xFFFF && index[..ReadAscii(reader, interopIndex, index)].SequenceEqual("R03"u8);
    }

    // A DNG names its preview's space (3 Adobe RGB). WIC's RAW decoder hides the Interop index, so the uncalibrated ColorSpace
    // alone marks Adobe RGB, though not for Canon, which writes it in other modes too: Canon, Nikon, Pentax use their MakerNote.
    private static bool RawFrameSaysAdobeRgb(nint frame)
    {
        nint reader = QueryReader(frame);
        if (reader == 0) return false;
        try
        {
            if (ReadUInt(reader, "/ifd/{ushort=50970}") is var dngPreview and >= 0) return dngPreview == 3;
            Span<byte> make = stackalloc byte[16];
            make = make[..ReadAscii(reader, "/ifd/{ushort=271}", make)];
            if (Is(make, "Sony"u8) || Is(make, "Fujifilm"u8) || Is(make, "Olympus"u8) || Is(make, "OM Digital"u8))
                return ReadUInt(reader, "/ifd/exif/{ushort=40961}") == 0xFFFF;
            if (Is(make, "Panasonic"u8) || Is(make, "Leica"u8)) return PreviewSaysAdobeRgb(reader);
            return MakerNoteSaysAdobeRgb(reader, canon: Is(make, "Canon"u8));
        }
        finally
        {
            Release(reader);
        }

        static bool Is(ReadOnlySpan<byte> make, ReadOnlySpan<byte> maker) =>
            make.Length >= maker.Length && Ascii.EqualsIgnoreCase(make[..maker.Length], maker);
    }

    // A RW2 (Leica's RWL too) keeps the camera's EXIF only in the JPEG it embeds (tag 0x2E), which then reads like any camera JPEG.
    private static bool PreviewSaysAdobeRgb(nint reader)
    {
        PropVariant v = default;
        nint stream = 0, decoder = 0;
        try
        {
            var jpeg = Blob(reader, "/ifd/{ushort=46}", &v);
            if (jpeg.IsEmpty) return false;
            fixed (byte* data = jpeg)
            {
                stream = CreateMemoryStream(data, (uint)jpeg.Length);
                decoder = DecoderFromStream(stream);
                return decoder != 0 && OnFrame(decoder, 0, ExifSaysAdobeRgb);
            }
        }
        finally
        {
            Release(decoder);
            Release(stream);
            PropVariantClear(&v);
        }
    }

    // IWICImagingFactory::CreateStream (slot 14) and IWICStream::InitializeFromMemory (slot 16).
    // The caller keeps the input buffer alive until all reads have finished.
    private static nint CreateMemoryStream(byte* data, uint length)
    {
        nint stream;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)VTable(Factory)[14])(Factory, &stream));
        int hr = ((delegate* unmanaged[Stdcall]<nint, byte*, uint, int>)VTable(stream)[16])(stream, data, length);
        if (hr >= 0) return stream;
        Release(stream);
        Marshal.ThrowExceptionForHR(hr);
        return 0;
    }

    // Nikon: "Nikon\0", a version, a TIFF header its offsets count from (tag 0x1E, 2 Adobe RGB). Pentax: "AOC\0" or
    // "PENTAX \0", the byte order, the IFD (tag 0x37, 1 Adobe RGB). Canon: a bare little-endian IFD (tag 0xB4, 2 Adobe RGB).
    private static bool MakerNoteSaysAdobeRgb(nint reader, bool canon)
    {
        PropVariant v = default;
        try
        {
            var note = Blob(reader, "/ifd/exif/{ushort=37500}", &v);
            ReadOnlySpan<byte> ifd = note;
            bool littleEndian = true;
            int tag = 0xB4, adobe = 2;
            if (note.Length >= 18 && note.StartsWith("Nikon\0"u8))
            {
                var tiff = note[10..];
                littleEndian = tiff[0] == 'I';
                uint offset = littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..]) : BinaryPrimitives.ReadUInt32BigEndian(tiff[4..]);
                if (offset > (uint)tiff.Length) return false;
                ifd = tiff[(int)offset..];
                tag = 0x1E;
            }
            else if (note.Length >= 12 && (note.StartsWith("AOC\0"u8) || note.StartsWith("PENTAX \0"u8)))
            {
                int at = note[0] == 'A' ? 6 : 10;
                var order = note.Slice(at - 2, 2);
                if (!order.SequenceEqual("II"u8) && !order.SequenceEqual("MM"u8)) return false;
                littleEndian = order[0] == 'I';
                ifd = note[at..];
                (tag, adobe) = (0x37, 1);
            }
            else if (!canon) return false;
            // Malformed notes end the walk rather than throw.
            int count = ifd.Length < 2 ? 0 : Math.Min(Read16(ifd, littleEndian), (ifd.Length - 2) / 12);
            for (int i = 0; i < count; i++)
            {
                var entry = ifd.Slice(2 + i * 12, 12);
                if (Read16(entry, littleEndian) == tag && Read16(entry[2..], littleEndian) == 3)
                    return Read16(entry[8..], littleEndian) == adobe;
            }
            return false;
        }
        finally
        {
            PropVariantClear(&v);
        }

        static int Read16(ReadOnlySpan<byte> s, bool littleEndian) =>
            littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);
    }

    // The BLOB at name, read in place while v lives (the caller clears it); empty when there is none.
    private static ReadOnlySpan<byte> Blob(nint reader, string name, PropVariant* v)
    {
        fixed (char* n = name)
            if (GetMetadataByName(reader, n, v) < 0 || v->Type != VT_BLOB) return default;
        // A BLOB is its size, then (pointer-aligned) its data.
        return new ReadOnlySpan<byte>((byte*)v->Value2, (int)(uint)v->Value);
    }

    // The ASCII text at name copied into buffer, cut to fit; its length, 0 when there is none.
    private static int ReadAscii(nint reader, string name, Span<byte> buffer)
    {
        PropVariant v = default;
        try
        {
            fixed (char* n = name)
                if (GetMetadataByName(reader, n, &v) < 0 || v.Value == 0 || v.Type is not (VT_LPSTR or VT_LPWSTR)) return 0;
            int length = 0;
            for (; length < buffer.Length; length++)
            {
                int c = v.Type == VT_LPSTR ? ((byte*)v.Value)[length] : ((char*)v.Value)[length];
                if (c == 0) break;
                buffer[length] = (byte)c;
            }
            return length;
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

    // The value at name when it is a 16- or 32-bit number (up to int.MaxValue), else -1.
    private static int ReadUInt(nint reader, string name)
    {
        PropVariant v = default;
        try
        {
            fixed (char* n = name)
                return GetMetadataByName(reader, n, &v) < 0 ? -1 : v.Type switch
                {
                    VT_UI2 => (ushort)v.Value,
                    VT_UI4 => (int)Math.Min((uint)v.Value, int.MaxValue),
                    _ => -1
                };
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
}
