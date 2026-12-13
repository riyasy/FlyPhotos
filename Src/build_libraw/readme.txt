vcpkg manifest for LibRaw, linked STATICALLY into FlyNativeLibRaw.dll.
Installed by Src\02_vcpkg_libraw.ps1 (also run by 00_build_all.ps1), and by both CI workflows.

Kept apart from build_libheif (dynamic triplets) and build_directxtex (so a LibRaw bump touches only this
folder). Triplets are all-static, static CRT (/MT), release only, matching FlyNativeLibRaw.

ports\libraw is an overlay of vcpkg's 0.22.3 port:
  - REF: LibRaw master c0775147 (after Snapshot202611; reports 0.23.0-Snapshot202611). 0.22.x has no
    Nikon HE/HE* decoder; LibRaw-cmake's source glob picks up src\decoders\nikonhe.cpp on its own.
  - jasper (RED R3D only) and lcms (custom camera profiles) are off.
  - The "openmp" feature is on: dcraw_process runs on vcomp140.dll, which 03_native_dlls.ps1 copies to
    FlyPhotos\External. zlib is linked statically (deflate DNG).
  - parallel-dng-tiles.patch extends the thread-safe LibRaw build to unpack independent lossless
    JPEG DNG tiles in parallel. Unsupported layouts use LibRaw's serial decoder.
  - cached-dng-strips.patch accelerates eligible 14-bit, predictor-1 CFA DNG strips with a
    Huffman difference cache and falls back to LibRaw's original decoder on rejection.

Licence: LibRaw is dual LGPL-2.1 / CDDL-1.0; Fly uses it under CDDL-1.0 (static linking allowed). The
source pointer and the bundled notices (DCB/FBDD, X3F, Adobe DNG SDK, zlib) are in ThirdPartyNotices.txt.

How to update LibRaw
    Set REF in ports\libraw\portfile.cmake to the new commit, set SHA512 to 0, run 02_vcpkg_libraw.ps1,
    copy the SHA512 vcpkg reports into the portfile, rerun. Rebuild FlyNativeLibRaw for x64 and ARM64,
    bump FlyNativeLibRaw\version.h, and update the commit in ThirdPartyNotices.txt.
