#pragma once
#include <windows.h>

// Every Wine builtin DLL has this at 0x40, in its DOS stub before the PE header. No Windows DLL does.
inline bool wine_builtin_image(const void* image, SIZE_T size) {
    static const char kStub[] = "Wine builtin DLL";
    constexpr SIZE_T kEnd = 0x40 + sizeof kStub - 1;
    if (!image || size < kEnd) return false;
    const auto* dos = static_cast<const IMAGE_DOS_HEADER*>(image);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < LONG(kEnd)) return false;
    const char* at = static_cast<const char*>(image) + 0x40;
    for (SIZE_T i = 0; i < sizeof kStub - 1; ++i)
        if (at[i] != kStub[i]) return false;
    return true;
}

inline SIZE_T readable_at(const void* p) {
    constexpr DWORD kRead = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    MEMORY_BASIC_INFORMATION m;
    if (!p || VirtualQuery(p, &m, sizeof m) != sizeof m || m.State != MEM_COMMIT || !(m.Protect & kRead) || (m.Protect & PAGE_GUARD)) return 0;
    return m.RegionSize - SIZE_T(static_cast<const char*>(p) - static_cast<const char*>(m.BaseAddress));
}

// Proton's HideWineExports hides wine_get_version from GetProcAddress, not ntdll's DOS stub.
inline bool wine_ntdll() {
    const HMODULE nt = GetModuleHandleW(L"ntdll.dll");
    if (!nt) return false;
    return GetProcAddress(nt, "wine_get_version") || wine_builtin_image(nt, readable_at(nt));
}
