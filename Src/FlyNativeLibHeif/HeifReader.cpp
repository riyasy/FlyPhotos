#include "pch.h"

#include "HeifReader.h"
#include <algorithm>
#include <memory>
#include <cassert>
#include <utility>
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

HeifReader::HeifReader() {
    // The heif_initializer_ member handles initialization automatically.
}

HeifReader::~HeifReader() {
    // The heif_initializer_ member handles deinitialization automatically.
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
    const int primary_w = out_buffer.primaryImageWidth;
    const int primary_h = out_buffer.primaryImageHeight;
    const int longest_side = std::max(primary_w, primary_h);

    if (longest_side <= 800) {
        // The primary image is small enough, use it directly as the thumbnail.
        FillPixelBufferFromImage(primary_image, out_buffer);
        return HeifError::Ok;
    }
    else {
        // The primary image is large, so we scale it down.
        int thumb_w, thumb_h;
        if (primary_w > primary_h) {
            thumb_w = 800;
            thumb_h = static_cast<int>(primary_h * (800.0 / primary_w));
        }
        else {
            thumb_h = 800;
            thumb_w = static_cast<int>(primary_w * (800.0 / primary_h));
        }

        heif_image* scaled_image = nullptr;
        err = heif_image_scale_image(primary_image, &scaled_image, thumb_w, thumb_h, nullptr);
        if (err.code) {
            return HeifError::ImageDecodeError; // Scaling failed
        }
        // Ensure the newly created scaled image is released.
        std::shared_ptr<heif_image> scaled_image_guard(scaled_image, heif_image_release);

        // Fill the output buffer using the scaled image data.
        FillPixelBufferFromImage(scaled_image, out_buffer);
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

    FillPixelBufferFromImage(image, out_buffer);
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
    FillPixelBufferFromImage(image, out_buffer, icc_size);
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
void HeifReader::FillPixelBufferFromImage(const heif_image* image, PixelBuffer& out_buffer, size_t extra_bytes) {
    // The decoded size: the size the file declares needn't match it.
    const int width = heif_image_get_width(image, heif_channel_interleaved);
    const int height = heif_image_get_height(image, heif_channel_interleaved);
    out_buffer.width = width;
    out_buffer.height = height;

    // Allocate the final raw buffer on the heap. Ownership is transferred to the caller.
    out_buffer.dataSize = width * height * 4;
    if (out_buffer.dataSize == 0) {
        out_buffer.data = nullptr; // Ensure data is null for zero-pixel images
        return;
    }
    out_buffer.data = new uint8_t[static_cast<size_t>(out_buffer.dataSize) + extra_bytes];

    // Use the PixelBufferEncoder to fill the allocated buffer.
    PixelBufferEncoder::Encode(image, width, height, out_buffer.data);
}