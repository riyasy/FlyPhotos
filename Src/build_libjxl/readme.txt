vcpkg manifest for libjxl, linked STATICALLY into FlyNativeLibJxl.dll.
Installed by Src\02_vcpkg_libjxl.ps1, and by both CI workflows.

Kept apart from build_libheif for the same reasons as build_directxtex (see its readme.txt): all-static
triplets with the static CRT (/MT, matching FlyNativeLibJxl), an independent baseline, and no DLLs to copy.

The baseline is newer than build_directxtex's: it is the first that has libjxl 0.12.0, the version
benchmarked against the Windows JPEG XL codecs (docs/work/20261221-jxl-memory-and-oversized, local).

Triplets (triplets\ is passed as --overlay-triplets):
  x64-windows-static-release, arm64-windows-static-release   release only

FlyNativeLibJxl links only the decoder side: jxl.lib, jxl_threads.lib, hwy.lib, brotlidec.lib and
brotlicommon.lib. The port also builds brotlienc, lcms2 and jxl_cms, which the DLL does not need (it never
converts colour inside libjxl; Fly's ColorManagement does).

How to update libjxl
    Run "vcpkg x-update-baseline" in this folder (updates vcpkg-configuration.json), rerun
    02_vcpkg_libjxl.ps1, rebuild FlyNativeLibJxl for x64 and ARM64, run JxlDecoderTests with
    FLY_JXL_CONFORMANCE_DIR set, bump FlyNativeLibJxl\version.h, and update ThirdPartyNotices.txt.

If vcpkg fails with "tmp_pack_XXXXXX: File exists" in %LOCALAPPDATA%\vcpkg\registries, set
X_VCPKG_REGISTRIES_CACHE to an empty folder of your own for that run.
