#include "pch.h"

#include "HeifReader.h"
#include <algorithm>
#include <memory>
#include <cassert>
#include <climits>
#include <utility>
#include <DirectXMath.h>
#include <DirectXPackedVector.h>
#include "PixelBufferEncoder.h"
#include <libheif/heif_sequences.h>


// libheif hands alpha back as the file stores it, straight unless the file says premultiplied.
static uint8_t HasStraightAlpha(const heif_image_handle* handle) {
    return heif_image_handle_has_alpha_channel(handle) && !heif_image_handle_is_premultiplied_alpha(handle);
}

static std::vector<heif_item_id> ThumbnailIdsLargestFirst(const heif_image_handle* primary) {
    std::vector<heif_item_id> ids(heif_image_handle_get_number_of_thumbnails(primary));
    heif_image_handle_get_list_of_thumbnail_IDs(primary, ids.data(), static_cast<int>(ids.size()));

    std::vector<std::pair<int, heif_item_id>> sized; // long side, ID
    for (heif_item_id id : ids) {
        heif_image_handle* handle = nullptr;
        if (heif_image_handle_get_thumbnail(primary, id, &handle).code != heif_error_Ok) continue;
        sized.emplace_back(std::max(heif_image_handle_get_width(handle), heif_image_handle_get_height(handle)), id);
        heif_image_handle_release(handle);
    }
    std::stable_sort(sized.begin(), sized.end(), [](const auto& a, const auto& b) { return a.first > b.first; });

    ids.clear();
    for (const auto& thumbnail : sized) ids.push_back(thumbnail.second);
    return ids;
}

// PixelBuffer.dataSize is an int. libheif returns -1 for a size it can't give.
static bool FitsPixelBuffer(int width, int height) {
    return width >= 0 && height >= 0 && static_cast<int64_t>(width) * height * 4 <= INT_MAX;
}

// Where each target pixel ends along one side: `cut` parts of 1/dst into source pixel `end`.
struct Edges {
    std::vector<int> end, cut;
    Edges(int src, int dst) : end(dst), cut(dst) {
        for (int i = 0; i < dst; ++i) {
            const int64_t edge = (int64_t{ i } + 1) * src;
            end[i] = static_cast<int>(edge / dst);
            cut[i] = static_cast<int>(edge % dst);
        }
    }
};

// Shrinks an RGBA image by averaging the source area under each target pixel; straight alpha weighs the colours.
// Rows go first, in loops the compiler can vectorize: docs/work/20261227-heif-embedded-previews/history.md.
static bool ShrinkByAveraging(const heif_image* image, bool straight_alpha, uint8_t* dst, int dst_w, int dst_h) {
    using namespace DirectX;

    int stride = 0;
    const uint8_t* src = heif_image_get_plane_readonly(image, heif_channel_interleaved, &stride);
    if (!src) return false; // reading it would end the app: catch (...) doesn't stop an access violation
    const int src_w = heif_image_get_width(image, heif_channel_interleaved);
    const int src_h = heif_image_get_height(image, heif_channel_interleaved);
    const Edges across(src_w, dst_w), down(src_h, dst_h);
    const float to_byte = 1.f / (static_cast<float>(src_w) * src_h);

    const size_t row_len = static_cast<size_t>(src_w) * 4;
    std::vector<uint32_t> whole_rows(row_len);
    std::vector<float> columns(row_len), carried_row(row_len); // carried_row: a cut row's part for the next target row
    uint32_t* const whole = whole_rows.data();
    float* const column = columns.data();
    float* const carried = carried_row.data();

    for (int dst_y = 0, y = 0; dst_y < dst_h; ++dst_y) {
        // 1. Add up the source rows under this target row.
        std::fill(whole_rows.begin(), whole_rows.end(), 0u);
        for (; y < down.end[dst_y]; ++y) {
            const uint8_t* s = src + static_cast<size_t>(y) * stride;
            if (straight_alpha) {
                for (size_t i = 0; i < row_len; i += 4) {
                    const uint32_t alpha = s[i + 3];
                    whole[i] += s[i] * alpha;
                    whole[i + 1] += s[i + 1] * alpha;
                    whole[i + 2] += s[i + 2] * alpha;
                    whole[i + 3] += alpha;
                }
            }
            else {
                for (size_t i = 0; i < row_len; ++i) whole[i] += s[i];
            }
        }
        const float row_weight = static_cast<float>(dst_h);
        for (size_t i = 0; i < row_len; ++i) column[i] = carried[i] + static_cast<float>(static_cast<int>(whole[i])) * row_weight;

        // 2. A source row cut by the edge counts for both target rows.
        const int cut = down.cut[dst_y];
        if (cut > 0) {
            const uint8_t* s = src + static_cast<size_t>(y++) * stride;
            const float here = static_cast<float>(cut), next = static_cast<float>(dst_h - cut);
            for (size_t i = 0; i < row_len; ++i) {
                const float value = static_cast<float>(straight_alpha && i % 4 != 3 ? s[i] * s[i | 3] : s[i]);
                column[i] += value * here;
                carried[i] = value * next;
            }
        }
        else {
            std::fill(carried_row.begin(), carried_row.end(), 0.f);
        }

        // 3. The same across, four channels at once.
        const XMFLOAT4* pixel = reinterpret_cast<const XMFLOAT4*>(column);
        const XMFLOAT4* const first = pixel;
        uint8_t* out = dst + static_cast<size_t>(dst_y) * dst_w * 4;
        XMVECTOR carry = XMVectorZero();
        for (int i = 0; i < dst_w; ++i, out += 4) {
            XMVECTOR sum = XMVectorZero();
            for (const XMFLOAT4* const end = first + across.end[i]; pixel < end; ++pixel) sum = XMVectorAdd(sum, XMLoadFloat4(pixel));
            sum = XMVectorMultiplyAdd(sum, XMVectorReplicate(static_cast<float>(dst_w)), carry);
            carry = XMVectorZero();
            if (across.cut[i] > 0) {
                const XMVECTOR value = XMLoadFloat4(pixel++);
                sum = XMVectorMultiplyAdd(value, XMVectorReplicate(static_cast<float>(across.cut[i])), sum);
                carry = XMVectorScale(value, static_cast<float>(dst_w - across.cut[i]));
            }

            XMVECTOR colour = XMVectorScale(sum, to_byte);
            if (straight_alpha) {
                const float alpha = XMVectorGetW(sum);
                colour = XMVectorSetW(XMVectorScale(sum, alpha > 0 ? 1.f / alpha : 0.f), alpha * to_byte);
            }
            PackedVector::XMStoreUByte4(reinterpret_cast<PackedVector::XMUBYTE4*>(out), XMVectorRound(colour)); // the store truncates
        }
    }
    return true;
}

HeifReader::HeifReader() {
    // The heif_initializer_ member handles initialization automatically.
}

HeifReader::~HeifReader() {
    // The heif_initializer_ member handles deinitialization automatically.
}

HeifError HeifReader::GetPrimaryImageSize(const std::string& input_filename, int& width, int& height) {
    std::shared_ptr<heif_context> context(heif_context_alloc(), heif_context_free);
    if (heif_context_read_from_file(context.get(), input_filename.c_str(), nullptr).code) {
        return HeifError::FileReadError;
    }
    heif_image_handle* handle = nullptr;
    if (heif_context_get_primary_image_handle(context.get(), &handle).code) {
        return HeifError::NoPrimaryImage;
    }
    width = heif_image_handle_get_width(handle);
    height = heif_image_handle_get_height(handle);
    heif_image_handle_release(handle);
    return HeifError::Ok;
}

/**
 * @brief Extracts the thumbnail and decodes it into a raw RGBA buffer.
 * If no embedded thumbnail is found, it generates one by scaling the primary image, unless embedded_only:
 * then it returns NoThumbnailFound, so a caller that decodes the full image next doesn't decode it twice.
 */
HeifError HeifReader::ExtractThumbnail(const std::string& input_filename, PixelBuffer& out_buffer, bool embedded_only) {
    // 1. Open the file and create the context.
    std::shared_ptr<heif_context> context(heif_context_alloc(),
        [](heif_context* c) { heif_context_free(c); });

    heif_error err = heif_context_read_from_file(context.get(), input_filename.c_str(), nullptr);
    if (err.code != 0) {
        return HeifError::FileReadError;
    }

    // 2. Get the primary image handle, needed for dimensions and thumbnail lookup.
    heif_image_handle* primary_image_handle = nullptr;
    err = heif_context_get_primary_image_handle(context.get(), &primary_image_handle);
    if (err.code) {
        return HeifError::NoPrimaryImage;
    }
    // Manage its lifetime since we'll need it throughout this function.
    std::shared_ptr<heif_image_handle> primary_handle_guard(primary_image_handle, heif_image_handle_release);

    // 3. Set the primary image dimensions in the output buffer for the caller.
    out_buffer.primaryImageWidth = heif_image_handle_get_width(primary_image_handle);
    out_buffer.primaryImageHeight = heif_image_handle_get_height(primary_image_handle);
    out_buffer.straightAlpha = HasStraightAlpha(primary_image_handle);

    // 4. Use the largest embedded thumbnail that decodes: some files hold one libheif can't read.
    for (heif_item_id id : ThumbnailIdsLargestFirst(primary_image_handle)) {
        heif_image_handle* thumbnail_handle = nullptr;
        if (heif_image_handle_get_thumbnail(primary_image_handle, id, &thumbnail_handle).code == heif_error_Ok &&
            ExtractImageToBuffer(thumbnail_handle, out_buffer) == HeifError::Ok) { // takes ownership of the handle
            return HeifError::Ok;
        }
    }

    if (embedded_only) {
        return HeifError::NoThumbnailFound;
    }

    // --- FALLBACK LOGIC: No embedded thumbnail found, so we generate one. ---

    // 5. First, we must decode the full primary image.
    heif_image* primary_image = nullptr;
    err = heif_decode_image(primary_image_handle, &primary_image, heif_colorspace_RGB, heif_chroma_interleaved_RGBA, nullptr);
    if (err.code) {
        return HeifError::ImageDecodeError;
    }
    // Ensure the decoded primary image is released when we're done with it.
    std::shared_ptr<heif_image> primary_image_guard(primary_image, heif_image_release);

    // 6. Check if the primary image needs to be scaled.
    const int primary_w = heif_image_get_width(primary_image, heif_channel_interleaved);
    const int primary_h = heif_image_get_height(primary_image, heif_channel_interleaved);
    const int longest_side = std::max(primary_w, primary_h);

    if (longest_side <= 800) {
        // The primary image is small enough, use it directly as the thumbnail.
        return FillPixelBufferFromImage(primary_image, out_buffer);
    }
    else {
        // Scale down, but keep at least one pixel of a very thin image.
        out_buffer.width = std::max(1, static_cast<int>(int64_t{ primary_w } * 800 / longest_side));
        out_buffer.height = std::max(1, static_cast<int>(int64_t{ primary_h } * 800 / longest_side));
        out_buffer.dataSize = out_buffer.width * out_buffer.height * 4;
        std::unique_ptr<uint8_t[]> pixels(new uint8_t[out_buffer.dataSize]);
        if (!ShrinkByAveraging(primary_image, out_buffer.straightAlpha != 0, pixels.get(), out_buffer.width, out_buffer.height)) {
            return HeifError::ImageDecodeError;
        }
        out_buffer.data = pixels.release();
        return HeifError::Ok;
    }
}

/**
 * @brief Extracts the primary image and decodes it into a raw RGBA buffer.
 *        Also outputs whether the file contains sequence tracks (an animation).
 */
HeifError HeifReader::ExtractPrimaryImage(const std::string& input_filename, PixelBuffer& out_buffer, bool& out_is_animated) {
    // 1. Open the file and create the context.
    std::shared_ptr<heif_context> context(heif_context_alloc(),
        [](heif_context* c) { heif_context_free(c); });

    heif_error err = heif_context_read_from_file(context.get(), input_filename.c_str(), nullptr);
    if (err.code != 0) {
        return HeifError::FileReadError;
    }

    return ExtractPrimaryImageFromContext(context.get(), out_buffer, out_is_animated);
}

/**
 * @brief Extracts the primary image and decodes it into a raw RGBA buffer directly from memory.
 *        Also outputs a fast check for sequence tracks (animations).
 */
HeifError HeifReader::ExtractPrimaryImageFromMemory(const uint8_t* data, size_t size, PixelBuffer& out_buffer, bool& out_is_animated) {
    // 1. Create a memory-mapped context.
    std::shared_ptr<heif_context> context(heif_context_alloc(), [](heif_context* c) { heif_context_free(c); });

    heif_error err = heif_context_read_from_memory_without_copy(context.get(), data, size, nullptr);
    if (err.code != 0) {
        return HeifError::FileReadError;
    }

    return ExtractPrimaryImageFromContext(context.get(), out_buffer, out_is_animated);
}

HeifError HeifReader::ExtractPrimaryImageFromContext(heif_context* context, PixelBuffer& out_buffer, bool& out_is_animated) {
    out_is_animated = heif_context_has_sequence(context);

    heif_image_handle* primary_image_handle = nullptr;
    heif_error err = heif_context_get_primary_image_handle(context, &primary_image_handle);
    if (err.code) {
        return out_is_animated ? ExtractFirstFrame(context, out_buffer) : HeifError::NoPrimaryImage;
    }

    out_buffer.primaryImageWidth = heif_image_handle_get_width(primary_image_handle);
    out_buffer.primaryImageHeight = heif_image_handle_get_height(primary_image_handle);

    // Takes ownership of primary_image_handle.
    return ExtractImageToBuffer(primary_image_handle, out_buffer);
}

HeifError HeifReader::ExtractFirstFrame(const heif_context* context, PixelBuffer& out_buffer) {
    std::shared_ptr<heif_track> track(heif_context_get_track(context, 0), heif_track_release); // 0: the first visual track
    if (!track) {
        return HeifError::NoPrimaryImage;
    }

    heif_image* image = nullptr;
    heif_error err = heif_track_decode_next_image(track.get(), &image, heif_colorspace_RGB, heif_chroma_interleaved_RGBA, nullptr);
    if (err.code || !image) {
        return HeifError::ImageDecodeError;
    }
    std::shared_ptr<heif_image> image_guard(image, heif_image_release);

    const HeifError filled = FillPixelBufferFromImage(image, out_buffer);
    if (filled != HeifError::Ok) return filled;
    out_buffer.primaryImageWidth = out_buffer.width;
    out_buffer.primaryImageHeight = out_buffer.height;
    out_buffer.straightAlpha = heif_track_has_alpha_channel(track.get()) != 0;
    return HeifError::Ok;
}

/**
 * @brief Private helper to decode any image handle into a packed RGBA buffer.
 * This function contains the common logic for decoding, buffer allocation, and pixel copy.
 */
HeifError HeifReader::ExtractImageToBuffer(heif_image_handle* image_handle, PixelBuffer& out_buffer) {
    // Take ownership of the incoming handle and ensure it's released upon exit.
    std::shared_ptr<heif_image_handle> handle_guard(image_handle, heif_image_handle_release);

    // Too large for the buffer: fail before a decode that can take seconds and gigabytes.
    if (!FitsPixelBuffer(heif_image_handle_get_width(image_handle), heif_image_handle_get_height(image_handle))) {
        return HeifError::ImageDecodeError;
    }

    // Decode the image handle into a raw heif_image object.
    heif_image* image = nullptr;
    heif_error err = heif_decode_image(image_handle, &image, heif_colorspace_RGB, heif_chroma_interleaved_RGBA, nullptr);

    if (err.code) {
        return HeifError::ImageDecodeError;
    }
    // Manage the decoded image's lifetime.
    std::shared_ptr<heif_image> image_guard(image, heif_image_release);

    // The colour profile (#86) rides in the pixels' allocation, so FreePixelBuffer frees it too.
    size_t icc_size = heif_image_handle_get_raw_color_profile_size(image_handle);
    if (icc_size > (4u << 20)) icc_size = 0; // larger is malformed; the managed side caps it the same way
    const HeifError filled = FillPixelBufferFromImage(image, out_buffer, icc_size);
    if (filled != HeifError::Ok) return filled;
    out_buffer.straightAlpha = HasStraightAlpha(image_handle);
    if (out_buffer.data && icc_size > 0 &&
        heif_image_handle_get_raw_color_profile(image_handle, out_buffer.data + out_buffer.dataSize).code == heif_error_Ok)
        out_buffer.iccSize = static_cast<int>(icc_size);

    heif_color_profile_nclx* nclx = nullptr;
    if (heif_image_handle_get_nclx_color_profile(image_handle, &nclx).code == heif_error_Ok && nclx) {
        out_buffer.nclxPrimaries = static_cast<uint16_t>(nclx->color_primaries);
        out_buffer.nclxTransfer = static_cast<uint16_t>(nclx->transfer_characteristics);
        heif_nclx_color_profile_free(nclx);
    }

    return HeifError::Ok;
}

/**
 * @brief [NEW HELPER] Fills a PixelBuffer from a decoded heif_image.
 * This function contains the common logic for allocating the buffer and
 * using PixelBufferEncoder to fill it with pixel data.
 */
HeifError HeifReader::FillPixelBufferFromImage(const heif_image* image, PixelBuffer& out_buffer, size_t extra_bytes) {
    // The decoded size: the size the file declares needn't match it.
    const int width = heif_image_get_width(image, heif_channel_interleaved);
    const int height = heif_image_get_height(image, heif_channel_interleaved);
    if (!FitsPixelBuffer(width, height)) return HeifError::ImageDecodeError;
    out_buffer.width = width;
    out_buffer.height = height;

    // Allocate the final raw buffer on the heap. Ownership is transferred to the caller.
    out_buffer.dataSize = width * height * 4;
    if (out_buffer.dataSize == 0) {
        out_buffer.data = nullptr; // Ensure data is null for zero-pixel images
        return HeifError::Ok;
    }
    out_buffer.data = new uint8_t[static_cast<size_t>(out_buffer.dataSize) + extra_bytes];

    // Use the PixelBufferEncoder to fill the allocated buffer.
    PixelBufferEncoder::Encode(image, width, height, out_buffer.data);
    return HeifError::Ok;
}