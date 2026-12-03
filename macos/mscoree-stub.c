/* A stand-in mscoree.dll for voile-wine on the Linux engine, which ships none (it has no Mono). Wine's loader asks
 * mscoree.dll for _CorValidateImage before it maps any IL-only DLL, and refuses the DLL when mscoree is missing. HellForge's
 * Windows programs are self-contained .NET (CoreCLR comes with them), so nothing here runs managed code: the loader only
 * needs the export to exist and succeed. Wine uses it as the IL-only image's entry point, so it also has DllMain's shape. */
#include <windows.h>

__declspec(dllexport) BOOL WINAPI _CorValidateImage(void *image, DWORD reason, void *reserved)
{
    (void)image; (void)reason; (void)reserved;
    return TRUE;
}

__declspec(dllexport) BOOL WINAPI _CorDllMain(HINSTANCE instance, DWORD reason, void *reserved)
{
    (void)instance; (void)reason; (void)reserved;
    return TRUE;
}

__declspec(dllexport) void WINAPI _CorImageUnloading(void *image) { (void)image; }

/* A .NET Framework executable would land here: HellForge has none, so say so instead of failing silently. */
__declspec(dllexport) int WINAPI _CorExeMain(void)
{
    OutputDebugStringA("mscoree stand-in: .NET Framework executables are not supported on the Linux engine\n");
    return 1;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, void *reserved)
{
    (void)instance; (void)reason; (void)reserved;
    return TRUE;
}
