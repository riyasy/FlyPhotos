/**
 * @file native_exports.h
 * @brief Defines the C-style P/Invoke API for the HeifReader library.
 *
 * This header declares the functions exported from the DLL for use by other
 * languages like C#. It uses extern "C" to prevent C++ name mangling.
 */

#pragma once

#ifndef NATIVE_EXPORTS_H
#define NATIVE_EXPORTS_H

#include <Windows.h>
#include <cstdint> // For uint8_t
#include "HeifReader.h" // Provides HeifError and PixelBuffer definitions

#ifdef __cplusplus
extern "C" {
#endif

    /// @brief Decodes the primary HEIC image into a raw RGBA pixel buffer.
    /// @param heic_path Path to the input .heic file (UTF-16).
    /// @param out_buffer Pointer to a struct to receive the decoded image data.
    /// @return A HeifError code indicating the result.
    /// @note The caller MUST call FreePixelBuffer() on the out_buffer to prevent a memory leak.
    __declspec(dllexport) HeifError ExtractPrimaryImage(const wchar_t* heic_path, PixelBuffer* out_buffer);

    /// @brief Decodes the primary HEIC image into a raw RGBA pixel buffer, reporting sequence status.
    /// @param heic_path Path to the input .heic file (UTF-16).
    /// @param out_buffer Pointer to a struct to receive the decoded image data.
    /// @param out_is_animated Boolean pointer to receive whether the file contains an animation sequence.
    /// @return A HeifError code indicating the result.
    /// @note The caller MUST call FreePixelBuffer() on the out_buffer to prevent a memory leak.
    __declspec(dllexport) HeifError ExtractPrimaryImageAndAnimationStatus(const wchar_t* heic_path, PixelBuffer* out_buffer, bool* out_is_animated);

    /// @brief Decodes the thumbnail from a HEIC image into a raw RGBA pixel buffer.
    /// @param heic_path Path to the input .heic file (UTF-16).
    /// @param out_buffer Pointer to a struct to receive the decoded image data.
    /// @return A HeifError code indicating the result.
    /// @note The caller MUST call FreePixelBuffer() on the out_buffer to prevent a memory leak.
    __declspec(dllexport) HeifError ExtractThumbnail(const wchar_t* heic_path, PixelBuffer* out_buffer);

    /// @brief Decodes only an embedded thumbnail; NoThumbnailFound, with just the primary image's size, when the file has none.
    /// @note The caller MUST call FreePixelBuffer() on the out_buffer to prevent a memory leak.
    __declspec(dllexport) HeifError ExtractEmbeddedThumbnail(const wchar_t* heic_path, PixelBuffer* out_buffer);

    /// @brief Reads the primary image's size from the header; decodes nothing.
    __declspec(dllexport) HeifError GetPrimaryImageSize(const wchar_t* heic_path, int* out_width, int* out_height);

    /// @brief Frees the native memory allocated within a PixelBuffer struct.
    /// @param buffer Pointer to the PixelBuffer whose internal data buffer needs to be freed.
    __declspec(dllexport) void FreePixelBuffer(PixelBuffer* buffer);

    /// @brief Decodes the primary image into a raw RGBA pixel buffer directly from memory, reporting sequence status.
    /// @param data Pointer to the file data in memory.
    /// @param size Size of the file data in bytes.
    /// @param out_buffer Pointer to a struct to receive the decoded image data.
    /// @param out_is_animated Boolean pointer to receive whether the file contains an animation sequence.
    /// @return A HeifError code indicating the result.
    /// @note The caller MUST call FreePixelBuffer() on the out_buffer to prevent a memory leak.
    __declspec(dllexport) HeifError ExtractPrimaryImageAndAnimationStatusFromMemory(const uint8_t* data, size_t size, PixelBuffer* out_buffer, bool* out_is_animated);

    // --- AVIF Animation Exports ---

    /// @brief Opens an AVIF/HEIF animation file from memory and caches its frame metadata.
    /// @param data Pointer to the file data in memory.
    /// @param size Size of the file data in bytes.
    /// @return An opaque handle to the animation context `AnimatedAvifReader`, or nullptr on failure. This handle must be passed to subsequent Avif export functions.
    __declspec(dllexport) void* OpenAvifAnimation(const uint8_t* data, size_t size);

    /// @brief Checks quickly if the given context handle holds an animated sequence.
    /// @param handle Opaque handle to the `AnimatedAvifReader` context.
    /// @return True if it contains a sequence track, false otherwise.
    __declspec(dllexport) bool IsAvifAnimated(void* handle);

    /// @brief Whether the sequence's frames carry alpha; false for a null handle.
    __declspec(dllexport) bool AvifHasAlpha(void* handle);

    /// @brief Retrieves the width of the animated AVIF canvas.
    /// @param handle Opaque handle to the `AnimatedAvifReader` context.
    /// @return The width in pixels, or 0 if invalid.
    __declspec(dllexport) int GetAvifCanvasWidth(void* handle);

    /// @brief Retrieves the height of the animated AVIF canvas.
    /// @param handle Opaque handle to the `AnimatedAvifReader` context.
    /// @return The height in pixels, or 0 if invalid.
    __declspec(dllexport) int GetAvifCanvasHeight(void* handle);

    /// @brief Retrieves the length of one loop of the animation.
    /// @param handle Opaque handle to the `AnimatedAvifReader` context.
    /// @return One loop in ms, or 0 if unknown or invalid.
    __declspec(dllexport) int GetAvifLoopDurationMs(void* handle);

    /// @brief Decodes the next sequence frame into a pre-allocated BGRA buffer and returns its duration in ms.
    /// @param handle Opaque handle to the `AnimatedAvifReader` context.
    /// @param out_bgra_buffer A pre-allocated buffer of size Width * Height * 4. This ensures a 0-allocation decode path.
    /// @return The duration of the decoded frame in ms, or 0 if EOF or an error occurred.
    __declspec(dllexport) int DecodeNextAvifFrame(void* handle, uint8_t* out_bgra_buffer);

    /// @brief Resets the animation track to the beginning to loop the animation continuously.
    /// @param handle Opaque handle to the `AnimatedAvifReader` context.
    __declspec(dllexport) void ResetAvifAnimation(void* handle);

    /// @brief Closes the animation and releases all libheif associated memory for the given context.
    /// @param handle Opaque handle to the `AnimatedAvifReader` context.
    __declspec(dllexport) void CloseAvifAnimation(void* handle);

#ifdef __cplusplus
}
#endif

#endif // NATIVE_EXPORTS_H