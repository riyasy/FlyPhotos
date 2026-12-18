// FlyNativeLibRaw: Fly's camera RAW reader on LibRaw (used under CDDL-1.0, linked statically).
// C ABI for NativeRawBridge.cs. Every export catches everything: no C++ exception crosses the boundary.
#include <libraw/libraw.h>
#include <ppl.h>
#include <windows.h>
#include <algorithm>
#include <climits>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <new>

enum RawError : int { Ok = 0, InvalidInput, OpenFailed, NoImage, DecodeFailed, OutOfMemory, Cancelled };

// An embedded JPEG, as stored (no EXIF orientation added). Free data with fly_raw_free.
struct RawEmbedded
{
    uint8_t *data;
    int dataSize;
    int rotation;   // clockwise degrees to apply when drawing
    int fullWidth;  // the developed image's size, oriented
    int fullHeight;
};

// A developed image: opaque BGRA8, rows packed, in stored orientation. Free pixels with fly_raw_free.
struct RawImage
{
    uint8_t *pixels;
    int dataSize;
    int width;
    int height;
    int rotation;
    int fullWidth;  // the full-size develop's size, oriented
    int fullHeight;
};

struct RawReference
{
    uint8_t *pixels;
    int dataSize;
    int width;
    int height;
    int bits;
    int cropX;
    int cropY;
};

namespace
{
// Runs the HE and CR3 decode loops on PPL: LibRaw runs them single-threaded without OpenMP inside unpack.
class ParallelRaw : public LibRaw
{
public:
    int nikonhe_decode_loop1(int n, int th, const void *tiles, void *dec) override
    {
        volatile long err = 0;
        concurrency::parallel_for(0, n, [&](int i) {
            if (nikonhe_decode_loop1_body(i, n, th, tiles, dec)) InterlockedIncrement(&err);
        });
        return err ? -1 : 0;
    }
    int nikonhe_decode_loop2(int n, int th, void *dec) override
    {
        concurrency::parallel_for(0, n, [&](int i) { nikonhe_decode_loop2_body(i, n, th, dec); });
        return 0;
    }
    int nikonhe_decode_loop3(int n, int th, void *dec) override
    {
        volatile long err = 0;
        concurrency::parallel_for(0, n, [&](int i) {
            if (nikonhe_decode_loop3_body(i, n, th, dec)) InterlockedIncrement(&err);
        });
        return err ? -1 : 0;
    }
    void crxLoadDecodeLoop(void *img, int planes) override
    {
        volatile long err = 0;
        concurrency::parallel_for(0, std::min(planes, 4), [&](int p) {
            try { if (crxDecodePlane(img, p)) InterlockedIncrement(&err); }
            catch (...) { InterlockedIncrement(&err); }
        });
        if (err) derror();
    }

    // dcraw_process has copied the raw data into imgdata.image; LibRaw keeps it only to re-process (2 B/px).
    void FreeRawData()
    {
        auto &r = imgdata.rawdata;
        free(r.raw_alloc);
        r.raw_alloc = nullptr;
        r.raw_image = nullptr;
        r.color3_image = nullptr;
        r.color4_image = nullptr;
        r.float_image = nullptr;
        r.float3_image = nullptr;
        r.float4_image = nullptr;
    }

    // The output curve as copy_mem_image builds it: white at the brightest channel's top auto_bright_thr (1%).
    void BuildOutputCurve()
    {
        auto &p = imgdata.params;
        int white = 0x2000;
        auto *hist = libraw_internal_data.output_data.histogram;
        if (hist && !((p.highlight & ~2) || p.no_auto_bright))
        {
            int perc = int(imgdata.sizes.width * imgdata.sizes.height * p.auto_bright_thr);
            if (libraw_internal_data.internal_output_params.fuji_width) perc /= 2;
            white = 0;
            for (int c = 0; c < imgdata.idata.colors; c++)
            {
                int val = 0x2000, total = 0;
                while (--val > 32)
                    if ((total += hist[c][val]) > perc) break;
                white = std::max(white, val);
            }
        }
        gamma_curve(p.gamm[0], p.gamm[1], 2, int((white << 3) / p.bright));
    }

    // LibRaw's own test for a Canon HEVC preview (00 00 00 n "CISZ"), made before unpack reads its several MB.
    bool IsCanonHevc(const libraw_thumbnail_item_t &t)
    {
        auto *in = libraw_internal_data.internal_data.input;
        uint8_t b[8];
        if (!in) return false;
        in->seek(t.toffset, SEEK_SET);
        return in->read(b, 1, 8) == 8 && !b[0] && !b[1] && !b[2] && !memcmp(b + 4, "CISZ", 4);
    }

    // SOF0..SOF15, less DHT (C4), JPG (C8) and DAC (CC), which share the range.
    static bool IsStartOfFrame(uint8_t marker)
    {
        return marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
    }

    // CR3's full-size JPEG is listed as 0x0: take its size from the SOF header, walking markers without reading data.
    void FillJpegSize(libraw_thumbnail_item_t &t)
    {
        auto *in = libraw_internal_data.internal_data.input;
        if (!in || t.tformat != LIBRAW_INTERNAL_THUMBNAIL_JPEG || (t.twidth && t.theight)) return;
        uint8_t b[9];
        INT64 pos = t.toffset + 2, end = t.toffset + t.tlength;
        in->seek(t.toffset, SEEK_SET);
        if (in->read(b, 1, 2) != 2 || b[0] != 0xFF || b[1] != 0xD8) return;
        while (pos + 4 <= end)
        {
            in->seek(pos, SEEK_SET);
            if (in->read(b, 1, 4) != 4 || b[0] != 0xFF) return;
            // Fill bytes (FF FF) and the length-less markers (TEM, RST0..7) are stepped over.
            if (b[1] == 0xFF || b[1] == 0x01 || (b[1] >= 0xD0 && b[1] <= 0xD7))
            {
                pos += b[1] == 0xFF ? 1 : 2;
                continue;
            }
            int len = b[2] << 8 | b[3];
            if (IsStartOfFrame(b[1]))
            {
                if (pos + 9 > end || in->read(b, 1, 5) != 5) return;
                t.theight = ushort(b[1] << 8 | b[2]);
                t.twidth = ushort(b[3] << 8 | b[4]);
                return;
            }
            if (len < 2) return;
            pos += 2 + len;
        }
    }
};

struct Rect { int x, y, w, h; };

// The camera's default crop in visible-image coordinates; the whole image when there is none.
Rect DefaultCrop(const libraw_image_sizes_t &s)
{
    Rect all{0, 0, s.width, s.height};
    const auto &c = s.raw_inset_crops[0];
    if (c.cwidth == 0 || c.cheight == 0 || c.cleft == 0xffff || c.ctop == 0xffff) return all;
    int x = c.cleft - s.left_margin, y = c.ctop - s.top_margin;
    if (x < 0 || y < 0 || x + c.cwidth > s.width || y + c.cheight > s.height) return all;
    return {x, y, c.cwidth, c.cheight};
}

int Rotation(int flip)
{
    switch (flip)
    {
    case 3: return 180;
    case 5: return 270;
    case 6: return 90;
    default: return 0;
    }
}

int LongSide(const libraw_thumbnail_item_t &t) { return std::max<int>(t.twidth, t.theight); }

bool IsJpeg(const libraw_thumbnail_t &t)
{
    return t.tformat == LIBRAW_THUMBNAIL_JPEG && t.thumb && t.tlength > 2 && (uint8_t)t.thumb[0] == 0xFF &&
           (uint8_t)t.thumb[1] == 0xD8;
}

// The Orientation tag (1..8) in IFD0 of a TIFF block; 0 when there is none.
int TiffOrientation(const uint8_t *t, size_t n)
{
    if (n < 8) return 0;
    bool le = t[0] == 'I' && t[1] == 'I';
    if (!le && !(t[0] == 'M' && t[1] == 'M')) return 0;
    auto u16 = [&](size_t o) -> uint32_t { return le ? t[o] | t[o + 1] << 8 : t[o] << 8 | t[o + 1]; };
    auto u32 = [&](size_t o) { return le ? u16(o) | u16(o + 2) << 16 : u16(o) << 16 | u16(o + 2); };
    size_t ifd = u32(4);
    if (ifd + 2 > n) return 0;
    for (uint32_t i = 0, count = u16(ifd); i < count; i++)
    {
        size_t e = ifd + 2 + size_t(i) * 12;
        if (e + 12 > n) return 0;
        if (u16(e) == 0x0112)
        {
            uint32_t v = u16(e + 8);
            return v >= 1 && v <= 8 ? int(v) : 0;
        }
    }
    return 0;
}

// The JPEG's own EXIF Orientation (1..8), from its APP1 segment; 0 when it has none.
int JpegOrientation(const uint8_t *p, size_t n)
{
    size_t pos = 2;
    while (pos + 4 <= n && p[pos] == 0xFF)
    {
        uint8_t marker = p[pos + 1];
        if (marker == 0xFF || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
        {
            pos += marker == 0xFF ? 1 : 2;
            continue;
        }
        if (marker == 0xDA) return 0; // start of scan: the metadata segments are behind us
        size_t len = size_t(p[pos + 2]) << 8 | p[pos + 3];
        if (len < 2 || pos + 2 + len > n) return 0;
        if (marker == 0xE1 && len >= 16 && !memcmp(p + pos + 4, "Exif\0\0", 6))
            return TiffOrientation(p + pos + 10, len - 8);
        pos += 2 + len;
    }
    return 0;
}

int Progress(void *cancel, LibRaw_progress, int, int)
{
    return cancel && *static_cast<const volatile int *>(cancel) ? 1 : 0;
}

bool IsCancelled(const volatile int *cancel) { return cancel && *cancel; }

int OpenForDevelop(ParallelRaw &raw, const wchar_t *path)
{
    auto &p = raw.imgdata.params;
    p.use_camera_wb = 1;
    p.gamm[0] = 1 / 2.4; // sRGB output
    p.gamm[1] = 12.92;
    p.user_qual = 2; // PPG: AHD's detail at linear's cost (p017 crops)

    int rc = raw.open_file(path);
    if (rc != LIBRAW_SUCCESS) return rc;
    const float *mul = raw.imgdata.color.cam_mul;
    if (!(mul[0] > 0 && mul[2] > 0)) p.use_auto_wb = 1;
    // X-Trans: linear takes under half the time of 1-pass Markesteijn (p020 sweep).
    if (raw.imgdata.idata.filters == 9) p.user_qual = 0;
    return LIBRAW_SUCCESS;
}

RawError FromLibRaw(int rc)
{
    if (rc == LIBRAW_CANCELLED_BY_CALLBACK) return Cancelled;
    if (rc == LIBRAW_UNSUFFICIENT_MEMORY) return OutOfMemory;
    return DecodeFailed;
}

// Opaque BGRA8 through the output curve, cropped, each f x f block averaged (f = 1: as is); a row per PPL task.
RawError ToBgra(ParallelRaw &raw, Rect crop, int f, const volatile int *cancel, RawImage *out)
{
    const auto &s = raw.imgdata.sizes;
    const int w = crop.w / f, h = crop.h / f;
    size_t size = size_t(w) * h * 4;
    if (w == 0 || h == 0) return DecodeFailed;
    if (size > INT_MAX) return OutOfMemory;
    std::unique_ptr<uint8_t, decltype(&free)> px(static_cast<uint8_t *>(malloc(size)), &free);
    if (!px) return OutOfMemory;

    raw.BuildOutputCurve();
    const ushort *curve = raw.imgdata.color.curve;
    const auto *image = raw.imgdata.image;
    const int stride = s.width;
    const bool mono = raw.imgdata.idata.colors == 1;
    uint8_t *outPx = px.get();

    if (f == 1)
    {
        // Pre-shift curve to 8-bit (64 KiB vs 128 KiB) to halve cache footprint and drop per-pixel shifts/divisions.
        std::unique_ptr<uint8_t[]> curve8(new uint8_t[65536]);
        for (int i = 0; i < 65536; i++) curve8[i] = uint8_t(curve[i] >> 8);
        const uint8_t *c8 = curve8.get();

        concurrency::parallel_for(0, h, [&](int y) {
            if (IsCancelled(cancel)) return;
            uint8_t *dst = outPx + size_t(y) * w * 4;
            const ushort(*src)[4] = image + size_t(crop.y + y) * stride + crop.x;
            if (mono)
            {
                for (int x = 0; x < w; x++, dst += 4)
                {
                    uint8_t v = c8[src[x][0]];
                    dst[0] = v;
                    dst[1] = v;
                    dst[2] = v;
                    dst[3] = 255;
                }
            }
            else
            {
                for (int x = 0; x < w; x++, dst += 4)
                {
                    dst[0] = c8[src[x][2]];
                    dst[1] = c8[src[x][1]];
                    dst[2] = c8[src[x][0]];
                    dst[3] = 255;
                }
            }
        });
    }
    else
    {
        const uint64_t n = uint64_t(f) * f;
        // 40-bit fixed-point reciprocal for (sum / n) >> 8 without per-pixel division. Exact for f <= 69, off by
        // one from f = 70; maxSide >= 800 keeps f in single digits.
        const uint64_t invN = ((1ULL << 40) + n - 1) / n;
        const int r = 0, g = mono ? 0 : 1, b = mono ? 0 : 2;
        concurrency::parallel_for(0, h, [&](int y) {
            if (IsCancelled(cancel)) return;
            uint8_t *dst = outPx + size_t(y) * w * 4;
            for (int x = 0; x < w; x++, dst += 4)
            {
                unsigned sum0 = 0, sum1 = 0, sum2 = 0;
                for (int dy = 0; dy < f; dy++)
                {
                    const ushort(*src)[4] = image + size_t(crop.y + y * f + dy) * stride + crop.x + x * f;
                    for (int dx = 0; dx < f; dx++)
                        sum0 += curve[src[dx][b]], sum1 += curve[src[dx][g]], sum2 += curve[src[dx][r]];
                }
                dst[0] = uint8_t((sum0 * invN) >> 48);
                dst[1] = uint8_t((sum1 * invN) >> 48);
                dst[2] = uint8_t((sum2 * invN) >> 48);
                dst[3] = 255;
            }
        });
    }
    if (IsCancelled(cancel)) return Cancelled;
    *out = {px.release(), int(size), w, h, Rotation(s.flip)};
    return Ok;
}

Rect Oriented(Rect r, int flip) { return flip & 4 ? Rect{0, 0, r.h, r.w} : Rect{0, 0, r.w, r.h}; }

int FujiWidth(ParallelRaw &raw)
{
    return raw.get_internal_data_pointer()->internal_output_params.fuji_width;
}

// Match LibRaw's fuji_rotate and stretch so preview and HQ use the same scale.
Rect FullOutputGeometry(ParallelRaw &raw, Rect defaultCrop)
{
    const auto &s = raw.imgdata.sizes;
    int fujiWidth = FujiWidth(raw);
    if (!fujiWidth && s.pixel_aspect == 1) return Oriented(defaultCrop, s.flip);

    Rect full{0, 0, s.width, s.height};
    if (fujiWidth)
    {
        const double step = std::sqrt(0.5);
        const int diagonal = fujiWidth - 1;
        full.w = int(diagonal / step);
        full.h = int((s.height - diagonal) / step);
    }
    if (s.pixel_aspect < 1)
        full.h = int(full.h / s.pixel_aspect + 0.5);
    else if (s.pixel_aspect > 1)
        full.w = int(full.w * s.pixel_aspect + 0.5);
    return Oriented(full, s.flip);
}
} // namespace

extern "C" {

// The RAW extensions LibRaw is tried for: ".3fr;.ari;...", static, never freed.
__declspec(dllexport) const wchar_t *fly_raw_extensions()
{
    return L".3fr;.ari;.arw;.bay;.cap;.cr2;.cr3;.crm;.crw;.dcr;.dcs;.dng;.drf;.eip;.erf;.fff;.iiq;.k25;.kdc;"
           L".mef;.mos;.mrw;.nef;.nrw;.orf;.ori;.pef;.ptx;.pxn;.qtk;.raf;.raw;.rw2;.rwl;.sr2;.srf;.srw";
}

// A JPEG this long always stands in for the image: high-res bodies store 1616-1920 px ones.
constexpr int BigEnoughJpeg = 1000;

// The smallest embedded JPEG whose long side is >= minLongSide, else the largest. NoImage when the pick is under a
// quarter of min(minLongSide, the image's long side), capped at BigEnoughJpeg: a thumbnail too small to stand in.
__declspec(dllexport) RawError fly_raw_embedded(const wchar_t *path, int minLongSide, RawEmbedded *out)
{
    if (!path || !out) return InvalidInput;
    *out = {};
    try
    {
        auto raw = std::make_unique<ParallelRaw>();
        if (raw->open_file(path) != LIBRAW_SUCCESS) return OpenFailed;

        const auto &s = raw->imgdata.sizes;
        Rect crop = DefaultCrop(s), full = FullOutputGeometry(*raw, crop);
        int smallest = std::min(std::min(minLongSide, std::max(crop.w, crop.h)) / 4, BigEnoughJpeg);

        auto &list = raw->imgdata.thumbs_list;
        int n = std::min(list.thumbcount, LIBRAW_THUMBNAIL_MAXCOUNT), order[LIBRAW_THUMBNAIL_MAXCOUNT];
        for (int i = 0; i < n; i++)
        {
            order[i] = i;
            raw->FillJpegSize(list.thumblist[i]); // in place: the sort below ranks by these sizes
        }
        // Big enough ones first, smallest first; then the rest, largest first.
        std::sort(order, order + n, [&](int a, int b) {
            int la = LongSide(list.thumblist[a]), lb = LongSide(list.thumblist[b]);
            bool ba = la >= minLongSide, bb = lb >= minLongSide;
            if (ba != bb) return ba;
            return ba ? la < lb : la > lb;
        });

        for (int k = 0; k < n; k++)
        {
            int i = order[k];
            if (LongSide(list.thumblist[i]) < smallest) break;
            if (raw->IsCanonHevc(list.thumblist[i])) continue;
            if (raw->unpack_thumb_ex(i) != LIBRAW_SUCCESS || !IsJpeg(raw->imgdata.thumbnail)) continue;

            const auto &t = raw->imgdata.thumbnail;
            auto *data = static_cast<uint8_t *>(malloc(t.tlength));
            if (!data) return OutOfMemory;
            memcpy(data, t.thumb, t.tlength);
            // The decoder applies a JPEG's own orientation (Fujifilm, phone DNGs), and some cameras (Nikon D3) store
            // it upright: turning either again would lay it on its side. A square image keeps the turn.
            const auto &item = list.thumblist[i];
            bool upright = JpegOrientation(data, t.tlength) > 1 ||
                           ((s.flip & 4) && item.twidth && item.theight && item.twidth != item.theight &&
                            full.w != full.h && (item.twidth < item.theight) == (full.w < full.h));
            *out = {data, int(t.tlength), upright ? 0 : Rotation(s.flip), full.w, full.h};
            return Ok;
        }
        return NoImage;
    }
    catch (const std::bad_alloc &) { return OutOfMemory; }
    catch (...) { return DecodeFailed; }
}

// Develops the RAW data: PPG demosaic, camera white balance, sRGB curve, auto-brightness, the camera's crop.
// maxSide 0: full size. Otherwise a preview: a half-size develop (no demosaic), shrunk by a whole factor to fit
// maxSide. Setting *cancel non-zero stops it early.
__declspec(dllexport) RawError fly_raw_develop(const wchar_t *path, int maxSide, const volatile int *cancel,
                                               RawImage *out)
{
    const bool halfSize = maxSide > 0;
    if (!path || !out) return InvalidInput;
    *out = {};
    try
    {
        auto raw = std::make_unique<ParallelRaw>();
        raw->set_progress_handler(Progress, const_cast<int *>(cancel));
        int rc = OpenForDevelop(*raw, path);
        if (rc != LIBRAW_SUCCESS) return rc == LIBRAW_CANCELLED_BY_CALLBACK ? Cancelled : OpenFailed;

        const auto &s = raw->imgdata.sizes;
        int visibleW = s.width, visibleH = s.height;
        Rect crop = DefaultCrop(s), full = FullOutputGeometry(*raw, crop);
        const bool canCrop = !FujiWidth(*raw) && s.pixel_aspect == 1;

        // Opening at full size preserves odd sensor dimensions for the geometry calculation.
        raw->imgdata.params.half_size = halfSize;
        if ((rc = raw->unpack()) != LIBRAW_SUCCESS) return FromLibRaw(rc);
        if ((rc = raw->dcraw_process()) != LIBRAW_SUCCESS) return FromLibRaw(rc);
        if (IsCancelled(cancel)) return Cancelled;
        raw->FreeRawData();

        int shift = halfSize && raw->get_internal_data_pointer()->internal_output_params.shrink ? 1 : 0;
        // A crop in the original pixel grid is unsafe after LibRaw changes that grid.
        if (!canCrop || std::abs((s.width << shift) - visibleW) > 1 || std::abs((s.height << shift) - visibleH) > 1)
            crop = {0, 0, s.width, s.height};
        else
            crop = {crop.x >> shift, crop.y >> shift, std::min(crop.w >> shift, s.width - (crop.x >> shift)),
                    std::min(crop.h >> shift, s.height - (crop.y >> shift))};
        int longSide = std::max(crop.w, crop.h);
        int f = halfSize ? int(std::max(1LL, (longSide + (long long)maxSide - 1) / maxSide)) : 1;
        RawError err = ToBgra(*raw, crop, f, cancel, out);
        out->fullWidth = full.w;
        out->fullHeight = full.h;
        return err;
    }
    catch (const std::bad_alloc &) { return OutOfMemory; }
    catch (...) { return DecodeFailed; }
}

// Test oracle for the output curve; the app does not call it.
__declspec(dllexport) RawError fly_raw_develop_reference(const wchar_t *path, RawReference *out)
{
    if (!path || !out) return InvalidInput;
    *out = {};
    try
    {
        auto raw = std::make_unique<ParallelRaw>();
        if (OpenForDevelop(*raw, path) != LIBRAW_SUCCESS) return OpenFailed;
        Rect crop = DefaultCrop(raw->imgdata.sizes);
        int rc;
        if ((rc = raw->unpack()) != LIBRAW_SUCCESS) return FromLibRaw(rc);
        if ((rc = raw->dcraw_process()) != LIBRAW_SUCCESS) return FromLibRaw(rc);

        std::unique_ptr<libraw_processed_image_t, decltype(&LibRaw::dcraw_clear_mem)>
            image(raw->dcraw_make_mem_image(&rc), LibRaw::dcraw_clear_mem);
        if (!image) return FromLibRaw(rc);
        if (image->type != LIBRAW_IMAGE_BITMAP || image->colors != 3) return DecodeFailed;
        if (image->data_size > INT_MAX) return OutOfMemory;
        auto *pixels = static_cast<uint8_t *>(malloc(image->data_size));
        if (!pixels) return OutOfMemory;
        memcpy(pixels, image->data, image->data_size);
        *out = {pixels, int(image->data_size), image->width, image->height, image->bits, crop.x, crop.y};
        return Ok;
    }
    catch (const std::bad_alloc &) { return OutOfMemory; }
    catch (...) { return DecodeFailed; }
}

__declspec(dllexport) void fly_raw_free(void *p) { free(p); }

} // extern "C"
