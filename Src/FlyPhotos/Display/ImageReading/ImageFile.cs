#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Services;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// Pure I/O session for one file being decoded, shared by every reader in a pipeline run. All access to the file
/// goes through it, so three rules live in one place:
/// <list type="bullet">
/// <item>Trying several readers opens the file once: they share one stream, one cached WIC decoder, and one copy of the bytes.</item>
/// <item>For a full read or the bytes, a network file is read whole in one go and its handle closed at once (#87):
/// fewer round trips, and a decoder can't hold the file open and block deleting or renaming it.</item>
/// <item>A native library that opens the file by path gets it with our handle closed and our bytes dropped.</item>
/// </list>
/// A reader asks for one of: <see cref="GetStreamAsync"/> (decodes the whole file),
/// <see cref="GetPartialReadStreamAsync"/> (reads a part), <see cref="GetBytesAsync"/> (keeps or parses the bytes),
/// <see cref="ReleaseForPathReader"/> (a library opens the path), or <see cref="GetBytesIfNetworkAsync"/> (a library
/// that takes either). Which to pick, and who disposes what: "Writing a reader" in
/// docs/work/20261124-reader-file-access/stream-handling.md.
/// <para>
/// Owns no format, dimension, or policy state. Dispose when the decode is done. Not thread-safe: a pipeline runs
/// its readers one at a time.
/// </para>
/// </summary>
internal sealed class ImageFile : IDisposable
{
    /// <summary>
    /// The shared stream, opened by the first reader that asks; null when closed. A local file's is shcore's
    /// stream on the file; a network file's reads <see cref="_bytes"/> once a full read was asked for.
    /// </summary>
    private IRandomAccessStream? _stream;

    /// <summary>Owns <see cref="_stream"/> when backed by <see cref="_bytes"/> or a network partial-read handle.</summary>
    private ClosableStream.Opened? _overBytes;

    /// <summary>Open handle backing a network partial-read stream; reused if promoted to a full read, closed with <see cref="_overBytes"/>.</summary>
    private SafeFileHandle? _partialHandle;

    /// <summary>
    /// <see cref="_stream"/> serves a full read. Matters for a local file, whose partial-read stream is promoted on
    /// the first full read; on a share it is true exactly when the stream reads <see cref="_bytes"/>.
    /// </summary>
    private bool _streamReadyForFullRead;

    /// <summary>The whole file, read by the first reader that needs it; null until then and after a release.</summary>
    private byte[]? _bytes;

    /// <summary>Whether the file is on a network share; asked once, on first use.</summary>
    private bool? _isNetwork;

    /// <summary>Cached WIC decoder over <see cref="_stream"/>; cleared whenever the stream closes or changes.</summary>
    private BitmapDecoder? _wicDecoder;

    /// <summary>Opens nothing: the file is opened lazily by the first reader that asks for its stream or bytes.</summary>
    public ImageFile(string path) => Path = path;

    /// <summary>
    /// The file's full path, for log messages and extension checks. A native library that decodes from the path
    /// takes it from <see cref="ReleaseForPathReader"/> instead. Opening it directly is only for a read that keeps
    /// the shared stream for later use (the Magick size ping, MagicScaler's local preview).
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Whether the file is on a network share (UNC path or mapped drive). Parallel path readers use this to
    /// avoid opening separate streams over the network.
    /// </summary>
    internal bool IsNetwork => _isNetwork ??= StorageOps.ShouldBufferFile(Path);

    /// <summary>Number of times this session opened a stream handle on the file (for open-count verification tests).</summary>
    internal int StreamOpenCount { get; private set; }

    /// <summary>
    /// Cached WIC decoder over the partial-read stream, reused across header probe, thumbnail extraction,
    /// and resized decode so WIC opens the file only once.
    /// </summary>
    public async Task<BitmapDecoder> GetWicDecoderAsync()
    {
        if (_wicDecoder != null) return _wicDecoder;
        return _wicDecoder = await BitmapDecoder.CreateAsync(await GetPartialReadStreamAsync());
    }

    /// <summary>Drops any cached codec decoder (e.g. after a format switch) without closing the shared stream.</summary>
    public void ResetCachedDecoders() => _wicDecoder = null;

    /// <summary>Reads up to <paramref name="maxBytes"/> from the start of the file over the shared partial stream.</summary>
    public async Task<byte[]> ReadHeaderBytesAsync(int maxBytes)
    {
        var (bytes, _) = await ReadHeaderWithLengthAsync(maxBytes);
        return bytes;
    }

    /// <summary>Reads up to <paramref name="maxBytes"/> from offset 0 alongside total stream byte length.</summary>
    public async Task<(byte[] Bytes, long StreamLength)> ReadHeaderWithLengthAsync(int maxBytes)
    {
        var stream = await GetPartialReadStreamAsync();
        var buf = new byte[maxBytes];
        var read = await stream.ReadAsync(buf.AsBuffer(), (uint)maxBytes, InputStreamOptions.None);
        var len = (int)read.Length;
        return (len == maxBytes ? buf : buf[..len], (long)stream.Size);
    }

    /// <summary>
    /// The shared stream, rewound to the start, for a reader that decodes the whole file (a WIC full decode,
    /// <c>CanvasBitmap.LoadAsync</c>). Locally it is shcore's stream on the file, the fastest WIC source measured.
    /// On a share the file is read whole first and the stream reads those bytes, because WIC's many small reads
    /// would each be a round trip and the handle would stay open. Owned here: readers must not dispose it.
    /// </summary>
    public Task<IRandomAccessStream> GetStreamAsync() => OpenStreamAsync(fullRead: true);

    /// <summary>
    /// The shared stream, rewound to the start, for a reader that needs only part of the file (the header, an
    /// embedded thumbnail, a capped decode, a size probe). A network file is read in place, so a thumbnail
    /// doesn't cost a whole-file read; a later full read replaces it with the whole file, once.
    /// Owned here: readers must not dispose it.
    /// </summary>
    public Task<IRandomAccessStream> GetPartialReadStreamAsync() => OpenStreamAsync(fullRead: false);

    /// <summary>
    /// The whole file in memory, for a reader that keeps the bytes (animators, multi-page images) or a library
    /// that parses them (libheif for AVIF). Read once and shared: on a share the full-read stream reads the same
    /// array; locally it is copied from an open full-read stream, or read from disk.
    /// The array is never pooled or freed by us, so a decoded item may keep it; an item that needs a stream over it
    /// opens its own <see cref="ClosableStream"/> and disposes that.
    /// </summary>
    public async Task<byte[]> GetBytesAsync()
    {
        if (_bytes != null) return _bytes;
        if (IsNetwork)
        {
            // A stream open here reads the share in place (a full-read one would have set _bytes): read from
            // the same handle and close it, so the handle isn't held while the reader decodes.
            if (await PromotePartialHandleToBytesAsync() is { } promoted) return promoted;
            CloseStreamOnly();
            return _bytes = await File.ReadAllBytesAsync(Path);
        }
        return _bytes = _stream != null && _streamReadyForFullRead
            ? await StorageOps.GetInMemByteArray(await GetStreamAsync())
            : await File.ReadAllBytesAsync(Path);
    }

    /// <summary>
    /// The bytes on a network share, else null; for a library that reads either a path or bytes (MagicScaler,
    /// libheif). On a share each open by path is a round trip (~10 ms), so the library gets the bytes, read once
    /// and shared with the pipeline. Locally the path is as fast and needs no whole-file array.
    /// On null, open the path: through <see cref="ReleaseForPathReader"/>, unless the reader still needs the shared
    /// stream (MagicScaler's small-image branch).
    /// </summary>
    public async Task<byte[]?> GetBytesIfNetworkAsync() => IsNetwork ? await GetBytesAsync() : null;

    /// <summary>
    /// Closes the shared stream, drops the cached bytes and returns <see cref="Path"/>, for a native library that
    /// opens the file itself (libheif, DirectXTex, ImageMagick, rawler, resvg, Windows.Data.Pdf, the PSD reader).
    /// Its decode can take seconds: our handle would block deleting or renaming the file, and the bytes (an
    /// oversized AVIF's, say) would stay in memory for nothing. A later reader in the chain opens or reads again.
    /// Decoded items that kept the bytes keep their own reference.
    /// </summary>
    public string ReleaseForPathReader()
    {
        CloseStream();
        return Path;
    }

    /// <summary>Closes the stream and drops the cached bytes; decoded items never hold our stream.</summary>
    public void Dispose() => CloseStream();

    /// <summary>Opens the shared stream on first use, or replaces a network partial-read one for a full read.</summary>
    private async Task<IRandomAccessStream> OpenStreamAsync(bool fullRead)
    {
        // A local stream opened for a partial read serves a full read as it is; a network one is promoted to bytes.
        if (_stream != null && fullRead && !_streamReadyForFullRead)
        {
            if (IsNetwork)
            {
                if (await PromotePartialHandleToBytesAsync() == null) CloseStreamOnly();
            }
            else _streamReadyForFullRead = true;
        }

        if (_stream == null)
        {
            StreamOpenCount++;
            if (IsNetwork)
            {
                if (fullRead)
                {
                    _bytes ??= await File.ReadAllBytesAsync(Path);
                    _overBytes = ClosableStream.Open(_bytes);
                }
                else
                {
                    var handle = File.OpenHandle(Path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    _overBytes = ClosableStream.Open(handle);
                    _partialHandle = handle;
                }
                _stream = _overBytes.Stream;
            }
            else
            {
                _stream = await StorageOps.GetWin2DPerformantStream(Path);
            }
            _streamReadyForFullRead = fullRead;
        }
        _stream.Seek(0);
        return _stream;
    }

    /// <summary>Reads the whole network file over the open partial-read handle, then closes it; null when no such handle is open.</summary>
    private async Task<byte[]?> PromotePartialHandleToBytesAsync()
    {
        if (_partialHandle is not { } handle) return null;
        try { return _bytes ??= await ReadAllBytesAsync(handle); }
        finally { CloseStreamOnly(); }
    }

    /// <summary>Reads the file behind <paramref name="handle"/> from the start; throws when it does not fit in one array.</summary>
    private static async Task<byte[]> ReadAllBytesAsync(SafeFileHandle handle)
    {
        long length = RandomAccess.GetLength(handle);
        if (length > Array.MaxLength)
            throw new IOException("The file is larger than 2 GB.");
        var bytes = new byte[length];
        int offset = 0;
        while (offset < bytes.Length)
        {
            int read = await RandomAccess.ReadAsync(handle, bytes.AsMemory(offset), offset);
            if (read == 0) break;
            offset += read;
        }
        return offset == bytes.Length ? bytes : bytes[..offset];
    }

    /// <summary>Closes the stream and drops the bytes.</summary>
    private void CloseStream()
    {
        CloseStreamOnly();
        _bytes = null;
    }

    /// <summary>Closes the stream but keeps the bytes, which a network full read is about to use.</summary>
    private void CloseStreamOnly()
    {
        _wicDecoder = null;
        if (_overBytes != null) _overBytes.Dispose(); // disposes _stream and any _partialHandle too
        else _stream?.Dispose();
        (_stream, _overBytes, _partialHandle) = (null, null, null);
    }
}
