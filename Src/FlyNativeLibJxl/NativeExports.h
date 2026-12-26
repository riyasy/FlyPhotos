/**
 * @file NativeExports.h
 * @brief The C-style P/Invoke API of FlyNativeLibJxl (see NativeJxlBridge.cs).
 */

#pragma once

#include "JxlReader.h" // JxlError and PixelBuffer

#ifdef __cplusplus
extern "C" {
#endif

    /// @brief The full image's size, orientation applied, read from the header only.
    __declspec(dllexport) JxlError GetJxlSize(const wchar_t* jxl_path, int* out_width, int* out_height);

    /// @brief Decodes the first frame into straight RGBA8 (see DecodeJxl).
    /// @param preview_max 0 for the full image; else the longer side of a preview, reduced from the DC pass.
    /// @param full_limit For the full image: TooLarge (size still filled in) when a side is over this; 0 for none.
    /// @param cancel Polled between input chunks; may be null.
    /// @note The caller MUST call FreePixelBuffer() on out_buffer after a successful call.
    __declspec(dllexport) JxlError ExtractJxlImage(const wchar_t* jxl_path, int preview_max, int full_limit,
        const volatile int32_t* cancel, PixelBuffer* out_buffer);

    /// @brief Decodes the full first frame straight into a TileLevel's tiles (see DecodeJxlToTiles).
    /// @note out_color's data holds only the ICC profile; free it with FreePixelBuffer().
    __declspec(dllexport) JxlError ExtractJxlTiles(const wchar_t* jxl_path, uint8_t* const* tiles, int cols, int rows,
        int width, int height, const volatile int32_t* cancel, PixelBuffer* out_color);

    /// @brief Frees the data allocated by ExtractJxlImage / ExtractJxlTiles. Safe to call twice.
    __declspec(dllexport) void FreePixelBuffer(PixelBuffer* buffer);

#ifdef __cplusplus
}
#endif
