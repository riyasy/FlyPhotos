// FlyNativeLibJxl: Fly's JPEG XL reader on libjxl (BSD-3-Clause, linked statically).
// Benchmarks against the Windows codecs: docs/work/20261221-jxl-memory-and-oversized.

#include "JxlReader.h"

#include <Windows.h>

#include <algorithm>
#include <climits>
#include <cstring>
#include <memory>
#include <new>
#include <vector>

#include <jxl/decode_cxx.h>
#include <jxl/thread_parallel_runner_cxx.h>

namespace {

constexpr int kTileSize = 1024;               // TileLevel.Size
constexpr int kGutter = 2;                    // TileLevel.Gutter
constexpr int kTileStride = kTileSize + 2 * kGutter;
constexpr size_t kMaxIccBytes = 4u << 20;     // larger is malformed; the managed side caps it the same way
constexpr JxlPixelFormat kRgba8 = { 4, JXL_TYPE_UINT8, JXL_NATIVE_ENDIAN, 0 };
constexpr int kThreadedPieces = 2;            // a threaded decode reads the file in two chunks: as fast as one, with less buffered

/// Feeds a file to the decoder in chunks, so a preview that stops after the DC pass reads only what it needs.
class FileInput {
public:
    explicit FileInput(size_t chunk) : chunk_(chunk) {}
    ~FileInput() { if (file_ != INVALID_HANDLE_VALUE) CloseHandle(file_); }
    FileInput(const FileInput&) = delete;
    FileInput& operator=(const FileInput&) = delete;

    // Share delete and write so a rename, move or delete in Explorer is not blocked by a decode.
    bool Open(const wchar_t* path) {
        file_ = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
            OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
        return file_ != INVALID_HANDLE_VALUE;
    }

    /// Reads the file in `pieces` chunks of at least 1 MB. libjxl's threads work only on the groups the input so far
    /// unlocks, so a threaded decode fed 1 MB at a time runs on about one core.
    void SplitInto(int pieces) {
        LARGE_INTEGER size{};
        if (GetFileSizeEx(file_, &size) && size.QuadPart > 0)
            chunk_ = (std::max)(chunk_, static_cast<size_t>((std::min<int64_t>)(size.QuadPart / pieces + 1, 1LL << 30)));
    }

    /// Hands the decoder its unconsumed bytes plus the next chunk. FileReadError at the end of the file
    /// (the decoder still wants more: truncated), or on a read error or a non-JXL signature.
    JxlError Feed(JxlDecoder* dec) {
        size_t left = JxlDecoderReleaseInput(dec);
        if (closed_) return JxlError::DecodeError;
        if (left > 0) memmove(buf_.data(), buf_.data() + (size_ - left), left);
        // Grows with what the decoder keeps unconsumed, so a large box costs linear, not quadratic, copying.
        size_t want = (std::max)(chunk_, left);
        if (buf_.size() < left + want) buf_.resize(left + want);
        DWORD read = 0;
        if (!ReadFile(file_, buf_.data() + left, static_cast<DWORD>(want), &read, nullptr)) return JxlError::FileReadError;
        size_ = left + read;
        if (first_) {
            first_ = false;
            if (JxlSignatureCheck(buf_.data(), size_) < JXL_SIG_CODESTREAM) return JxlError::FileReadError;
        }
        if (JxlDecoderSetInput(dec, buf_.data(), size_) != JXL_DEC_SUCCESS) return JxlError::DecodeError;
        if (read < want) {
            JxlDecoderCloseInput(dec);
            closed_ = true;
        }
        return JxlError::Ok;
    }

private:
    HANDLE file_ = INVALID_HANDLE_VALUE;
    std::vector<uint8_t> buf_;
    size_t size_ = 0;
    size_t chunk_;
    bool first_ = true;
    bool closed_ = false;
};

bool IsCancelled(const volatile int32_t* cancel) { return cancel && *cancel != 0; }

// Orientations 5-8 transpose the image; libjxl applies them, so the output is the oriented size.
void OrientedSize(const JxlBasicInfo& info, int& w, int& h) {
    bool swap = info.orientation >= JXL_ORIENT_TRANSPOSE;
    w = static_cast<int>(swap ? info.ysize : info.xsize);
    h = static_cast<int>(swap ? info.xsize : info.ysize);
}

/// Asks for sRGB where libjxl converts without a CMS (XYB, lossy), then describes the pixels it will output:
/// sRGB as nclx (1, 13), anything else by an ICC profile the caller reads with ReadIcc.
void SetUpColor(JxlDecoder* dec, const JxlBasicInfo& info, PixelBuffer& out) {
    if (!info.uses_original_profile) {
        // By hand: JxlColorEncodingSetToSRGB is in the encoder library.
        JxlColorEncoding srgb{};
        srgb.color_space = info.num_color_channels == 1 ? JXL_COLOR_SPACE_GRAY : JXL_COLOR_SPACE_RGB;
        srgb.white_point = JXL_WHITE_POINT_D65;
        srgb.primaries = JXL_PRIMARIES_SRGB;
        srgb.transfer_function = JXL_TRANSFER_FUNCTION_SRGB;
        srgb.rendering_intent = JXL_RENDERING_INTENT_PERCEPTUAL;
        JxlDecoderSetPreferredColorProfile(dec, &srgb);
    }
    JxlColorEncoding enc;
    if (JxlDecoderGetColorAsEncodedProfile(dec, JXL_COLOR_PROFILE_TARGET_DATA, &enc) == JXL_DEC_SUCCESS &&
        enc.transfer_function == JXL_TRANSFER_FUNCTION_SRGB && enc.white_point == JXL_WHITE_POINT_D65 &&
        (enc.color_space == JXL_COLOR_SPACE_GRAY || enc.primaries == JXL_PRIMARIES_SRGB)) {
        out.nclxPrimaries = 1;
        out.nclxTransfer = 13;
    }
}

/// The ICC profile's size for the pixels' colour space, or 0 when SetUpColor described them as sRGB.
size_t IccSize(JxlDecoder* dec, const PixelBuffer& out) {
    if (out.nclxPrimaries != 0) return 0;
    size_t size = 0;
    if (JxlDecoderGetICCProfileSize(dec, JXL_COLOR_PROFILE_TARGET_DATA, &size) != JXL_DEC_SUCCESS) return 0;
    return size <= kMaxIccBytes ? size : 0;
}

void ReadIcc(JxlDecoder* dec, uint8_t* dst, size_t size, PixelBuffer& out) {
    if (size > 0 && JxlDecoderGetColorAsICCProfile(dec, JXL_COLOR_PROFILE_TARGET_DATA, dst, size) == JXL_DEC_SUCCESS)
        out.iccSize = static_cast<int>(size);
}

/// Single-threaded decodes only: the sums are not atomic. `sparse` is for a DC flush, which is the 1/8 image upsampled:
/// one sample per 8x8 block averages the same, plus the last row and column so that every box has one.
struct BoxReducer {
    int width, height, step, outW, outH;
    bool sparse;
    std::vector<uint32_t> sums;

    bool Sampled(size_t v, int size) const { return !sparse || (v & 7) == 4 || v == static_cast<size_t>(size) - 1; }

    void Add(size_t x, uint32_t* row, const uint8_t* px) const {
        uint32_t* s = row + (x / step) * 4;
        s[0] += px[0]; s[1] += px[1]; s[2] += px[2]; s[3] += px[3];
    }

    static void Callback(void* opaque, size_t x, size_t y, size_t n, const void* pixels) {
        auto& r = *static_cast<BoxReducer*>(opaque);
        if (!r.Sampled(y, r.height)) return;
        const uint8_t* src = static_cast<const uint8_t*>(pixels);
        uint32_t* row = r.sums.data() + static_cast<size_t>(y / r.step) * r.outW * 4;
        if (!r.sparse) {
            // One box at a time: a divide per box, not per pixel.
            for (size_t i = 0; i < n;) {
                size_t box = (x + i) / r.step, end = (std::min)(n, (box + 1) * r.step - x);
                uint32_t* s = row + box * 4;
                for (; i < end; ++i) {
                    const uint8_t* px = src + i * 4;
                    s[0] += px[0]; s[1] += px[1]; s[2] += px[2]; s[3] += px[3];
                }
            }
            return;
        }
        for (size_t i = (12 - (x & 7)) & 7; i < n; i += 8) r.Add(x + i, row, src + i * 4);
        size_t last = static_cast<size_t>(r.width) - 1;
        if (last >= x && last < x + n && (last & 7) != 4) r.Add(last, row, src + (last - x) * 4);
    }

    /// The sampled coordinates in [a, b) of an axis `size` long.
    int Samples(int a, int b, int size) const {
        if (!sparse) return b - a;
        int count = (b + 3) / 8 - (a + 3) / 8; // v = 4 (mod 8)
        if ((size - 1) >= a && (size - 1) < b && ((size - 1) & 7) != 4) ++count;
        return count;
    }

    void WriteTo(uint8_t* dst) const {
        for (int oy = 0; oy < outH; ++oy) {
            int bh = Samples(oy * step, (std::min)(height, (oy + 1) * step), height);
            for (int ox = 0; ox < outW; ++ox) {
                uint32_t count = static_cast<uint32_t>(bh * Samples(ox * step, (std::min)(width, (ox + 1) * step), width));
                const uint32_t* s = sums.data() + (static_cast<size_t>(oy) * outW + ox) * 4;
                for (int c = 0; c < 4; ++c) *dst++ = static_cast<uint8_t>((s[c] + count / 2) / count);
            }
        }
    }
};

/// Needs no lock: every tile byte, gutters included, comes from exactly one source pixel, so concurrent callbacks
/// from libjxl's worker threads never overlap.
struct TileWriter {
    uint8_t* const* tiles;
    int cols, rows, width, height;

    static int FloorDiv(int a, int b) { return a >= 0 ? a / b : -((-a + b - 1) / b); }

    static void Callback(void* opaque, size_t x, size_t y, size_t n, const void* pixels) {
        static_cast<TileWriter*>(opaque)->Write(static_cast<int>(x), static_cast<int>(y), static_cast<int>(n),
            static_cast<const uint32_t*>(pixels));
    }

    void Write(int x0, int y, int n, const uint32_t* src) const {
        int x1 = x0 + n;
        int yLo = y == 0 ? -kGutter : y, yHi = y == height - 1 ? y + kGutter : y;
        int xLo = x0 == 0 ? -kGutter : x0, xHi = x1 == width ? x1 + kGutter : x1;
        for (int dy = yLo; dy <= yHi; ++dy) {
            int r0 = FloorDiv(dy, kTileSize);
            for (int r = (std::max)(0, r0 - 1); r <= (std::min)(rows - 1, r0 + 1); ++r) {
                int ly = dy - (r * kTileSize - kGutter);
                if (ly < 0 || ly >= kTileStride) continue;
                int c0 = FloorDiv(xLo, kTileSize);
                for (int c = (std::max)(0, c0 - 1); c < cols; ++c) {
                    int tx0 = c * kTileSize - kGutter;
                    int a = (std::max)(xLo, tx0), b = (std::min)(xHi, tx0 + kTileStride);
                    if (a >= b) {
                        if (tx0 >= xHi) break;
                        continue;
                    }
                    uint32_t* dst = reinterpret_cast<uint32_t*>(tiles[r * cols + c]) +
                        static_cast<size_t>(ly) * kTileStride + (a - tx0);
                    int in0 = (std::max)(a, x0), in1 = (std::min)(b, x1);
                    for (int dx = a; dx < in0; ++dx) *dst++ = src[0];          // left edge gutter
                    if (in1 > in0) {
                        memcpy(dst, src + (in0 - x0), static_cast<size_t>(in1 - in0) * 4);
                        dst += in1 - in0;
                    }
                    for (int dx = (std::max)(in1, a); dx < b; ++dx) *dst++ = src[n - 1]; // right edge gutter
                }
            }
        }
    }
};

/// libjxl's thread pool with a cancel check before every task. A failing runner is the only way to stop libjxl
/// inside a chunk: the pixel callbacks can't return an error.
struct CancellableRunner {
    void* threads;
    const volatile int32_t* cancel;

    struct Call {
        void* jxl;
        JxlParallelRunInit init;
        JxlParallelRunFunction func;
        const volatile int32_t* cancel;
    };

    static JxlParallelRetCode Run(void* opaque, void* jxl, JxlParallelRunInit init, JxlParallelRunFunction func,
        uint32_t start, uint32_t end) {
        auto& r = *static_cast<CancellableRunner*>(opaque);
        Call call{ jxl, init, func, r.cancel };
        JxlParallelRetCode rc = JxlThreadParallelRunner(r.threads, &call,
            [](void* c, size_t threads) { auto& k = *static_cast<Call*>(c); return k.init(k.jxl, threads); },
            [](void* c, uint32_t value, size_t thread) {
                auto& k = *static_cast<Call*>(c);
                if (!IsCancelled(k.cancel)) k.func(k.jxl, value, thread);
            }, start, end);
        return IsCancelled(r.cancel) ? JXL_PARALLEL_RET_RUNNER_ERROR : rc;
    }
};

/// One decode of the first frame. `events` beyond BASIC_INFO / COLOR_ENCODING decide how far it goes.
class Decode {
public:
    JxlDecoderPtr dec = JxlDecoderMake(nullptr);
    JxlThreadParallelRunnerPtr runner;
    JxlBasicInfo info{};
    FileInput input;

    Decode(size_t chunk, const volatile int32_t* cancel) : input(chunk), cancel_(cancel) {}

    /// @param dcEvents Report the DC pass with JXL_DEC_FRAME_PROGRESSION (libjxl takes this only before the start).
    JxlError Start(const wchar_t* path, int events, bool threaded, bool dcEvents = false) {
        if (!dec) return JxlError::OutOfMemory;
        if (!input.Open(path)) return JxlError::FileReadError;
        if (dcEvents) {
            events |= JXL_DEC_FRAME_PROGRESSION;
            if (JxlDecoderSetProgressiveDetail(dec.get(), kDC) != JXL_DEC_SUCCESS) return JxlError::DecodeError;
        }
        threaded_ = threaded;
        if (threaded) {
            runner = JxlThreadParallelRunnerMake(nullptr, JxlThreadParallelRunnerDefaultNumWorkerThreads());
            cancellable_ = { runner.get(), cancel_ };
            if (!runner || JxlDecoderSetParallelRunner(dec.get(), CancellableRunner::Run, &cancellable_) != JXL_DEC_SUCCESS)
                return JxlError::OutOfMemory;
        }
        return JxlDecoderSubscribeEvents(dec.get(), events) == JXL_DEC_SUCCESS ? JxlError::Ok : JxlError::DecodeError;
    }

    /// The next event, feeding input as the decoder asks for it. JXL_DEC_ERROR with `err` set on failure.
    JxlDecoderStatus Next(JxlError& err) {
        for (;;) {
            JxlDecoderStatus status = JxlDecoderProcessInput(dec.get());
            // Before the status: a cancelled runner skips tasks, so whatever libjxl reports is not a finished image.
            if (IsCancelled(cancel_)) { err = JxlError::Cancelled; return JXL_DEC_ERROR; }
            if (status != JXL_DEC_NEED_MORE_INPUT) {
                if (status == JXL_DEC_ERROR) err = JxlError::DecodeError;
                return status;
            }
            if ((err = input.Feed(dec.get())) != JxlError::Ok) return JXL_DEC_ERROR;
        }
    }

    /// At JXL_DEC_BASIC_INFO: the oriented size and alpha into `out`. Only now does a threaded decode switch to
    /// big chunks, so one turned away as TooLarge has read just the first one.
    JxlError ReadInfo(PixelBuffer& out, int& w, int& h) {
        if (JxlDecoderGetBasicInfo(dec.get(), &info) != JXL_DEC_SUCCESS) return JxlError::DecodeError;
        OrientedSize(info, w, h);
        out.primaryImageWidth = w;
        out.primaryImageHeight = h;
        out.straightAlpha = info.alpha_bits > 0 && !info.alpha_premultiplied;
        if (threaded_) input.SplitInto(kThreadedPieces);
        return JxlError::Ok;
    }

private:
    const volatile int32_t* cancel_;
    CancellableRunner cancellable_{};
    bool threaded_ = false;
};

} // namespace

JxlError ReadJxlSize(const wchar_t* path, int& width, int& height) {
    width = height = 0;
    if (!path) return JxlError::InvalidInput;
    try {
        Decode d(64 * 1024, nullptr);
        JxlError err = d.Start(path, JXL_DEC_BASIC_INFO, false);
        if (err != JxlError::Ok) return err;
        if (d.Next(err) != JXL_DEC_BASIC_INFO) return err != JxlError::Ok ? err : JxlError::DecodeError;
        PixelBuffer unused{};
        return d.ReadInfo(unused, width, height);
    }
    catch (const std::bad_alloc&) { return JxlError::OutOfMemory; }
}

JxlError DecodeJxl(const wchar_t* path, int previewMax, int fullLimit, const volatile int32_t* cancel, PixelBuffer& out) {
    memset(&out, 0, sizeof(out));
    if (!path || previewMax < 0 || fullLimit < 0) return JxlError::InvalidInput;
    try {
        bool preview = previewMax > 0;
        Decode d(1 << 20, cancel);
        // Previews run many at once in Fly's preview lanes, so each decodes on one thread.
        JxlError err = d.Start(path, JXL_DEC_BASIC_INFO | JXL_DEC_COLOR_ENCODING | JXL_DEC_FULL_IMAGE, !preview, preview);
        if (err != JxlError::Ok) return err;

        int w = 0, h = 0;
        size_t iccSize = 0;
        bool fromDc = false;
        BoxReducer box{};
        std::unique_ptr<uint8_t[]> data;
        for (;;) {
            switch (d.Next(err)) {
            case JXL_DEC_BASIC_INFO: {
                if ((err = d.ReadInfo(out, w, h)) != JxlError::Ok) return err;
                int side = (std::max)(w, h);
                if (preview && side > previewMax) {
                    box.width = w; box.height = h;
                    box.step = (side + previewMax - 1) / previewMax;
                    box.outW = (w + box.step - 1) / box.step;
                    box.outH = (h + box.step - 1) / box.step;
                    box.sums.assign(static_cast<size_t>(box.outW) * box.outH * 4, 0);
                    // Reduced 8x or more: the DC pass (1/8 resolution, a few % of the file) is enough.
                    fromDc = side / 8 >= previewMax;
                }
                else if (!preview && ((fullLimit > 0 && side > fullLimit) || static_cast<int64_t>(w) * h * 4 > INT_MAX))
                    return JxlError::TooLarge;
                break;
            }
            case JXL_DEC_COLOR_ENCODING:
                SetUpColor(d.dec.get(), d.info, out);
                if (!preview) iccSize = IccSize(d.dec.get(), out);
                break;
            case JXL_DEC_NEED_IMAGE_OUT_BUFFER:
                if (!box.sums.empty()) {
                    if (JxlDecoderSetImageOutCallback(d.dec.get(), &kRgba8, BoxReducer::Callback, &box) != JXL_DEC_SUCCESS)
                        return JxlError::DecodeError;
                }
                else {
                    size_t bytes = static_cast<size_t>(w) * h * 4;
                    data.reset(new (std::nothrow) uint8_t[bytes + iccSize]);
                    if (!data) return JxlError::OutOfMemory;
                    if (JxlDecoderSetImageOutBuffer(d.dec.get(), &kRgba8, data.get(), bytes) != JXL_DEC_SUCCESS)
                        return JxlError::DecodeError;
                }
                break;
            case JXL_DEC_FRAME_PROGRESSION:
                if (!fromDc) break;
                // The DC pass is in: render it, upsampled, through the callback and stop there. The flush delivers
                // the whole image again, all of it upsampled DC, so it starts the sums afresh and samples sparsely.
                std::fill(box.sums.begin(), box.sums.end(), 0u);
                box.sparse = true;
                if (JxlDecoderFlushImage(d.dec.get()) != JXL_DEC_SUCCESS) return JxlError::DecodeError;
                [[fallthrough]];
            case JXL_DEC_FULL_IMAGE:
                if (!box.sums.empty()) {
                    data.reset(new (std::nothrow) uint8_t[static_cast<size_t>(box.outW) * box.outH * 4]);
                    if (!data) return JxlError::OutOfMemory;
                    box.WriteTo(data.get());
                    w = box.outW;
                    h = box.outH;
                }
                else ReadIcc(d.dec.get(), data.get() + static_cast<size_t>(w) * h * 4, iccSize, out);
                out.data = data.release();
                out.dataSize = w * h * 4;
                out.width = w;
                out.height = h;
                return JxlError::Ok;
            default: // an error, or the input ended without a frame
                return err != JxlError::Ok ? err : JxlError::DecodeError;
            }
        }
    }
    catch (const std::bad_alloc&) {
        memset(&out, 0, sizeof(out));
        return JxlError::OutOfMemory;
    }
}

JxlError DecodeJxlToTiles(const wchar_t* path, uint8_t* const* tiles, int cols, int rows, int width, int height,
    const volatile int32_t* cancel, PixelBuffer& out) {
    memset(&out, 0, sizeof(out));
    if (!path || !tiles || width <= 0 || height <= 0 ||
        cols != (width + kTileSize - 1) / kTileSize || rows != (height + kTileSize - 1) / kTileSize)
        return JxlError::InvalidInput;
    try {
        Decode d(1 << 20, cancel);
        JxlError err = d.Start(path, JXL_DEC_BASIC_INFO | JXL_DEC_COLOR_ENCODING | JXL_DEC_FULL_IMAGE, true);
        if (err != JxlError::Ok) return err;
        TileWriter writer{ tiles, cols, rows, width, height };
        std::unique_ptr<uint8_t[]> icc;
        for (;;) {
            switch (d.Next(err)) {
            case JXL_DEC_BASIC_INFO: {
                int w, h;
                if ((err = d.ReadInfo(out, w, h)) != JxlError::Ok) return err;
                out.width = w;
                out.height = h;
                if (w != width || h != height) return JxlError::InvalidInput; // the file changed since its size was read
                break;
            }
            case JXL_DEC_COLOR_ENCODING: {
                SetUpColor(d.dec.get(), d.info, out);
                size_t size = IccSize(d.dec.get(), out);
                if (size > 0) {
                    icc.reset(new (std::nothrow) uint8_t[size]);
                    if (icc) ReadIcc(d.dec.get(), icc.get(), size, out);
                }
                break;
            }
            case JXL_DEC_NEED_IMAGE_OUT_BUFFER:
                if (JxlDecoderSetImageOutCallback(d.dec.get(), &kRgba8, TileWriter::Callback, &writer) != JXL_DEC_SUCCESS)
                    return JxlError::DecodeError;
                break;
            case JXL_DEC_FULL_IMAGE:
                if (out.iccSize > 0) out.data = icc.release();
                return JxlError::Ok;
            default:
                memset(&out, 0, sizeof(out));
                return err != JxlError::Ok ? err : JxlError::DecodeError;
            }
        }
    }
    catch (const std::bad_alloc&) {
        memset(&out, 0, sizeof(out));
        return JxlError::OutOfMemory;
    }
}
