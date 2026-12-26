#include "NativeExports.h"

#include <cstring>

JxlError GetJxlSize(const wchar_t* jxl_path, int* out_width, int* out_height)
{
    if (!out_width || !out_height) return JxlError::InvalidInput;
    return ReadJxlSize(jxl_path, *out_width, *out_height);
}

JxlError ExtractJxlImage(const wchar_t* jxl_path, int preview_max, int full_limit, const volatile int32_t* cancel,
    PixelBuffer* out_buffer)
{
    if (!out_buffer) return JxlError::InvalidInput;
    // On success this hands ownership of out_buffer->data to the caller.
    return DecodeJxl(jxl_path, preview_max, full_limit, cancel, *out_buffer);
}

JxlError ExtractJxlTiles(const wchar_t* jxl_path, uint8_t* const* tiles, int cols, int rows, int width, int height,
    const volatile int32_t* cancel, PixelBuffer* out_color)
{
    if (!out_color) return JxlError::InvalidInput;
    return DecodeJxlToTiles(jxl_path, tiles, cols, rows, width, height, cancel, *out_color);
}

void FreePixelBuffer(PixelBuffer* buffer)
{
    if (buffer && buffer->data)
    {
        delete[] buffer->data;
        buffer->data = nullptr;
    }
}
