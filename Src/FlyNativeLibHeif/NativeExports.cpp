#include "pch.h"
#include "NativeExports.h"
#include <atlstr.h>
#include <memory>

// Every export that can throw catches everything: an exception that reaches .NET ends a Native AOT process.

/**
 * @brief Converts a std::wstring (UTF-16) to a std::string (ANSI/UTF-8).
 * This is a helper function used to pass file paths from the C#/.NET world
 * to the C++ libraries that expect narrow character strings.
 * @param wstr The wide string to convert.
 * @return The converted narrow string.
 */
static std::string WStringToString(const std::wstring& wstr)
{
    return std::string(CW2A(wstr.c_str(), CP_UTF8));
}

/**
 * @brief C-API function to extract the primary image into a raw RGBA buffer.
 * Kept for callers that don't need the animation status; delegates to
 * ExtractPrimaryImageAndAnimationStatus.
 */
HeifError ExtractPrimaryImage(const wchar_t* heic_path, PixelBuffer* out_buffer) {
    bool is_animated = false;
    return ExtractPrimaryImageAndAnimationStatus(heic_path, out_buffer, &is_animated);
}

/**
 * @brief C-API function to extract the primary image into a raw RGBA buffer, reporting sequence status.
 * This function serves as the boundary between managed C# and native C++,
 * wrapping the object-oriented C++ HeifReader class in a simple C-style function.
 */
HeifError ExtractPrimaryImageAndAnimationStatus(const wchar_t* heic_path, PixelBuffer* out_buffer, bool* out_is_animated)
try {
    // Basic input validation to prevent null pointer dereferences.
    if (!heic_path || !out_buffer || !out_is_animated) { return HeifError::InvalidInput; }
    // Zero out the output buffer to ensure it's in a known-good state, especially on failure.
    memset(out_buffer, 0, sizeof(PixelBuffer));
    *out_is_animated = false;

    // Instantiate the C++ reader class which contains the core logic.
    HeifReader reader;
    // Create a temporary buffer on the stack to be filled by the reader.
    PixelBuffer cppBuffer; // Now contains a raw pointer
    // Convert the incoming UTF-16 path to a string format the reader can use.
    const std::string input_file = WStringToString(heic_path);

    // Call the main C++ implementation. This allocates memory for pixel data inside cppBuffer.
    HeifError result = reader.ExtractPrimaryImage(input_file, cppBuffer, *out_is_animated);

    // If successful, copy the pointer and dimensions directly. NO memcpy of pixels!
    // This struct copy transfers ownership of the allocated memory (cppBuffer.data)
    // from the C++ side to the C# caller.
    if (result == HeifError::Ok) {
        *out_buffer = cppBuffer;
    }

    // Return the result code to the caller.
    return result;
}
catch (...) { return HeifError::ImageDecodeError; }

HeifError GetPrimaryImageSize(const wchar_t* heic_path, int* out_width, int* out_height)
try {
    if (!heic_path || !out_width || !out_height) { return HeifError::InvalidInput; }
    *out_width = *out_height = 0;
    HeifReader reader;
    return reader.GetPrimaryImageSize(WStringToString(heic_path), *out_width, *out_height);
}
catch (...) { return HeifError::FileReadError; }

/**
 * @brief C-API function to extract the thumbnail image into a raw RGBA buffer.
 * This is the C-style wrapper for the thumbnail extraction functionality.
 */
static HeifError ExtractThumbnailImpl(const wchar_t* heic_path, PixelBuffer* out_buffer, bool embedded_only);

HeifError ExtractThumbnail(const wchar_t* heic_path, PixelBuffer* out_buffer) {
    return ExtractThumbnailImpl(heic_path, out_buffer, false);
}

/**
 * @brief Like ExtractThumbnail, but returns NoThumbnailFound instead of generating one from the primary image.
 * For the first photo, whose full image is decoded right after: generating would decode it twice.
 */
HeifError ExtractEmbeddedThumbnail(const wchar_t* heic_path, PixelBuffer* out_buffer) {
    return ExtractThumbnailImpl(heic_path, out_buffer, true);
}

static HeifError ExtractThumbnailImpl(const wchar_t* heic_path, PixelBuffer* out_buffer, bool embedded_only)
try {
    // Basic input validation.
    if (!heic_path || !out_buffer) { return HeifError::InvalidInput; }
    // Ensure the output buffer is clean before proceeding.
    memset(out_buffer, 0, sizeof(PixelBuffer));

    // Instantiate the core C++ reader class.
    HeifReader reader;
    PixelBuffer cppBuffer; // Now contains a raw pointer
    // Convert the file path for use by the C++ class.
    const std::string input_file = WStringToString(heic_path);

    // Call the C++ method to extract the thumbnail, which allocates memory inside cppBuffer.
    HeifError result = reader.ExtractThumbnail(input_file, cppBuffer, embedded_only);

    // If successful, copy the pointer and dimensions directly. NO memcpy of pixels!
    // This transfers ownership of the heap-allocated pixel buffer to the C# caller.
    if (result == HeifError::Ok) {
        *out_buffer = cppBuffer;
    }
    else if (result == HeifError::NoThumbnailFound) {
        // The size alone: the caller picks its next decoder by it. No pixels, so nothing to free.
        out_buffer->primaryImageWidth = cppBuffer.primaryImageWidth;
        out_buffer->primaryImageHeight = cppBuffer.primaryImageHeight;
    }

    return result;
}
catch (...) { return HeifError::ImageDecodeError; }

/**
 * @brief C-API function to free the memory allocated by the extraction functions.
 * This function MUST be called from the managed (C#) side to release the unmanaged
 * memory buffer pointed to by `PixelBuffer.data`. Failure to do so will result
 * in a memory leak.
 */
void FreePixelBuffer(PixelBuffer* buffer) {
    // Check for a valid buffer and an allocated data pointer to prevent crashes.
    if (buffer && buffer->data) {
        // Free the memory that was allocated inside C++ with `new[]`.
        delete[] buffer->data;
        // Null out the pointer to prevent a double-free if this function is accidentally called again.
        buffer->data = nullptr;
    }
}

/**
 * @brief C-API function to extract the primary image into a raw RGBA buffer directly from memory, reporting sequence status.
 * This function serves as the boundary between managed C# and native C++ memory for in-RAM decodes.
 */
HeifError ExtractPrimaryImageAndAnimationStatusFromMemory(const uint8_t* data, size_t size, PixelBuffer* out_buffer, bool* out_is_animated)
try {
    if (!data || size == 0 || !out_buffer || !out_is_animated) { return HeifError::InvalidInput; }
    memset(out_buffer, 0, sizeof(PixelBuffer));
    *out_is_animated = false;

    HeifReader reader;
    PixelBuffer cppBuffer;

    HeifError result = reader.ExtractPrimaryImageFromMemory(data, size, cppBuffer, *out_is_animated);

    if (result == HeifError::Ok) {
        *out_buffer = cppBuffer;
    }

    return result;
}
catch (...) { return HeifError::ImageDecodeError; }

// --- AVIF Animation Exports ---

#include "AnimatedAvifReader.h"

/**
 * @brief Opens an AVIF/HEIF animation file from memory and caches its frame metadata.
 * @param data Pointer to the file data in memory.
 * @param size Size of the file data in bytes.
 * @return An opaque handle to the animation context `AnimatedAvifReader`, or nullptr on failure. This handle must be passed to subsequent Avif export functions.
 */
void* OpenAvifAnimation(const uint8_t* data, size_t size)
try {
    if (!data || size == 0) return nullptr;

    auto reader = std::make_unique<AnimatedAvifReader>();
    return reader->Open(data, size) ? reader.release() : nullptr;
}
catch (...) { return nullptr; }

/**
 * @brief Checks quickly if the given context handle holds an animated sequence.
 * @param handle Opaque handle to the `AnimatedAvifReader` context.
 * @return True if it contains a sequence track, false otherwise.
 */
bool IsAvifAnimated(void* handle) {
    if (!handle) return false;
    return static_cast<AnimatedAvifReader*>(handle)->IsAnimated();
}

bool AvifHasAlpha(void* handle) {
    return handle && static_cast<AnimatedAvifReader*>(handle)->HasAlpha();
}

/**
 * @brief Retrieves the width of the animated AVIF canvas.
 * @param handle Opaque handle to the `AnimatedAvifReader` context.
 * @return The width in pixels, or 0 if invalid.
 */
int GetAvifCanvasWidth(void* handle) {
    if (!handle) return 0;
    return static_cast<AnimatedAvifReader*>(handle)->GetWidth();
}

/**
 * @brief Retrieves the height of the animated AVIF canvas.
 * @param handle Opaque handle to the `AnimatedAvifReader` context.
 * @return The height in pixels, or 0 if invalid.
 */
int GetAvifCanvasHeight(void* handle) {
    if (!handle) return 0;
    return static_cast<AnimatedAvifReader*>(handle)->GetHeight();
}

/**
 * @brief Retrieves the length of one loop of the animation.
 * @param handle Opaque handle to the `AnimatedAvifReader` context.
 * @return One loop in ms, or 0 if unknown or invalid.
 */
int GetAvifLoopDurationMs(void* handle) {
    if (!handle) return 0;
    return static_cast<AnimatedAvifReader*>(handle)->GetLoopDurationMs();
}

/**
 * @brief Decodes the next sequence frame into a pre-allocated BGRA buffer and returns its duration in ms.
 * @param handle Opaque handle to the `AnimatedAvifReader` context.
 * @param out_bgra_buffer A pre-allocated buffer of size Width * Height * 4. This ensures a 0-allocation decode path.
 * @return The duration of the decoded frame in ms, or 0 if EOF or an error occurred.
 */
int DecodeNextAvifFrame(void* handle, uint8_t* out_bgra_buffer)
try {
    if (!handle || !out_bgra_buffer) return 0;
    return static_cast<AnimatedAvifReader*>(handle)->DecodeNextFrame(out_bgra_buffer);
}
catch (...) { return 0; }

/**
 * @brief Resets the animation track to the beginning to loop the animation continuously.
 * @param handle Opaque handle to the `AnimatedAvifReader` context.
 */
void ResetAvifAnimation(void* handle)
try {
    if (!handle) return;
    static_cast<AnimatedAvifReader*>(handle)->Reset();
}
catch (...) {}

/**
 * @brief Closes the animation and releases all libheif associated memory for the given context.
 * @param handle Opaque handle to the `AnimatedAvifReader` context.
 */
void CloseAvifAnimation(void* handle) {
    if (handle) {
        delete static_cast<AnimatedAvifReader*>(handle);
    }
}