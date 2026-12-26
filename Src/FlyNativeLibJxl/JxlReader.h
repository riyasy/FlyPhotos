/**
 * @file JxlReader.h
 * @brief Decodes JPEG XL images with libjxl (linked statically).
 */

#pragma once

#include <cstdint>

/// @brief Error codes for JXL decoding. Mirrored by JxlError in NativeJxlBridge.cs.
enum class JxlError {
    Ok = 0,          ///< Decoded.
    InvalidInput,    ///< A null or out-of-range argument.
    FileReadError,   ///< Missing or unreadable file, or not a JPEG XL file.
    DecodeError,     ///< libjxl rejected the file, or it is truncated.
    OutOfMemory,     ///< Could not allocate the output buffer.
    TooLarge,        ///< Over the caller's size limit; the primary size is still filled in.
    Cancelled        ///< The caller's cancel flag was set.
};

/// @brief A C-style struct to pass raw image data to C#. Same layout as FlyNativeLibHeif's PixelBuffer.
/// @note `data` is allocated with new[] here and must be released with FreePixelBuffer().
struct PixelBuffer {
    uint8_t* data;              ///< RGBA8 pixels, rows packed (stride = width * 4), then the ICC profile.
    int dataSize;               ///< Bytes of pixels (the ICC profile follows them).
    int width;                  ///< Width of the decoded image (smaller for previews).
    int height;                 ///< Height of the decoded image.
    int primaryImageWidth;      ///< Width of the full image, orientation applied.
    int primaryImageHeight;     ///< Height of the full image, orientation applied.
    int iccSize;                ///< ICC profile bytes right after the pixels (0: none, or described by nclx).
    uint16_t nclxPrimaries;     ///< 1 with nclxTransfer 13 when the pixels are sRGB; else 0.
    uint16_t nclxTransfer;      ///< See nclxPrimaries.
    uint8_t straightAlpha;      ///< 1: straight alpha, premultiplied on the managed side.
};

/// @brief The full image's size, orientation applied, from the header only.
JxlError ReadJxlSize(const wchar_t* path, int& width, int& height);

/// @brief Decodes the first frame to RGBA8.
/// @param previewMax 0 for the full image, else the result's longer side is at most this. A large image is
///        reduced from its 1/8-resolution DC pass, so the full image is never decoded. Single-threaded.
/// @param fullLimit For the full image: TooLarge when either side is over this (0: no limit).
/// @param cancel Polled between input chunks; may be null.
JxlError DecodeJxl(const wchar_t* path, int previewMax, int fullLimit, const volatile int32_t* cancel, PixelBuffer& out);

/// @brief Decodes the full first frame straight into a TileLevel's tiles (see TilePyramid.cs), straight RGBA8.
/// @param tiles cols * rows pointers, row-major, each to a (1024 + 2 * 2)^2 * 4 byte tile.
/// @param out Receives the colour info; its data holds only the ICC profile (dataSize 0).
JxlError DecodeJxlToTiles(const wchar_t* path, uint8_t* const* tiles, int cols, int rows, int width, int height,
    const volatile int32_t* cancel, PixelBuffer& out);
