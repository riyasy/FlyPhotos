/**
 * @file heif_reader.h
 * @brief Defines the HeifReader class for reading and decoding HEIC/HEIF images.
 */

#ifndef HEIF_READER_H
#define HEIF_READER_H

#include <string>
#include <libheif/heif.h>
#include <vector>

/// @brief Error codes for HEIF reading operations.
enum class HeifError {
    Ok = 0,               ///< Operation was successful.
    FileNotFound,         ///< The input file was not found.
    FileReadError,        ///< Could not read the input file.
    NoPrimaryImage,       ///< The file has no primary image.
    NoThumbnailFound,     ///< The file has no thumbnail.
    ThumbnailReadError,   ///< Failed to read the thumbnail.
    ImageDecodeError,     ///< Failed to decode the image.
    PngEncodeError,       ///< Failed to encode the output PNG.
    InvalidInput          ///< An input parameter was invalid.
};

/// @brief A C-style struct to pass raw image data to C#.
/// @note The `data` buffer is allocated in C++ and must be freed by the caller.
struct PixelBuffer {
    uint8_t* data = nullptr;  ///< Pointer to the raw RGBA pixel data.
    int dataSize = 0;         ///< Total size of the data buffer in bytes.
    int width = 0;            ///< Width of the decoded image in pixels.
    int height = 0;           ///< Height of the decoded image in pixels.
    int primaryImageWidth = 0;  ///< Width of the original primary image (useful for thumbnails).
    int primaryImageHeight = 0; ///< Height of the original primary image (useful for thumbnails).
    int iccSize = 0;          ///< ICC profile bytes, stored right after the pixels in the same allocation (0: none).
    uint16_t nclxPrimaries = 0; ///< nclx colour primaries (ISO/IEC 23091-2); 0 when the image has no nclx profile.
    uint16_t nclxTransfer = 0;  ///< nclx transfer characteristics; 0 when the image has no nclx profile.
    uint8_t straightAlpha = 0;  ///< 1: the alpha is straight, so the managed side premultiplies it for Win2D.
};

/// @brief A class to read and decode HEIC/HEIF image files.
class HeifReader {
public:
    HeifReader();
    ~HeifReader();

	/// @brief Extracts the thumbnail into a raw RGBA pixel buffer. If no thumbnail exists, generates one from primary image,
	///        unless embedded_only, which returns NoThumbnailFound instead (the caller decodes the full image anyway).
    HeifError ExtractThumbnail(const std::string& input_filename, PixelBuffer& out_buffer, bool embedded_only = false);

    /// @brief Reads the primary image's size from the header; decodes nothing.
    HeifError GetPrimaryImageSize(const std::string& input_filename, int& width, int& height);

    /// @brief Extracts the primary image into a raw RGBA pixel buffer, and outputs whether the file contains sequence tracks.
    HeifError ExtractPrimaryImage(const std::string& input_filename, PixelBuffer& out_buffer, bool& out_is_animated);

    /// @brief Extracts the primary image into a raw RGBA pixel buffer directly from memory, and outputs whether it contains sequence tracks.
    HeifError ExtractPrimaryImageFromMemory(const uint8_t* data, size_t size, PixelBuffer& out_buffer, bool& out_is_animated);

private:
    ///@brief The shared rest of ExtractPrimaryImage and ExtractPrimaryImageFromMemory, once the file is read.
    HeifError ExtractPrimaryImageFromContext(heif_context* context, PixelBuffer& out_buffer, bool& out_is_animated);

    ///@brief Decodes the first frame of a sequence that has no primary image.
    HeifError ExtractFirstFrame(const heif_context* context, PixelBuffer& out_buffer);

    ///@brief Internal helper to decode any image handle into a packed RGBA buffer.
    HeifError ExtractImageToBuffer(heif_image_handle* image_handle, PixelBuffer& out_buffer);

    ///@brief Fills a PixelBuffer at the decoded image's own size; fails above 2 GB.
    HeifError FillPixelBufferFromImage(const heif_image* image, PixelBuffer& out_buffer, size_t extra_bytes = 0);
};

#endif // HEIF_READER_H