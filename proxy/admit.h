// The recorder's admission (the D3D12 proxy's and the Vulkan layer's): which process records, read from the exe's
// scskiller.cfg, the install and Steam's files. The includer defines admit_dir(): the folder of the exe and its ini.
#pragma once
#include <windows.h>
#include <shellapi.h>
#include <aclapi.h>
#include <winternl.h>
#include <share.h>
#include <io.h>
#include <algorithm>
#include <cerrno>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <vector>
#include "recorder_key.h"
#include "admission.h"

#pragma comment(lib, "bcrypt.lib")
#pragma comment(lib, "advapi32.lib")  // RegGetValueW: Steam's folder (vac_now)
#pragma comment(lib, "shell32.lib")   // SHGetKnownFolderPath (recorder_dir), CommandLineToArgvW (vac_now)

static const std::wstring& admit_dir();

// The recorder's config in dir: scskiller.cfg (a mod loader refuses any other .ini in the game folder), else the older
// scskiller.ini only while no scskiller.cfg is there at all: one that can't be looked at is still picked, and refuses.
static std::wstring config_path(const std::wstring& dir) {
    if (dir.empty()) return L"scskiller.ini";
    const std::wstring cfg = dir + L"scskiller.cfg";
    if (GetFileAttributesW(cfg.c_str()) != INVALID_FILE_ATTRIBUTES) return cfg;
    const DWORD e = GetLastError();
    return e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND ? dir + L"scskiller.ini" : cfg;
}

static long long unix_ms() { return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count(); }
// An environment variable into v; false when unset, empty or too long for v (the call then leaves v unwritten).
template <size_t N> static bool env(const wchar_t* name, wchar_t (&v)[N]) {
    DWORD n = GetEnvironmentVariableW(name, v, N);
    return n && n < N;
}
// A module's path as the loader reports it, at any length; "" when it can't be had or passes 32,768 characters. Wine names
// one on no drive unix\... (its \??\unix\ path less \??\), which would open relative to the current folder: \\?\unix\... here.
static std::wstring module_path(HMODULE m) {
    for (DWORD size = MAX_PATH;; size = std::min<DWORD>(size * 2, 32768)) {
        std::wstring s(size, L'\0');
        const DWORD n = GetModuleFileNameW(m, s.data(), size);
        if (!n) return L"";
        if (n < size) return s.resize(n), s.rfind(L"unix\\", 0) ? s : L"\\\\?\\" + s;
        if (size == 32768) return L"";
    }
}
// The exe is on no Wine drive (module_path's \\?\unix\): the game's prefix has no drive for its folder.
static bool driveless() { return !module_path(nullptr).rfind(L"\\\\?\\unix\\", 0); }
// Admission, decided once at the first device (any path: D3D12CreateDevice, a device factory, a D3D11 device), or earlier
// when D3D12GetInterface hands out an SDK configuration or a device factory, before either is hooked. The recorder records
// for the whole run only when all hold, else it is a pure pass-through (no device hooked, nothing written in the game
// folder):
//  - scskiller.cfg's exe_size= and exe_time= are this process's exe as it is now, and its sig= is the HMAC the app made of
//    them, the exe's file key, root= (and pid=/pid_time=) with its own key (recorder.key in its recorder folder, outside
//    every game folder; recorder_sig). The app takes the stamp before a full anti-cheat check of the install
//    (GameFiles.DetectAntiCheat walks it; this dll doesn't) and signs it only when that check is clean, so an exe updated
//    since, or during it, is refused, and so is an ini that SCSKiller didn't write, or wrote for another exe or root;
//  - no anti-cheat marker in this folder or in any folder above it up to the install root (root=, relative to this folder;
//    one that isn't this folder or above it refuses, so does one more than 64 up), each listed whole: the built-in list,
//    plus scskiller.cfg markers= (it only adds; malformed: no). pid= and pid_time= (its creation FILETIME, UTC; under Wine
//    its Linux pid and /proc start time, wine_bound) name the one process the app started suspended itself for an offline
//    session: for that process EasyAntiCheat's names
//    leave the list; any other process with that ini is refused;
//  - no "Riot Games" folder in the exe's path;
//  - no anti-cheat client module loaded, and not a VAC game by Steam's files (vac_now);
//  - this dll was loaded from the exe's folder;
//  - this folder isn't on the app's revocation list (recorder.revoked: folders whose scskiller.cfg it couldn't take out);
//  - its signed arm= is the one the recorder folder's arms\ keeps for this folder (a removal deletes it);
//  - the recorder folder is out of the game's reach: not in the install or, under Wine, the prefix, and under Wine named by
//    a scskiller.ledger on Z:;
//  - scskiller.cfg is still as it was read when the decision is made (the app takes it out when it finds anti-cheat).
// risk=1 with that binding, inside the signed stamp (a session the user confirmed at their own risk, beside the anti-cheat):
// the marker, Riot, client and VAC checks still run but refuse on nothing they find, and the log names it all once, as it
// opens. Nothing is hidden from the anti-cheat. risk= without pid= or with another value is refused ("risk= malformed").
// What a check couldn't inspect (a folder that can't be listed, Steam files that can't be read) refuses as without risk.
// Decided early at D3D12GetInterface, the same verdict runs again at the first device, and every device waits for it: a run
// it refuses becomes a pass-through there, before any device hook, with the SDK configuration's and the factories' slots
// put back (one another hook took meanwhile stays, forwarding through ours, and the refused line says so). Such a run has
// already opened scskiller.log, which then ends with that refusal and records nothing after it. A thread already in one of
// those hooks, or entering one later, forwards: the originals it reads stay valid and this dll stays loaded (pin_self).
// Inside a DllMain chain (this thread holds the loader lock) D3D12GetInterface decides and hooks nothing: a device factory
// got there isn't recorded, nor one whose vtable lies outside every module (a wrapper's heap copy), which couldn't be put back,
// nor one from a second SDK configuration vtable (only one is tracked for the put-back).
// Accepted limits: a client that loads later in an admitted run isn't caught here, under risk or not (the app removes the
// recorder at its next check); anti-cheat an update adds deeper in the install than those listings, without changing the
// exe, is admitted until the app's next check (every 2 minutes while it runs, at its start otherwise) takes the recorder out.
static std::string utf8(const std::wstring& w) {
    std::string s(WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), s.data(), (int)s.size(), nullptr, nullptr);
    return s;
}
// The anti-cheat client modules loaded by now, by name.
static std::vector<std::string> anti_cheat_loaded() {
    std::vector<std::string> found;
    for (auto m : {L"EasyAntiCheat_x64.dll", L"EasyAntiCheat_x86.dll", L"EasyAntiCheat_EOS.dll", L"BEClient_x64.dll", L"BEClient.dll", L"mhypbase.dll",
                   L"core_ets2mp.dll", L"core_atsmp.dll", L"denuvo-anti-cheat-runtime.dll"})
        if (GetModuleHandleW(m)) found.push_back(utf8(m));
    return found;
}
// The exe's path has a "Riot Games" folder (GameFiles.RiotGames): the Riot Client installs every Riot title under one.
static bool riot_games() {
    std::wstring exe = module_path(nullptr);
    if (exe.empty()) return true;
    for (auto& c : exe)
        if (c >= L'A' && c <= L'Z') c += L'a' - L'A';
    return exe.find(L"\\riot games\\") != std::wstring::npos;
}
static bool is_marker(const wchar_t* name, const std::vector<std::wstring>& markers) {
    size_t n = wcslen(name);
    for (auto& m : markers)
        if (m[0] == L'*' ? n >= m.size() - 1 && !_wcsicmp(name + n - (m.size() - 1), m.c_str() + 1) : !_wcsicmp(name, m.c_str())) return true;
    return false;
}
// False: an addition in markers= that isn't a plain name (empty, a path, a wildcard other than a leading '*').
static bool anti_cheat_markers(std::vector<std::wstring>& out) {
    out.assign(std::begin(kAntiCheatMarkers), std::end(kAntiCheatMarkers));
    wchar_t v[4096];
    DWORD n = GetPrivateProfileStringW(L"scskiller", L"markers", L"", v, 4096, config_path(admit_dir()).c_str());
    if (n >= 4094) return false;
    if (!n) return true;
    std::wstring s = v;
    for (size_t at = 0;;) {
        size_t bar = s.find(L'|', at);
        std::wstring m = s.substr(at, bar == std::wstring::npos ? std::wstring::npos : bar - at);
        if (m.empty() || m.find_first_of(L"\\/:?\"<>") != std::wstring::npos || m.find(L'*', 1) != std::wstring::npos || m == L"*") return false;
        out.push_back(m);
        if (bar == std::wstring::npos) return true;
        at = bar + 1;
    }
}
// The markers among dir's entries, by name (at most 100,000 read): all of them, or the first. {"?"}: more entries than that,
// or a listing that fails before it ends.
static std::vector<std::string> anti_cheat_in(const std::wstring& dir, const std::vector<std::wstring>& markers, bool all) {
    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileExW(long_path(dir + L"*").c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, FIND_FIRST_EX_LARGE_FETCH);
    if (h == INVALID_HANDLE_VALUE) return {"?"};
    std::vector<std::string> found;
    bool listed = true;
    for (size_t read = 0;;) {
        if (++read > 100000) { listed = false; break; }
        if (is_marker(fd.cFileName, markers)) {
            found.push_back(utf8(fd.cFileName));
            if (!all) break;
        }
        if (!FindNextFileW(h, &fd)) { listed = GetLastError() == ERROR_NO_MORE_FILES; break; }
    }
    FindClose(h);
    if (!listed) found.assign(1, "?");
    return found;
}
// While admission decides, ini_string reads this copy of scskiller.cfg's bytes (the ones it compares again at the end), so
// the values it checks and the signed lines it hands on come from one read: a file changed and put back meanwhile can't
// split them (admission.h's ini_value).
static thread_local const std::string* t_ini;

// scskiller.cfg's value of key, as written ("" when missing or longer than 1022).
static std::wstring ini_string(const wchar_t* key) {
    if (t_ini) {
        std::wstring v = ini_value(*t_ini, key);
        return v.size() < 1022 ? v : L"";
    }
    wchar_t v[1024];
    DWORD n = GetPrivateProfileStringW(L"scskiller", key, L"", v, 1024, config_path(admit_dir()).c_str());
    return n && n < 1022 ? std::wstring(v, n) : L"";
}
static bool ini_number(const wchar_t* key, uint64_t& out) {
    std::wstring v = ini_string(key);
    if (v.empty() || v.size() >= 30 || !iswdigit(v[0])) return false;
    wchar_t* end;
    errno = 0;
    out = wcstoull(v.c_str(), &end, 10);
    return !*end && !errno;
}
// exe_size= and exe_time= (FILETIME, UTC) are this process's exe as it is now; missing or malformed: false.
static bool exe_as_checked() {
    const std::wstring exe = module_path(nullptr);
    WIN32_FILE_ATTRIBUTE_DATA a;
    uint64_t size, time;
    return !exe.empty() && GetFileAttributesExW(exe.c_str(), GetFileExInfoStandard, &a) && ini_number(L"exe_size", size) && ini_number(L"exe_time", time)
           && size == ((uint64_t)a.nFileSizeHigh << 32 | a.nFileSizeLow) && time == ((uint64_t)a.ftLastWriteTime.dwHighDateTime << 32 | a.ftLastWriteTime.dwLowDateTime);
}
// The install root, with a trailing backslash; "" when root= is missing. root= is relative to here, this folder's final_dir
// (ASCII "..\..", which the ini's ANSI read keeps), or absolute when the root is on another drive.
static std::wstring install_root(const std::wstring& here) {
    std::wstring v = ini_string(L"root");
    if (v.empty()) return L"";
    std::wstring p = (v.size() > 1 && (v[1] == L':' || (v[0] == L'\\' && v[1] == L'\\'))) ? v : here + v;
    std::wstring full(32768, L'\0');
    DWORD m = GetFullPathNameW(p.c_str(), (DWORD)full.size(), full.data(), nullptr);
    if (!m || m >= full.size()) return L"";
    full.resize(m);
    return full.back() == L'\\' ? full : full + L'\\';
}
// The install root is here or a folder above it (both backslash-ended): the app keeps the exe inside the folder it checked.
static bool root_above(const std::wstring& here, const std::wstring& root) {
    return here.size() >= root.size() && !_wcsnicmp(here.c_str(), root.c_str(), root.size());
}
// here and each folder above it up to the install root (root_above). Empty when the root is more than 64 folders up: not
// all can be listed.
static std::vector<std::wstring> folders_to(const std::wstring& here, const std::wstring& root) {
    std::vector<std::wstring> dirs;
    for (std::wstring d = here; dirs.size() < 64;) {
        dirs.push_back(d);
        if (d.size() <= root.size()) return dirs;
        d.resize(d.find_last_of(L'\\', d.size() - 2) + 1);
    }
    return {};
}
// The Steam game folder holding here (steamapps\common\<name>\), as Steam made it, whatever root= names; "" outside one.
static std::wstring steam_game_folder(const std::wstring& here) {
    std::wstring lower = here;
    for (auto& c : lower) c = towlower(c);
    const size_t sc = lower.find(L"\\steamapps\\common\\"), end = sc == std::wstring::npos ? sc : here.find(L'\\', sc + wcslen(L"\\steamapps\\common\\"));
    return end == std::wstring::npos ? L"" : here.substr(0, end + 1);
}
static const char* const kWineNoLedger = "SCSKiller for Windows can't record a game under Wine, use SCSKiller for Linux";
// The recorder folder admission reads, to open: recorder_dir's, under Wine only the scskiller.ledger's Z:\ path as a
// \\?\unix\ path (the prefix's drive links and %LOCALAPPDATA% are the game's to change). "" with why.
static std::wstring rec_path(const char*& why) {
    why = "SCSKiller's recorder folder can't be resolved";
    if (admit_dir().empty()) return L"";
    std::wstring d;
    if (!under_wine()) d = recorder_dir(admit_dir());
    else if (!stamped_recorder_dir(admit_dir(), d)) return why = kWineNoLedger, L"";
    else if (!d.empty() && (d[0] | 0x20) != L'z') return why = "SCSKiller's recorder folder isn't on Wine's Z: drive", L"";
    else if (!d.empty()) d = L"\\\\?\\unix" + d.substr(2);
    if (!d.empty()) why = nullptr;
    return d;
}
// <recorder folder>\refused\<this exe's file_key>; "" when it can't be had. Under Wine without a ledger: the prefix's, where
// SCSKiller for Windows reads it.
static std::wstring refused_path() {
    const char* why;
    std::wstring dir = rec_path(why);
    if (dir.empty()) dir = recorder_dir(admit_dir());
    const std::wstring exe = module_path(nullptr);
    return exe.empty() || dir.empty() ? L"" : dir + L"\\refused\\" + file_key(exe);
}
// steam_root's last read, for the admitted run's log: a fixed buffer, the decision path never fails on it
struct VacNotes {
    wchar_t steam_used[MAX_PATH];
    const char* steam_from;
    bool inlined;               // the check ran on the game's thread
    ULONGLONG until;            // GetTickCount64: vac_of gives up then (kVacSlow), 0 for no limit
};
static VacNotes g_vac_notes;
static thread_local VacNotes* t_vac_notes;  // the check's own thread's, or a look's
static VacNotes& vac_notes() { return t_vac_notes ? *t_vac_notes : g_vac_notes; }
static std::vector<PathText>& g_vac_passed = *new std::vector<PathText>;  // the last check's libraries and folders that didn't answer
static const char kVacSlow[] = "VAC: Steam's files took too long to read";
static bool vac_late() { return vac_notes().until && GetTickCount64() >= vac_notes().until; }
// appinfo.vdf can have hundreds of thousands of entries: a buffer this big reads it whole, not 4 KB of each
static const size_t kVacBlock = 1 << 20;
static bool read_blocks(void* to, size_t n, FILE* f) {
    for (size_t at = 0; at < n;) {
        const size_t k = std::min(n - at, kVacBlock);
        if (vac_late() || fread((char*)to + at, 1, k, f) != k) return false;
        at += k;
    }
    return true;
}
// A pass-through writes nothing in the game folder: its reason goes to the app's recorder folder (refused_path, "unix_ms
// why"), where the app shows it on the game's page; an admitted run deletes it.
static void refused(const char* why) {
    const std::wstring file = refused_path();
    if (file.empty()) return;
    if (!why) return (void)DeleteFileW(file.c_str());
    // a PC the app never stamped a game on may have neither folder yet
    const std::wstring dir = file.substr(0, file.find_last_of(L'\\'));
    CreateDirectoryW(dir.substr(0, dir.find_last_of(L'\\')).c_str(), nullptr), CreateDirectoryW(dir.c_str(), nullptr);
    HANDLE h = CreateFileW(file.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return;
    char b[1024];
    int n = snprintf(b, sizeof b, "%lld %s", unix_ms(), why);
    DWORD w;
    WriteFile(h, b, (DWORD)std::clamp(n, 0, (int)sizeof b - 1), &w, nullptr);
    CloseHandle(h);
}
// out=1, signed (ScsKiller.OutLine): the app placed the recorder from an elevated process in a folder the game's own token
// can't write. Every file the recorder writes goes to <recorder folder>\out\<the exe folder's file_key>\ instead (the folder
// sig= binds: a collection's exes share it, an updated exe keeps it), where the app reads them (ScsKiller.InboxOf): never a
// folder the ini names. Under the recorder folder admission held, not one a ledger names after it. "" when it can't be made.
static const char* const kNoOutFolder = "SCSKiller's recorder folder can't hold this game's recordings";
static std::wstring g_rec_admitted;  // the recorder folder of the last verdict that admitted
[[maybe_unused]] static std::wstring out_folder() {
    const std::wstring rec = g_rec_admitted, here = admit_dir();
    if (rec.empty() || here.empty()) return L"";
    const std::wstring out = rec + L"\\out", dir = out + L"\\" + folder_file_key(here.substr(0, here.size() > 3 ? here.size() - 1 : here.size()));
    for (const std::wstring& d : {out, dir}) {
        CreateDirectoryW(d.c_str(), nullptr);
        const DWORD a = GetFileAttributesW(d.c_str());
        if (a == INVALID_FILE_ATTRIBUTES || (a & FILE_ATTRIBUTE_REPARSE_POINT) || !(a & FILE_ATTRIBUTE_DIRECTORY)) return L"";
    }
    return dir + L"\\";
}
// Valve Anti-Cheat (Games.Vac): VAC runs in Steam's client and bans for a foreign DLL in the game, and no file of the game
// says so. Decided here at each launch, from Steam's own files as they are now (the app may have been closed while Steam
// added VAC): an exe in a Steam library is the app whose appmanifest names its folder, and it records only when that app
// isn't one of Valve's VAC titles and appinfo.vdf has its info without the "Valve Anti-Cheat enabled" category (category_8).
// Anything that can't be read or found refuses. An exe outside every Steam library isn't Steam's: no VAC, unless a
// steam_appid.txt between it and the install root names a Steam app with VAC (Steamworks starts the game as that app). One
// naming an app Steam doesn't list (named_vac) records.
static std::string read_all(const std::wstring& path, size_t cap = 1 << 20) {
    std::string s;
    if (FILE* f = _wfsopen(path.c_str(), L"rb", _SH_DENYNO)) {
        char b[65536];
        for (size_t n; s.size() < cap && (n = fread(b, 1, sizeof b, f));) s.append(b, n);
        fclose(f);
    }
    return s;
}
// UTF-8 as Steam writes it; "" when it isn't valid UTF-8.
static std::wstring widen(const std::string& s) {
    const int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s.data(), (int)s.size(), nullptr, 0);
    std::wstring w(n, L'\0');
    if (n) MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s.data(), (int)s.size(), w.data(), n);
    return w;
}
static bool under(const std::wstring& path, std::wstring dir) {
    for (auto& c : dir) if (c == L'/') c = L'\\';
    while (!dir.empty() && dir.back() == L'\\') dir.pop_back();
    return path.size() > dir.size() + 1 && path[dir.size()] == L'\\' && !_wcsnicmp(path.c_str(), dir.c_str(), dir.size());
}
// A failed call's error, never ERROR_SUCCESS.
static DWORD last_error() {
    const DWORD e = GetLastError();
    return e ? e : ERROR_GEN_FAILURE;
}
// Windows' ENOENT (the file, or a folder on its way, isn't there), or a drive without its medium (an unplugged USB drive,
// an empty card reader): neither can hold the running exe.
static bool absent(DWORD e) { return e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND || e == ERROR_NOT_READY; }
// A drive or share that doesn't answer: nothing runs from there. Only asked for a library libraryfolders.vdf lists and for
// where a game folder leads, never for Steam's own folder (Games.SteamSource.Offline has the same list).
static bool offline(DWORD e) {
    switch (e) {
        case ERROR_NOT_READY: case ERROR_REM_NOT_LIST: case ERROR_BAD_NETPATH: case ERROR_DEV_NOT_EXIST: case ERROR_NETNAME_DELETED:
        case ERROR_BAD_NET_NAME: case ERROR_SEM_TIMEOUT: case ERROR_DEVICE_NOT_CONNECTED: case ERROR_CONNECTION_UNAVAIL:
        case ERROR_NO_NET_OR_BAD_PATH: case ERROR_NO_NETWORK: case ERROR_NETWORK_UNREACHABLE: case ERROR_HOST_UNREACHABLE:
        case 0x80310000:  // FVE_E_LOCKED_VOLUME
            return true;
    }
    return false;
}
static bool absolute(const std::wstring& p) {
    return (p.size() >= 3 && (p[0] | 0x20) >= L'a' && (p[0] | 0x20) <= L'z' && p[1] == L':' && p[2] == L'\\') || (p.size() > 2 && p[0] == L'\\' && p[1] == L'\\');
}
// Two names or paths alike as Windows compares them (any case).
static bool same_name(const std::wstring& a, const std::wstring& b) { return CompareStringOrdinal(a.c_str(), (int)a.size(), b.c_str(), (int)b.size(), TRUE) == CSTR_EQUAL; }
// A \\?\ or \\.\ path as its plain form (\\?\C:\x as C:\x, \\?\UNC\s\x as \\s\x), any other as it is.
static std::wstring plain_path(const std::wstring& p) {
    for (const wchar_t* pre : {L"\\\\?\\UNC\\", L"\\\\.\\UNC\\"})
        if (!_wcsnicmp(p.c_str(), pre, 8)) return L"\\\\" + p.substr(8);
    for (const wchar_t* pre : {L"\\\\?\\", L"\\\\.\\"})
        if (!p.compare(0, 4, pre) && p.size() >= 6 && p[5] == L':') return p.substr(4);
    return p;
}
// Backslashed, without a trailing one (a drive's root keeps it).
static std::wstring trimmed(std::wstring p) {
    for (auto& c : p) if (c == L'/') c = L'\\';
    while (p.size() > 3 && p.back() == L'\\') p.pop_back();
    return p.size() == 2 && p[1] == L':' ? p + L'\\' : p;
}
static std::wstring join(const std::wstring& dir, const wchar_t* name) { return dir + (dir.back() == L'\\' ? L"" : L"\\") + name; }
// "D:\" or "D:" as a library: only its steamapps is Steam's, other games lie beside it. Not under Wine, where a link's real
// path can stay unknown: there the whole drive counts.
static bool whole_drive(const std::wstring& p) { return !under_wine() && p.size() >= 2 && p[1] == L':' && (p.size() == 2 || (p.size() == 3 && p[2] == L'\\')); }
// An absolute path as text: GetFullPathNameW's ('/', "." and ".." folded, no link followed); "" when it can't be had.
static std::wstring full_path(const std::wstring& p) {
    std::wstring full(p.empty() ? 0 : MAX_PATH, L'\0');
    for (int tries = 0; tries < 2 && !p.empty(); ++tries) {
        const DWORD m = GetFullPathNameW(p.c_str(), (DWORD)full.size(), full.data(), nullptr);
        if (!m || m > 32768) break;
        if (m < full.size()) return full.resize(m), full;
        full.resize(m);
    }
    return L"";
}
// path is dir or in it as text (plain_path, full_path, any case): a folder that isn't there can't be checked another way.
// A dir that can't be made absolute holds every path.
static bool holds_text(const std::wstring& dir, const std::wstring& path) {
    if (path.empty()) return false;
    // Wine's GetFullPathNameW opens a \\?\unix path, with a lock held that every thread and the exit need
    const bool linux_dir = !dir.rfind(L"\\\\?\\unix\\", 0);
    if (linux_dir != !path.rfind(L"\\\\?\\unix\\", 0)) return false;
    if (linux_dir && (dir + L"\\").find(L"\\..\\") != std::wstring::npos) return true;
    std::wstring d = linux_dir ? dir : full_path(plain_path(dir)), p = linux_dir ? path : full_path(plain_path(path));
    if (d.empty() || p.empty()) return true;
    if (d.back() != L'\\') d += L'\\';
    if (p.back() != L'\\') p += L'\\';
    return p.size() >= d.size() && same_name(p.substr(0, d.size()), d);
}
// A path's final path (final_dir's, without its trailing backslash but a drive's) in r: ERROR_SUCCESS, else why not.
static DWORD real_of(const std::wstring& path, std::wstring& r) {
    r.clear();
    HANDLE f = CreateFileW(long_path(path).c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (f == INVALID_HANDLE_VALUE) return last_error();
    std::wstring final(MAX_PATH, L'\0');
    DWORD err = ERROR_FILENAME_EXCED_RANGE;
    for (int tries = 0; tries < 2; ++tries) {
        const DWORD m = GetFinalPathNameByHandleW(f, final.data(), (DWORD)final.size(), 0);
        if (!m) { err = last_error(); break; }
        if (m > 32768) break;
        if (m < final.size()) { final.resize(m), err = ERROR_SUCCESS; break; }
        final.resize(m);
    }
    if (err && under_wine() && !(final = wine_final_path(f, path)).empty()) err = ERROR_SUCCESS;
    CloseHandle(f);
    if (err) return err;
    r = trimmed(final.rfind(L"\\\\?\\UNC\\", 0) == 0 ? L"\\\\" + final.substr(8) : final.rfind(L"\\\\?\\", 0) == 0 ? final.substr(4) : final);
    return ERROR_SUCCESS;
}
// A folder's identity, to tell two library paths apart: its volume serial and file id, and its final path (two volumes of
// one serial, as a cloned disk, can repeat an id). "" when either can't be had, and under Wine, whose id is an inode
// without its device.
static std::wstring folder_key(const std::wstring& path, DWORD& err) {
    err = ERROR_SUCCESS;  // the open's
    if (under_wine()) return L"";
    HANDLE f = CreateFileW(long_path(path).c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (f == INVALID_HANDLE_VALUE) return err = last_error(), L"";
    FILE_ID_INFO id;
    const bool ok = GetFileInformationByHandleEx(f, FileIdInfo, &id, sizeof id);
    CloseHandle(f);
    std::wstring r;
    return ok && !real_of(path, r) ? id_key(id, false) + L"|" + r : L"";
}
// A file's bytes, read whole: ERROR_SUCCESS, else why not (the open's or a read's error, a file that isn't one on disk,
// more than cap bytes).
static DWORD read_whole(const std::wstring& path, std::string& s, size_t cap = 1 << 20) {
    s.clear();
    HANDLE h = CreateFileW(long_path(path).c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return last_error();
    DWORD err = GetFileType(h) == FILE_TYPE_DISK ? ERROR_SUCCESS : ERROR_BAD_FILE_TYPE;
    char b[65536];
    for (DWORD n; !err;) {
        if (!ReadFile(h, b, sizeof b, &n, nullptr)) err = last_error();
        else if (!n) break;
        else if (s.size() + n > cap) err = ERROR_FILE_TOO_LARGE;
        else s.append(b, n);
    }
    CloseHandle(h);
    return err;
}
// The user owns the open folder and its DACL lets no one else but SYSTEM write (under Wine: its Unix owner and other users' bits).
static bool users_own(HANDLE folder) {
    HANDLE token;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return false;
    alignas(TOKEN_USER) BYTE user[sizeof(TOKEN_USER) + SECURITY_MAX_SID_SIZE];
    DWORD n;
    const bool got = GetTokenInformation(token, TokenUser, user, sizeof user, &n);
    CloseHandle(token);
    PSID owner = nullptr;
    PACL dacl = nullptr;
    PSECURITY_DESCRIPTOR sd = nullptr;
    if (!got || GetSecurityInfo(folder, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, &owner, nullptr, &dacl, nullptr, &sd)) return false;
    const PSID me = reinterpret_cast<TOKEN_USER*>(user)->User.Sid;
    constexpr ACCESS_MASK write = FILE_ADD_FILE | FILE_ADD_SUBDIRECTORY | FILE_DELETE_CHILD | DELETE | WRITE_DAC | WRITE_OWNER | GENERIC_WRITE | GENERIC_ALL;
    bool mine = owner && dacl && EqualSid(owner, me);   // a null DACL lets everyone in
    for (DWORD i = 0; mine && i < dacl->AceCount; ++i) {
        void* p;
        if (!GetAce(dacl, i, &p)) {
            mine = false;
            break;
        }
        const auto* ace = static_cast<ACCESS_ALLOWED_ACE*>(p);
        if (ace->Header.AceFlags & INHERIT_ONLY_ACE || ace->Header.AceType == ACCESS_DENIED_ACE_TYPE) continue;
        const PSID sid = (PSID)&ace->SidStart;
        // an object or callback ACE isn't read here
        mine = ace->Header.AceType == ACCESS_ALLOWED_ACE_TYPE && (!(ace->Mask & write) || EqualSid(sid, me) || IsWellKnownSid(sid, WinLocalSystemSid));
    }
    LocalFree(sd);
    return mine;
}
// /proc/<pid>/<what> read whole through Wine's DOS name for it.
static DWORD proc_read(uint64_t pid, const char* what, std::string& s, size_t cap) {
    using DosName = WCHAR*(CDECL*)(LPCSTR);
    const auto dos = reinterpret_cast<DosName>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "wine_get_dos_file_name"));
    char unix_name[64];
    snprintf(unix_name, sizeof unix_name, "/proc/%llu/%s", (unsigned long long)pid, what);
    WCHAR* name = dos ? dos(unix_name) : nullptr;
    if (!name) return ERROR_PATH_NOT_FOUND;
    const std::wstring path = name;
    HeapFree(GetProcessHeap(), 0, name);
    return read_whole(path, s, cap);
}
// Under Wine pid= and pid_time= are the Linux process's (Core reads /proc), and /proc/self is the wineserver's, which opens
// every file: a file only this process maps, under a random name, shows in /proc/<pid>/maps. nullptr: bound, else why not.
static const char* wine_bound(uint64_t pid, uint64_t at) {
    struct Held {
        HANDLE folder = INVALID_HANDLE_VALUE, file = INVALID_HANDLE_VALUE, map = nullptr;
        const void* view = nullptr;
        ~Held() {
            if (view) UnmapViewOfFile(view);
            if (map) CloseHandle(map);
            if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
            if (folder != INVALID_HANDLE_VALUE) CloseHandle(folder);
        }
    } h;
    const char* const unchecked = "the binding couldn't be checked";
    std::wstring dir(MAX_PATH + 1, L'\0');
    const DWORD n = GetTempPathW(MAX_PATH + 1, dir.data());
    if (!n || n > MAX_PATH) return unchecked;
    dir.resize(n);
    h.folder = CreateFileW(long_path(dir).c_str(), READ_CONTROL | FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    BY_HANDLE_FILE_INFORMATION info;
    if (h.folder == INVALID_HANDLE_VALUE || !GetFileInformationByHandle(h.folder, &info) || !(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) return unchecked;
    if (!users_own(h.folder)) return "the temp folder isn't the user's own";
    UCHAR r[16];
    if (BCryptGenRandom(nullptr, r, sizeof r, BCRYPT_USE_SYSTEM_PREFERRED_RNG)) return unchecked;
    std::wstring name = L"scskiller-bind-";
    for (UCHAR c : r) name += L"0123456789abcdef"[c >> 4], name += L"0123456789abcdef"[c & 15];
    name += L".tmp";
    // made new in the folder the handle holds, whatever its path names by now (CREATE_NEW: FILE_CREATE)
    const auto create = reinterpret_cast<decltype(&NtCreateFile)>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtCreateFile"));
    UNICODE_STRING relative{USHORT(name.size() * sizeof(WCHAR)), USHORT(name.size() * sizeof(WCHAR)), name.data()};
    OBJECT_ATTRIBUTES oa;
    InitializeObjectAttributes(&oa, &relative, OBJ_CASE_INSENSITIVE, h.folder, nullptr);
    IO_STATUS_BLOCK io;
    HANDLE file = INVALID_HANDLE_VALUE;
    if (!create || create(&file, GENERIC_READ | GENERIC_WRITE | DELETE | SYNCHRONIZE, &oa, &io, nullptr, FILE_ATTRIBUTE_TEMPORARY, 0, FILE_CREATE,
                          FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT | FILE_DELETE_ON_CLOSE, nullptr, 0) < 0)
        return unchecked;
    h.file = file;
    DWORD wrote = 0;
    if (!WriteFile(h.file, "s", 1, &wrote, nullptr) || wrote != 1) return unchecked;
    h.map = CreateFileMappingW(h.file, nullptr, PAGE_READONLY, 0, 0, nullptr);
    h.view = h.map ? MapViewOfFile(h.map, FILE_MAP_READ, 0, 0, 0) : nullptr;
    std::string maps, stat;
    if (!h.view || proc_read(pid, "maps", maps, 64 << 20)) return unchecked;
    // a line ends in the path of the file it maps
    const std::string tail = "/" + utf8(name);
    int lines = 0;
    for (size_t from = 0, end; from < maps.size(); from = end + 1) {
        if ((end = maps.find('\n', from)) == std::string::npos) end = maps.size();
        lines += end - from > tail.size() && !maps.compare(end - tail.size(), tail.size(), tail);
    }
    if (lines != 1) return lines ? unchecked : "bound to another process";
    if (proc_read(pid, "stat", stat, 4096)) return unchecked;
    const size_t close = stat.rfind(')');
    if (close == std::string::npos) return unchecked;
    // after "pid (name)": state is field 3, starttime field 22, and more fields follow it
    size_t p = close + 1;
    for (int field = 3; field < 22 && p != std::string::npos; ++field) p = stat.find(' ', p + 1);
    const size_t end = p == std::string::npos ? p : stat.find(' ', p + 1);
    if (end == std::string::npos || end == p + 1 || end - p - 1 > 20) return unchecked;
    for (size_t i = p + 1; i < end; ++i)
        if (stat[i] < '0' || stat[i] > '9') return unchecked;
    char* stop;
    errno = 0;
    const uint64_t start = strtoull(stat.c_str() + p + 1, &stop, 10);
    if (errno || stop != stat.c_str() + end) return unchecked;
    return start == at ? nullptr : "bound to another process";
}
// pid= and pid_time= name this process: nullptr, else why not.
static const char* bound_here() {
    uint64_t pid, at;
    if (!ini_number(L"pid", pid) || !ini_number(L"pid_time", at)) return kBoundElsewhere;
    if (under_wine()) return wine_bound(pid, at);
    FILETIME created, x1, x2, x3;
    return pid == GetCurrentProcessId() && GetProcessTimes(GetCurrentProcess(), &created, &x1, &x2, &x3)
                   && at == ((uint64_t)created.dwHighDateTime << 32 | created.dwLowDateTime)
               ? nullptr
               : kBoundElsewhere;
}
// A folder's (trailing backslash) entry names but . and .. (at most 100,000): ERROR_SUCCESS, else why it can't be listed
// whole.
// marks: for each name, whether it's a link or another reparse point.
static DWORD list_names(const std::wstring& dir, std::vector<std::wstring>& names, const wchar_t* mask = L"*", std::vector<bool>* marks = nullptr) {
    names.clear();
    if (marks) marks->clear();
    WIN32_FIND_DATAW fd;
    HANDLE f = FindFirstFileExW(long_path(dir + mask).c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, FIND_FIRST_EX_LARGE_FETCH);
    if (f == INVALID_HANDLE_VALUE) return last_error();
    DWORD err = ERROR_SUCCESS;
    for (;;) {
        if (names.size() >= 100000) { err = ERROR_BUFFER_OVERFLOW; break; }
        if (wcscmp(fd.cFileName, L".") && wcscmp(fd.cFileName, L"..")) {
            names.push_back(fd.cFileName);
            if (marks) marks->push_back(fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT);
        }
        if (!FindNextFileW(f, &fd)) {
            const DWORD e = GetLastError();
            err = e == ERROR_NO_MORE_FILES ? ERROR_SUCCESS : e ? e : ERROR_GEN_FAILURE;
            break;
        }
    }
    FindClose(f);
    return err;
}
// The exe's path as its command line names it (argv[0], made absolute as text); "" without one. The caller sets it.
static std::wstring command_path() {
    int n = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &n);
    const std::wstring a = argv && n > 0 && argv[0] ? argv[0] : L"";
    if (argv) LocalFree(argv);
    return a.empty() ? L"" : full_path(a);
}
// Steam's appinfo.vdf (Games.SteamSource.AppInfoPath). Under Wine (Proton) it is the one of the Steam that started the game
// (STEAM_COMPAT_CLIENT_INSTALL_PATH, through Wine's drives), even when a Steam in the prefix has its own, which can be stale.
// Never the game's library: it can be an abandoned Steam's folder. The variable empty: the registry's Steam's, which
// Proton's stand-in doesn't have. "" when the variable has no Windows path: nothing reads, VAC.
static std::wstring appinfo_path(const std::wstring& steam) {
    const std::wstring own = steam + L"\\appcache\\appinfo.vdf";
    const bool wine = under_wine();  // Vendors.Wine.Running
    // tests: Wine without its drives (the client path as it is), only in a process exporting SCSKiller_WarmHost (selftest)
#ifdef SCSK_TEST_HOOKS
    const bool test = !wine && GetProcAddress(GetModuleHandleW(nullptr), "SCSKiller_WarmHost") && GetEnvironmentVariableW(L"SCSKILLER_TEST_WINE", nullptr, 0);
#else
    constexpr bool test = false;
#endif
    const DWORD n = wine || test ? GetEnvironmentVariableW(L"STEAM_COMPAT_CLIENT_INSTALL_PATH", nullptr, 0) : 0;
    if (n <= 1) return own;
    std::wstring v(n, L'\0'), r;
    const DWORD got = GetEnvironmentVariableW(L"STEAM_COMPAT_CLIENT_INSTALL_PATH", v.data(), n);
    if (!got || got >= n) return L"";  // changed in between
    v.resize(got);
    auto dos = (wchar_t* (*)(const char*))GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "wine_get_dos_file_name");
    if (test) r = v;
    else if (wchar_t* d = dos ? dos(utf8(v).c_str()) : nullptr) r = d, HeapFree(GetProcessHeap(), 0, d);
    while (!r.empty() && r.back() == L'\\') r.pop_back();  // a drive's root: "S:\"
    return r.empty() ? L"" : r + L"\\appcache\\appinfo.vdf";
}

// Steam's folder in Games.SteamSource.Root's order: SteamPath, HKLM's InstallPath, the default folder, the first holding
// steam.exe (SteamPath can name a game's bundled Steam folder). Backslashed. None does: SteamPath as it is ("" unset), never
// the default: a default without Steam can hold a stale appinfo.vdf, and dropping SteamPath drops the libraries it lists.
// from: which one it is, or why none.
static std::wstring steam_pick(std::wstring path, std::wstring install, const char** from = nullptr, std::wstring guess = L"C:\\Program Files (x86)\\Steam") {
    static const char* const kFrom[] = {"SteamPath", "InstallPath", "the default folder"};
    int i = 0;
    for (std::wstring* p : {&path, &install, &guess}) {
        for (auto& c : *p) if (c == L'/') c = L'\\';
        const DWORD a = p->empty() ? INVALID_FILE_ATTRIBUTES : GetFileAttributesW(join(*p, L"steam.exe").c_str());
        if (a != INVALID_FILE_ATTRIBUTES && !(a & FILE_ATTRIBUTE_DIRECTORY)) {
            if (from) *from = kFrom[i];
            return *p;
        }
        ++i;
    }
    if (from) *from = path.empty() ? "no SteamPath, no folder holds steam.exe" : "SteamPath, no folder holds steam.exe";
    return path;
}

// steam_root's last pick and where it came from, for the admitted run's log ("" with a source: unknown).

// Steam's folder, backslashed; false when it is unknown. ok: asked about each folder the registry names before any is touched,
// a no leaves them all alone (false).
static bool steam_root(std::wstring& steam, const std::function<bool(const std::wstring&)>& ok = {}) {
    wchar_t root[MAX_PATH], install[MAX_PATH];
    DWORD n = sizeof root, m = sizeof install;
#ifdef SCSK_TEST_HOOKS
    // tests: another Steam folder, only in a process exporting SCSKiller_WarmHost (selftest), never a game
    if (GetProcAddress(GetModuleHandleW(nullptr), "SCSKiller_WarmHost") && GetEnvironmentVariableW(L"SCSKILLER_TEST_STEAM_ROOT", root, MAX_PATH)) {
        steam = root;
        for (auto& c : steam) if (c == L'/') c = L'\\';
        if (ok && !ok(steam)) return false;
        wcsncpy_s(vac_notes().steam_used, steam.c_str(), _TRUNCATE), vac_notes().steam_from = "SCSKILLER_TEST_STEAM_ROOT";
        return true;
    }
#endif
    if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\Valve\\Steam", L"SteamPath", RRF_RT_REG_SZ, nullptr, root, &n) != ERROR_SUCCESS) root[0] = 0;
    if (RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Valve\\Steam", L"InstallPath", RRF_RT_REG_SZ | RRF_SUBKEY_WOW6432KEY, nullptr, install, &m) != ERROR_SUCCESS)
        install[0] = 0;
    if (ok && (root[0] && !ok(root) || install[0] && !ok(install))) return false;
    steam = steam_pick(root, install, &vac_notes().steam_from);
    wcsncpy_s(vac_notes().steam_used, steam.c_str(), _TRUNCATE);
    return !steam.empty();
}

// A file's last write time in whole seconds through a handle opened to read it (Games.SteamSource.WriteSeconds): a link
// gives its target's. ERROR_SUCCESS, else why it can't be had.
static DWORD write_seconds(const std::wstring& p, int64_t& t) {
    const HANDLE h = CreateFileW(p.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return GetLastError();
    FILETIME w;
    const DWORD e = GetFileTime(h, nullptr, nullptr, &w) ? ERROR_SUCCESS : GetLastError() ? GetLastError() : ERROR_GEN_FAILURE;
    CloseHandle(h);
    if (!e) t = filetime_seconds(w);
    return e;
}

// Proton makes a Steam folder in every prefix, with config, steamapps and its libraryfolders.vdf: started without the PC's
// Steam (umu), only what a Steam leaves once signed in, or a game, says that one is installed there. root ends in a backslash;
// one that can't be asked counts as there.
static bool proton_made(const std::wstring& root) {
    if (!under_wine() || GetEnvironmentVariableW(L"STEAM_COMPAT_CLIENT_INSTALL_PATH", nullptr, 0) > 1) return false;
    for (const wchar_t* e : {L"userdata", L"config\\config.vdf", L"config\\loginusers.vdf", L"config\\libraryfolders.vdf", L"appcache\\appinfo.vdf"})
        if (GetFileAttributesW(long_path(root + e).c_str()) != INVALID_FILE_ATTRIBUTES || !absent(GetLastError())) return false;
    std::vector<std::wstring> manifests;
    return list_names(root + L"steamapps\\", manifests, L"appmanifest_*.acf") == ERROR_FILE_NOT_FOUND;
}

// The Steam app's VAC: a Valve VAC title, or appinfo.vdf's info about it marks VAC or can't be had (steam "": Steam's
// folder is unknown). nullptr: no VAC.
static const char* vac_of(uint32_t app, const std::wstring& steam) {
    if (std::find(std::begin(kValveVac), std::end(kValveVac), app) != std::end(kValveVac)) return "VAC (a Valve game)";
    // appinfo.vdf: u32 magic (v28 0x07564428, v29 0x07564429), u32 universe, [v29: i64 offset of the key string table],
    // then entries {u32 app, u32 size, u32 info state (2: Steam has the info), 56 more bytes, binary KeyValues} until app 0
    const std::wstring path = appinfo_path(steam);
    // under Wine the Steam that started the game names it without a Windows Steam
    if (steam.empty() && path == L"\\appcache\\appinfo.vdf") return kVacNoSteam;
    std::string entry;
    std::vector<std::string> names;
    uint32_t state = 0;
    ShardSet set;
    const std::wstring shards = path.empty() ? L"" : path.substr(0, path.size() - wcslen(L"appinfo.vdf")) + L"appinfo\\appinfo_";
    const char* sharded = path.empty() ? kNoShards : shard_find(app, [&](int i) {
        wchar_t n[16];
        swprintf(n, 16, L"%02x.vdf", i);
        if (vac_late()) return errno = EIO, (FILE*)nullptr;
        return _wfsopen(long_path(shards + n).c_str(), L"rb", _SH_DENYNO);
    }, entry, names, state, set);
    // the shards' folder there without a shard: an incomplete set
    if (sharded == kNoShards && !path.empty() && (GetFileAttributesW(long_path(shards.substr(0, shards.size() - wcslen(L"\\appinfo_"))).c_str()) != INVALID_FILE_ATTRIBUTES || !absent(GetLastError())))
        sharded = kNoShardLists;
    // the source Steam wrote last decides (Games.SteamSource.LegacyNewer): an appinfo.vdf written in a later second than
    // every shard is read alone, unreadable or not; an incomplete or damaged set refuses the apps it can't clear, and every
    // app beside an appinfo.vdf later than the shards it has
    const auto time = [&](int i, int64_t& t) {
        wchar_t n[16];
        swprintf(n, 16, L"%02x.vdf", i);
        return !vac_late() && !write_seconds(long_path(shards + n), t);
    };
    int64_t lt = 0;
    const DWORD le = sharded == kNoShards ? ERROR_SUCCESS : write_seconds(path, lt);
    // appinfo.vdf's time unknown but not absent: read it alone, so the shards can't decide
    const bool legacy = sharded != kNoShards && (le ? !absent(le) : lt > shards_newest(time));
    if (!sharded && set.why && !le && !shards_as_late(set, lt, time)) sharded = set.why;
    if (vac_late()) return kVacSlow;
    if (!legacy && sharded != kNoShards) return sharded ? sharded : vac_verdict(entry, 0, &names, state);
    FILE* f = path.empty() ? nullptr : _wfsopen(path.c_str(), L"rb", _SH_DENYNO);
    if (!f && sharded != kNoShards) return legacy ? "VAC: Steam's appinfo.vdf can't be read" : sharded;
    if (!f) {
        if (path.empty() || errno != ENOENT) return "VAC: Steam's appinfo.vdf can't be read";
        // the entry itself, a link not followed
        const auto gone = [](const std::wstring& p) { return GetFileAttributesW(long_path(p).c_str()) == INVALID_FILE_ATTRIBUTES && absent(GetLastError()); };
        const std::wstring root = path.substr(0, path.size() - wcslen(L"appcache\\appinfo.vdf"));
        return gone(root + L"steamapps") && gone(path) || proton_made(root) ? kVacNoAppinfo : kVacNoAppinfoInstalled;
    }
    setvbuf(f, nullptr, _IOFBF, kVacBlock);
    const int64_t flen = _filelengthi64(_fileno(f));
    const char* why = "VAC: Steam's appinfo.vdf can't be read";
    uint32_t hd[2] = {};
    int64_t table = 0;
    entry.clear(), names.clear();
    bool usable = fread(hd, 4, 2, f) == 2 && (hd[0] == 0x07564428 || (hd[0] == 0x07564429 && fread(&table, 8, 1, f) == 1 && table >= 16 && table < flen));
    const bool v29 = hd[0] == 0x07564429;
    if (!usable) why = "VAC: Steam's appinfo.vdf isn't understood";
    else if (v29) {  // the string table: u32 count, then NUL-terminated names; zeros wiped into it shift them, so the last must end the file
        uint32_t count = 0;
        std::string t;
        usable = !_fseeki64(f, table, SEEK_SET) && fread(&count, 4, 1, f) == 1 && flen - table <= (64 << 20) && count <= (1u << 24) && count <= flen - table - 4;
        if (usable) t.resize((size_t)(flen - table - 4)), usable = read_blocks(t.data(), t.size(), f);
        size_t p = 0;
        while (usable && names.size() < count) {
            const size_t z = t.find('\0', p);
            if (z == std::string::npos) usable = false;
            else names.push_back(t.substr(p, z - p)), p = z + 1;
        }
        usable = usable && p == t.size() && !_fseeki64(f, 16, SEEK_SET);
    }
    // walked past the app's entry, as a second one makes both unusable; damage after the first leaves it deciding
    const int64_t end = v29 ? table : flen;
    int found = 0;
    for (uint32_t a[2]; usable && !vac_late() && fread(a, 4, 1, f) == 1;) {
        // only a list whose app 0 ends it exactly says the app isn't in it
        if (!a[0]) { why = _ftelli64(f) == end ? kVacNotListed : "VAC: Steam's appinfo.vdf is damaged"; break; }
        if (fread(a + 1, 4, 1, f) != 1) break;
        if (a[1] < kAppInfoMinEntry || a[1] > end - _ftelli64(f)) { why = "VAC: Steam's appinfo.vdf is damaged"; break; }
        if (a[0] != app || found++ || a[1] > (16u << 20)) { if (_fseeki64(f, a[1], SEEK_CUR)) break; continue; }
        entry.resize(a[1]);
        if (!read_blocks(entry.data(), a[1], f)) { entry.clear(); break; }
    }
    fclose(f);
    if (vac_late()) return kVacSlow;
    if (!found) return why;
    if (found > 1 || entry.empty()) return "VAC: the game's entry in appinfo.vdf is damaged";
    memcpy(&state, entry.data(), 4);
    return vac_verdict(entry, 60, v29 ? &names : nullptr, state);
}

// A Steam app id as Steam writes one in steam_appid.txt: decimal, 1 to 2^32-1. 0: not one.
static uint32_t app_id(const std::string& s) {
    if (s.empty() || s.size() > 10 || s.find_first_not_of("0123456789") != std::string::npos) return 0;
    const unsigned long long v = strtoull(s.c_str(), nullptr, 10);
    return v > UINT32_MAX ? 0 : (uint32_t)v;
}

// The VAC of the app each steam_appid.txt in dirs names, by any case of its name: a case-sensitive folder can hold several.
// A folder that can't be listed, or a file that can't be read, refuses, and so does one whose leading digits are no app id. One without them names none.
// vac: an app's vac_of.
template <class VacOf> static const char* vac_named(const std::vector<std::wstring>& dirs, const VacOf& vac_app) {
    const char* vac = nullptr;
    for (auto& d : dirs) {
        std::vector<std::wstring> files;
        WIN32_FIND_DATAW fd;
        HANDLE f = FindFirstFileExW(long_path(d + L"*").c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, FIND_FIRST_EX_LARGE_FETCH);
        if (f == INVALID_HANDLE_VALUE) return "VAC: a folder can't be checked for steam_appid.txt";
        bool listed = true;
        for (size_t read = 0;;) {
            if (++read > 100000) { listed = false; break; }
            if (!_wcsicmp(fd.cFileName, L"steam_appid.txt")) files.push_back(d + fd.cFileName);
            if (!FindNextFileW(f, &fd)) { listed = GetLastError() == ERROR_NO_MORE_FILES; break; }
        }
        FindClose(f);
        if (!listed) return "VAC: a folder can't be checked for steam_appid.txt";
        for (auto& file : files) {
            HANDLE h = CreateFileW(long_path(file).c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
            if (h == INVALID_HANDLE_VALUE) return "VAC: a steam_appid.txt can't be read";
            LARGE_INTEGER size;
            std::string text;
            DWORD got = 0;
            bool ok = GetFileType(h) == FILE_TYPE_DISK && GetFileSizeEx(h, &size) && size.QuadPart <= 4096;
            if (ok) text.resize((size_t)size.QuadPart), ok = text.empty() || (ReadFile(h, text.data(), (DWORD)text.size(), &got, nullptr) && got == text.size());
            CloseHandle(h);
            if (!ok) return "VAC: a steam_appid.txt can't be read";
            if (!text.rfind("\xEF\xBB\xBF", 0)) text.erase(0, 3);
            // Steamworks takes the leading digits: a file without them names no app
            const size_t a = text.find_first_not_of(" \t\r\n\v\f+");
            const std::string digits = a == std::string::npos ? "" : text.substr(a, text.find_first_not_of("0123456789", a) - a);
            if (digits.empty()) continue;
            const uint32_t app = app_id(digits);
            if (!app) return "VAC: a steam_appid.txt is malformed";
            const char* why = named_vac(vac_app(app));
            if (why && !strncmp(why, "VAC:", 4)) return why;
            if (why) vac = why;
        }
    }
    return vac;
}

static const char* vac_named(const std::vector<std::wstring>& dirs) {
    return vac_named(dirs, [](uint32_t app) {
        std::wstring steam;
        return vac_of(app, steam_root(steam) ? steam : L"");
    });
}

// The digits of a rail_game_identify.json written plainly, {"game_id":N} or {"game_id":"N"} with JSON blanks around each
// token and an optional BOM: "" for anything else. Games.WeGameSource.PlainId reads it the same.
static std::string wegame_id(std::string t) {
    if (!t.rfind("\xEF\xBB\xBF", 0)) t.erase(0, 3);
    size_t i = 0;
    const auto blanks = [&] { while (i < t.size() && (t[i] == ' ' || t[i] == '\t' || t[i] == '\r' || t[i] == '\n')) ++i; };
    const auto take = [&](const char* s) {
        blanks();
        const size_t n = strlen(s);
        if (i + n > t.size() || t.compare(i, n, s)) return false;
        i += n;
        return true;
    };
    if (!take("{") || !take("\"game_id\"") || !take(":")) return "";
    blanks();
    const bool quoted = i < t.size() && t[i] == '"';
    if (quoted) ++i;
    const size_t start = i;
    while (i < t.size() && t[i] >= '0' && t[i] <= '9') ++i;
    const std::string id = t.substr(start, i - start);
    if (id.empty() || id.size() > 19 || id[0] == '0' || (quoted && (i >= t.size() || t[i++] != '"')) || !take("}")) return "";
    blanks();
    return i == t.size() ? id : "";
}

// The path is in a WeGame install folder in a Steam library: steamapps\common\<folder>\rail_apps\<name>(<id>), whose
// rail_files\rail_game_identify.json names that id plainly (wegame_id) and which holds WeGameLauncher\launcher.exe.
// Games.WeGameSource.InSteamLibrary decides it the same.
static bool wegame_folder(const std::wstring& path) {
    const std::wstring p = trimmed(plain_path(path));
    std::wstring lower = p;
    for (auto& c : lower) c = towlower(c);
    const std::wstring common = L"\\steamapps\\common\\";
    const size_t sc = lower.find(common);
    if (sc == std::wstring::npos) return false;
    std::wstring parts[3];
    size_t at = sc + common.size();
    for (auto& part : parts) {
        if (at >= p.size()) return false;
        const size_t cut = p.find(L'\\', at);
        part = p.substr(at, cut == std::wstring::npos ? std::wstring::npos : cut - at);
        if (part.empty()) return false;
        at = cut == std::wstring::npos ? p.size() : cut + 1;
    }
    if (!same_name(parts[1], L"rail_apps")) return false;
    const std::wstring& name = parts[2];
    const size_t open = name.rfind(L'(');
    if (open == std::wstring::npos || name.back() != L')') return false;
    std::string id;
    for (size_t k = open + 1; k + 1 < name.size(); ++k) {
        if (name[k] < L'0' || name[k] > L'9') return false;
        id += (char)name[k];
    }
    if (id.empty() || id.size() > 19 || id[0] == '0') return false;
    const std::wstring folder = p.substr(0, sc + common.size()) + parts[0] + L"\\" + parts[1] + L"\\" + name;
    const DWORD a = GetFileAttributesW(long_path(join(folder, L"WeGameLauncher\\launcher.exe")).c_str());
    if (a == INVALID_FILE_ATTRIBUTES || (a & FILE_ATTRIBUTE_DIRECTORY)) return false;
    std::string text;
    return !read_whole(join(folder, L"rail_files\\rail_game_identify.json"), text, 4096) && wegame_id(text) == id;
}
// The listed libraries that were offline and their error, for the whole process: a question to a dead share can take 21 s.
static std::mutex g_dead_mx;
static std::vector<std::pair<std::wstring, DWORD>> g_dead;
static DWORD dead_library(const std::wstring& path) {
    std::lock_guard l(g_dead_mx);
    for (auto& d : g_dead) if (same_name(d.first, path)) return d.second;
    return ERROR_SUCCESS;
}
static void note_dead(const std::wstring& path, DWORD err) {
    if (!offline(err) || dead_library(path)) return;
    vac_at(utf8(path));  // a thread nobody waits for any more ends here
    std::lock_guard l(g_dead_mx);
    g_dead.emplace_back(path, err);
}

// A Linux path as Wine opens it without a drive (\\?\unix, case kept, a trailing dot too); "" when it can't be written so.
static std::wstring unix_path(const std::wstring& p) {
    if (p.empty() || p[0] != L'/' || p.find(L'\\') != std::wstring::npos) return L"";
    std::wstring r = L"\\\\?\\unix" + p;
    for (auto& c : r) if (c == L'/') c = L'\\';
    while (r.size() > wcslen(L"\\\\?\\unix\\") && r.back() == L'\\') r.pop_back();
    return r;
}
// A path for a message: unix_path's form as Linux names it.
static std::string unix_shown(const std::wstring& p) {
    if (p.rfind(L"\\\\?\\unix\\", 0)) return utf8(p);
    std::string r = utf8(p.substr(wcslen(L"\\\\?\\unix")));
    std::replace(r.begin(), r.end(), '\\', '/');
    return r;
}
// unix_path of a path as Wine's drives name it; "" when it can't be had.
static std::wstring unix_name(const std::wstring& p) {
    if (!p.rfind(L"\\\\?\\unix\\", 0)) return p;
    const auto name = reinterpret_cast<char*(CDECL*)(LPCWSTR)>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "wine_get_unix_file_name"));
    char* u = name ? name(p.c_str()) : nullptr;
    const std::wstring r = u ? unix_path(widen(u)) : L"";
    if (u) HeapFree(GetProcessHeap(), 0, u);
    return r;
}
// The folder of the Steam that started the game under Proton, unix_path's form: in is false without one.
static std::wstring proton_steam(bool& in) {
    const DWORD n = under_wine() ? GetEnvironmentVariableW(L"STEAM_COMPAT_CLIENT_INSTALL_PATH", nullptr, 0) : 0;
    in = n > 1;
    if (!in) return L"";
    std::wstring v(n, L'\0');
    v.resize(GetEnvironmentVariableW(L"STEAM_COMPAT_CLIENT_INSTALL_PATH", v.data(), n));
    return v.size() < n ? unix_path(v) : L"";
}
// The folders above the exe on its real Linux path and on the paths it was started by (a link inside the game's folder).
// Wine 11's final path keeps a link's own name and its Linux name for it is the real one, Wine 10's the other way round, so
// real is the one through the other and a started path is walked as it is. A folder is one of them when it has its id (an
// inode without its device) and the exe is found through it too, by names as the disk has them: \\?\unix minds the case.
struct RealFolders {
    std::vector<std::pair<FILE_ID_INFO, std::wstring>> above;  // a folder, and the exe's path in it
    FILE_ID_INFO exe{};
    // false: the path can't be resolved, or is another file than the first one's
    bool add(std::wstring at) {
        const bool first = above.empty();
        const size_t root = !at.rfind(L"\\\\?\\unix\\", 0) ? wcslen(L"\\\\?\\unix") : at.size() > 3 && at[1] == L':' ? 2 : 0;
        FILE_ID_INFO id;
        if (!root || !open_id(at, id) || (!first && memcmp(&id.FileId, &exe.FileId, sizeof id.FileId))) return false;
        exe = id;
        std::wstring rest;
        for (size_t cut; (cut = at.rfind(L'\\')) != std::wstring::npos && cut >= root;) {
            WIN32_FIND_DATAW fd;
            const HANDLE f = root == 2 ? FindFirstFileW(at.c_str(), &fd) : INVALID_HANDLE_VALUE;
            if (root == 2 && f == INVALID_HANDLE_VALUE) return false;
            if (f != INVALID_HANDLE_VALUE) FindClose(f);
            rest = (root == 2 ? L"\\" + std::wstring(fd.cFileName) : at.substr(cut)) + rest;
            at.resize(cut);
            if (!open_id(cut == root ? at + L"\\" : at, id)) {
                if (root == 2) return false;
                continue;
            }
            above.emplace_back(id, rest);
        }
        return !above.empty();
    }
    // ERROR_SUCCESS with in set (not there: a no), else why it can't be told.
    DWORD has(const std::wstring& folder, bool& in) const {
        in = false;
        FILE_ID_INFO id, e;
        if (const DWORD err = id_of(folder, id)) return absent(err) ? ERROR_SUCCESS : err;
        for (auto& a : above) {
            if (memcmp(&id.FileId, &a.first.FileId, sizeof id.FileId)) continue;
            if (const DWORD err = id_of(folder + a.second, e)) {
                if (!absent(err)) return err;
            } else if (!memcmp(&e.FileId, &exe.FileId, sizeof e.FileId)) return in = true, ERROR_SUCCESS;
        }
        return ERROR_SUCCESS;
    }
    static DWORD id_of(const std::wstring& path, FILE_ID_INFO& id) {
        SetLastError(ERROR_SUCCESS);
        if (open_id(path, id)) return ERROR_SUCCESS;
        const DWORD err = GetLastError();
        return err ? err : ERROR_GEN_FAILURE;
    }
};
// A library's steamapps names. Of a Linux Steam's the manifests alone: Wine follows every link it lists, with a lock held
// that all of the game's listings need, and one there can lead to a drive that never answers.
static DWORD library_names(const std::wstring& dir, bool proton, std::vector<std::wstring>& names, std::vector<bool>* marks = nullptr) {
    const DWORD err = list_names(dir, names, proton ? L"appmanifest_*.acf" : L"*", marks);
    return proton && err == ERROR_FILE_NOT_FOUND && GetFileAttributesW(dir.c_str()) != INVALID_FILE_ATTRIBUTES ? ERROR_SUCCESS : err;
}
// A manifest's app and folder: nullptr, else why it can't be told, id as far as it reads.
struct Manifest {
    const char* bad = nullptr;
    uint32_t id = 0;
    std::wstring folder;
    Vdf app;
};
static const char* read_manifest(const std::wstring& path, uint32_t& id, std::wstring& folder, Vdf& app) {
    std::string text, a, d;
    id = 0, app = {};
    if (read_whole(path, text)) return "VAC: a Steam manifest can't be read";
    if (!vdf_root(text, "appstate", app)) return "VAC: a Steam manifest is malformed";
    id = vdf_one(app, "appid", a) ? app_id(a) : 0;
    folder = vdf_one(app, "installdir", d) ? widen(d) : L"";
    const bool one = id && !folder.empty() && folder != L"." && folder != L".." && folder.find_first_of(L"\\/:") == std::wstring::npos;
    return one ? nullptr : "VAC: a Steam manifest names no single folder and app";
}
static bool manifest_name(const std::wstring& n) { return n.size() >= 16 && same_name(n.substr(0, 12), L"appmanifest_") && same_name(n.substr(n.size() - 4), L".acf"); }
// What a path's drive surely is: 'l' a disk of this PC, 'n' a server's, 0 unsure. Asks no drive. \\?\Volume{...} is a disk.
static char drive_kind(const std::wstring& path, std::wstring* server = nullptr) {
    const std::wstring p = plain_path(path);
    std::wstring at;
    if (p.size() > 2 && p[0] == L'\\' && p[1] == L'\\') {
        if (p[2] == L'?' || p[2] == L'.') return 0;
        at = p.substr(2);
    } else {
        wchar_t to[1024];
        if (!absolute(p) || !QueryDosDeviceW(p.substr(0, 2).c_str(), to, 1024)) return 0;
        if (!_wcsnicmp(to, L"\\Device\\HarddiskVolume", 22)) {
            const UINT type = GetDriveTypeW(p.substr(0, 3).c_str());
            return type == DRIVE_FIXED || type == DRIVE_REMOVABLE ? 'l' : 0;
        }
        const size_t n = !_wcsnicmp(to, L"\\Device\\LanmanRedirector\\", 25) ? 25 : !_wcsnicmp(to, L"\\Device\\Mup\\", 12) ? 12 : 0;
        if (!n) return 0;
        for (at = to + n; !at.empty() && at[0] == L';';) {  // ;LanmanRedirector\;Z:<session>\server\share
            const size_t cut = at.find(L'\\');
            at = cut == std::wstring::npos ? L"" : at.substr(cut + 1);
        }
    }
    if (server) *server = at.substr(0, at.find(L'\\'));
    return 'n';
}
// Where a symbolic link leads by its own text, nothing there opened: "" for a relative one and for anything else.
static std::wstring link_target(const std::wstring& path) {
    HANDLE f = CreateFileW(long_path(path).c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                           FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (f == INVALID_HANDLE_VALUE) return L"";
    std::vector<WCHAR> b(MAXIMUM_REPARSE_DATA_BUFFER_SIZE / sizeof(WCHAR));  // REPARSE_DATA_BUFFER, its symbolic link's names from 20 on
    DWORD n = 0;
    const BOOL read = DeviceIoControl(f, FSCTL_GET_REPARSE_POINT, nullptr, 0, b.data(), MAXIMUM_REPARSE_DATA_BUFFER_SIZE, &n, nullptr);
    CloseHandle(f);
    ULONG tag = 0, flags = 0;
    if (!read || n < 20) return L"";
    memcpy(&tag, b.data(), 4), memcpy(&flags, &b[8], 4);
    const size_t at = 20 + b[4], len = b[5];
    if (tag != IO_REPARSE_TAG_SYMLINK || (flags & 1) || at % 2 || len % 2 || at + len > n) return L"";
    const std::wstring to(&b[at / 2], len / 2);
    if (!_wcsnicmp(to.c_str(), L"\\??\\UNC\\", 8)) return L"\\\\" + to.substr(8);
    return to.rfind(L"\\??\\", 0) == 0 ? to.substr(4) : to;
}
// The share or the drive a server's path is on, "" when it isn't surely a server's.
static std::wstring share_of(const std::wstring& path) {
    const std::wstring p = plain_path(path);
    if (p.empty() || drive_kind(p) != 'n') return L"";
    if (p[0] != L'\\') return p.substr(0, 3);
    const size_t name = p.find(L'\\', 2);
    return name == std::wstring::npos ? p : p.substr(0, p.find(L'\\', name + 1)) + L"\\";
}
// A server's name that is known to be this PC's, or none. Another name can be this PC's too.
static bool this_pc(const std::wstring& server) {
    const std::wstring first = server.substr(0, server.find(L'.'));
    if (first.empty() || first == L"127" || same_name(first, L"localhost") || same_name(first, L"0--1") || same_name(server, L"::1") || same_name(server, L"[::1]")) return true;
    for (COMPUTER_NAME_FORMAT f : {ComputerNameNetBIOS, ComputerNameDnsHostname}) {
        wchar_t name[256];
        DWORD n = 256;
        if (!GetComputerNameExW(f, name, &n) || same_name(first, name)) return true;
    }
    return false;
}
// Windows follows no symbolic link on another PC to a disk of this one (the default). Its own shares' it follows all the same.
static bool remote_links_off() {
#ifdef SCSK_TEST_HOOKS
    if (GetProcAddress(GetModuleHandleW(nullptr), "SCSKiller_WarmHost") && GetEnvironmentVariableW(L"SCSKILLER_TEST_REMOTE_LINKS", nullptr, 0)) return false;
#endif
    for (const wchar_t* key : {L"SYSTEM\\CurrentControlSet\\Control\\FileSystem", L"SOFTWARE\\Policies\\Microsoft\\Windows\\FileSystems\\NTFS"}) {
        DWORD v = 0, n = sizeof v;
        const LSTATUS e = RegGetValueW(HKEY_LOCAL_MACHINE, key, L"SymlinkRemoteToLocalEvaluation", RRF_RT_REG_DWORD, nullptr, &v, &n);
        if (e ? e != ERROR_FILE_NOT_FOUND : v != 0) return false;
    }
    return true;
}
// nullptr: records; else why not. Never throws. As admit_posix.h decides it: every library Steam lists and each of its
// manifests is read whole and parsed (admission.h's Vdf), else it refuses (one that reads as no single folder
// and app only a game its app may own: UnreadManifest).
// Under Proton Steam's folder is the Linux Steam's (proton_steam): the prefix only has a stand-in that lists no library.
// The exe is the app's whose installdir its steamapps\common folder names or whose game folder's final path holds it. A listed library without its steamapps or a
// game folder that isn't there (absent) is skipped when none of the exe's loader, final and command-line paths is in it,
// as text or through the final path of its nearest folder that is there, and so is Steam's folder without its steamapps
// (an uninstalled Steam, Proton's stand-in in the prefix). Library paths are taken in their plain form, and one with a
// folder name ending in a dot or a space refuses: Windows would read another folder for it. Of several apps, folder_owner's.
static const char* vac_now_unguarded() {
    const std::wstring exe = module_path(nullptr);
    if (exe.empty()) return "VAC: the game's path can't be read";  // a cut path could hide its steamapps\common folder
    std::wstring real;
    vac_at(utf8(exe));
    if (real_of(exe, real)) return "VAC: the game's path can't be resolved";
    const std::wstring named = command_path();
    const auto holds_exe = [&](const std::wstring& dir) { return holds_text(dir, exe) || holds_text(dir, real); };
    const auto holds = [&](const std::wstring& dir) { return holds_exe(dir) || holds_text(dir, named); };
    // path, absent: one of the exe's paths is in it all the same, as text or under the final path of its nearest folder that
    // is there (an 8.3 name or a link on the way). ERROR_SUCCESS with in set, else the error resolving that folder.
    const auto held = [&](std::wstring path, bool& in) -> DWORD {
        in = holds(path);
        std::wstring rest, r;
        for (int up = 0; !in && up < 64; ++up) {
            if (const DWORD e = real_of(path, r); !e) return in = holds(rest.empty() ? r : join(r, rest.c_str())), ERROR_SUCCESS;
            else if (!absent(e)) return e;
            const size_t cut = path.find_last_of(L'\\');
            const bool root = path.size() <= 3 || (path[0] == L'\\' && std::count(path.begin(), path.end(), L'\\') <= 3);
            if (root || cut == std::wstring::npos) break;
            rest = path.substr(cut + 1) + (rest.empty() ? L"" : L"\\" + rest);
            path = trimmed(path.substr(0, cut));
        }
        return ERROR_SUCCESS;
    };
    struct Lib {
        std::wstring path;
        bool listed;
        std::vector<std::wstring> folders;  // the steamapps\common folders the exe's paths name in it
        std::wstring key;                   // folder_key
        bool proton = false;                // the Linux Steam's, in unix_path's form
        bool once = false;                  // g_dead may answer for it: not Steam's own folder, nor the library a path of the exe names
    };
    std::vector<Lib> libs, common;
    // a game in a steamapps\common folder is Steam's wherever its library is: the library is the path itself
    for (const std::wstring& p : {exe, real}) {
        std::wstring lower = p;
        for (auto& c : lower) c = c == L'/' ? L'\\' : towlower(c);
        const size_t sc = lower.find(L"\\steamapps\\common\\");
        if (sc == std::wstring::npos) continue;
        const std::wstring rest = p.substr(sc + wcslen(L"\\steamapps\\common\\"));
        common.push_back({trimmed(plain_path(p.substr(0, sc))), false, {rest.substr(0, rest.find(L'\\'))}, {}});
    }
    std::wstring steam, there;
    bool in = false, proton = false;
    std::string text;
    Vdf top;
    const std::wstring client = proton_steam(proton);
    vac_at(proton ? unix_shown(client) : "Steam's folder");
    std::vector<Lib> linux_libs;
    if (proton) {
        if (client.empty()) return "VAC: Steam's folder can't be read";
        if (const DWORD err = read_whole(client + L"\\steamapps\\libraryfolders.vdf", text)) {
            std::vector<std::wstring> none;
            if (!absent(err) || !absent(list_names(client + L"\\steamapps\\", none))) return "VAC: Steam's libraryfolders.vdf can't be read";
        } else {
            if (!vdf_root(text, "libraryfolders", top)) return "VAC: Steam's libraryfolders.vdf is malformed";
            linux_libs.push_back({client, false, {}, {}, true});
            for (auto& e : top.kids) {
                std::string p = e.value;
                if (e.object ? !vdf_one(e, "path", p) || p.empty() : all_digits(e.key) && p.empty())
                    return "VAC: a library in Steam's libraryfolders.vdf has no single path";
                if (!e.object && !all_digits(e.key)) continue;
                const std::wstring w = unix_path(widen(p));
                if (w.empty()) return "VAC: a library in Steam's libraryfolders.vdf has no single path";
                if (std::none_of(linux_libs.begin(), linux_libs.end(), [&](const Lib& l) { return l.path == w; })) linux_libs.push_back({w, true, {}, {}, true});
            }
        }
        top = {};
    }
    RealFolders over;
    if (!linux_libs.empty()) {
        if (!over.add(unix_name(real)) || !over.add(exe)) return "VAC: the game's path can't be resolved";
        over.add(named);
    }
    std::vector<Lib> servers;  // not asked yet
    // the exe is on this PC's disks: a server is asked last, or not at all
    const bool here = !under_wine() && drive_kind(exe) == 'l' && drive_kind(real) == 'l' && (named.empty() || drive_kind(named) == 'l');
    if (!steam_root(steam) || (steam = trimmed(plain_path(steam))).empty()) {
        if (linux_libs.empty()) return !common.empty() ? "VAC: in a Steam game folder, and Steam's folder is unknown" : nullptr;
    } else if (odd_name(steam)) return "VAC: Steam's folder has a name ending in a dot or a space";
    else if (const DWORD err = read_whole(join(steam, L"steamapps\\libraryfolders.vdf"), text)) {
        if (!absent(err) || !absolute(steam) || !absent(real_of(join(steam, L"steamapps"), there))) return "VAC: Steam's libraryfolders.vdf can't be read";
        if (held(steam, in)) return "VAC: Steam's folder can't be resolved";
        // an uninstalled Steam's registry entry, Proton's stand-in or a game's bundled Steam folder (platform\steam): no
        // library, a game in it is no Steam game's
    } else {
        if (!vdf_root(text, "libraryfolders", top)) return "VAC: Steam's libraryfolders.vdf is malformed";
        libs.push_back({steam, false, {}, {}});
        std::vector<Lib> listed;
        for (auto& e : top.kids) {
            std::string p = e.value;
            if (e.object ? !vdf_one(e, "path", p) || p.empty() : all_digits(e.key) && p.empty())
                return "VAC: a library in Steam's libraryfolders.vdf has no single path";
            if (!e.object && !all_digits(e.key)) continue;
            const std::wstring w = trimmed(plain_path(widen(p)));
            if (w.empty()) return "VAC: a library in Steam's libraryfolders.vdf has no single path";
            if (odd_name(w)) return "VAC: a Steam library's path has a name ending in a dot or a space";
            const bool own = same_name(w, steam) || std::any_of(common.begin(), common.end(), [&](const Lib& c) { return same_name(c.path, w); });
            listed.push_back({w, true, {}, {}, false, absolute(w) && !own});
        }
        for (auto& l : listed)
            if (here && l.once && drive_kind(l.path) == 'n' && !holds(l.path)) servers.push_back(l);
            else libs.push_back(l);
    }
    for (auto& l : common) {
        const std::wstring p = linux_libs.empty() ? L"" : unix_name(l.path);
        if (p.empty()) {
            libs.push_back(l);
            continue;
        }
        const auto o = std::find_if(linux_libs.begin(), linux_libs.end(), [&](const Lib& x) { return x.path == p; });
        if (o == linux_libs.end()) linux_libs.push_back({p, false, l.folders, {}, true});
        else o->folders.insert(o->folders.end(), l.folders.begin(), l.folders.end());
    }
    libs.insert(libs.end(), linux_libs.begin(), linux_libs.end());
    std::vector<std::wstring> passed;  // places that didn't answer
    // what the asking read, by path: a slow drive with many games is read once, side by side
    struct Answers {
        std::map<std::wstring, Manifest> manifests;
        std::map<std::wstring, std::pair<DWORD, std::wstring>> real;  // real_of
        std::map<std::wstring, std::pair<DWORD, bool>> has;           // RealFolders::has
        std::map<std::wstring, std::wstring> target;                  // link_target
    };
    Answers got;
    const auto real_at = [&](const std::wstring& path, std::wstring& r) -> DWORD {
        const auto k = got.real.find(path);
        return k == got.real.end() ? real_of(path, r) : (r = k->second.second, k->second.first);
    };
    const auto has_at = [&](const std::wstring& path, bool& yes) -> DWORD {
        const auto k = got.has.find(path);
        return k == got.has.end() ? over.has(path, yes) : (yes = k->second.second, k->second.first);
    };
    const auto target_at = [&](const std::wstring& path) {
        const auto k = got.target.find(path);
        return k == got.target.end() ? link_target(path) : k->second;
    };
    // asks these libraries' places side by side, the exe's folder with the first ones, and the shares that linked games' folders
    // lead to (share, folder), each once: nullptr, else why nothing is known. The first ones' own links to a server aren't asked
    const auto ask = [&](const std::vector<Lib>& those, const std::vector<std::pair<std::wstring, std::wstring>>& linked, bool first) -> const char* {
        if (!t_vac) return nullptr;
        // the exe's paths, and their folders' names: a silent place one of them names may be the game's own
        std::vector<std::wstring> paths, parts;
        for (const auto& p : {exe, real, named})
            for (const std::wstring& q : {p, linux_libs.empty() ? L"" : unix_name(p)}) {
                if (q.empty()) continue;
                paths.push_back(q);
                for (size_t i = 0, end; i < q.size(); i = end + 1) end = std::min(q.find(L'\\', i), q.size()), parts.push_back(q.substr(i, end - i));
            }
        const auto names_game = [paths](const std::wstring& dir) { return std::any_of(paths.begin(), paths.end(), [&](const std::wstring& p) { return holds_text(dir, p); }); };
        const auto named_so = [names_game, parts](const std::wstring& at, const std::wstring& n) { return names_game(at + n) || std::any_of(parts.begin(), parts.end(), [&](const std::wstring& x) { return same_name(x, n); }); };
        const auto places = std::make_shared<Places>();
        if (first) places->add(exe, true, [exe](Places&) {
            std::vector<std::wstring> in_it;
            std::wstring r;
            list_names(exe.substr(0, exe.rfind(L'\\') + 1), in_it), real_of(exe, r);
        });
        const auto above = std::make_shared<const RealFolders>(over);
        struct Kept {
            std::mutex mx;
            Answers all;
        };
        const auto kept = std::make_shared<Kept>();
        const bool links = !remote_links_off();
        // surely a server's, and it may lead to this PC's disks: a share of this PC, or Windows follows its links to them
        const auto leads = [links](const std::wstring& path) {
            std::wstring server;
            return drive_kind(path, &server) == 'n' && (links || this_pc(server));
        };
        const auto slow = [] {
#ifdef SCSK_TEST_HOOKS
            if (wchar_t ms[16]; GetProcAddress(GetModuleHandleW(nullptr), "SCSKiller_WarmHost") && GetEnvironmentVariableW(L"SCSKILLER_TEST_SLOW_LIBRARY", ms, 16)) Sleep(_wtoi(ms));
#endif
        };
        for (size_t i = 0; i < linked.size(); ++i) {
            const std::wstring& share = linked[i].first;
            if (std::any_of(linked.begin(), linked.begin() + i, [&](const auto& l) { return same_name(l.first, share); })) continue;
            std::wstring server;
            bool own = links || drive_kind(share, &server) != 'n' || this_pc(server);
            std::vector<std::pair<std::wstring, bool>> folders;
            for (auto& l : linked)
                if (same_name(l.first, share)) {
                    const size_t cut = l.second.rfind(L'\\') + 1;
                    folders.emplace_back(l.second, named_so(l.second.substr(0, cut), l.second.substr(cut)));
                    own = own || folders.back().second;
                }
            places->add(share, own, [=](Places& p) {
                slow();
                FILE_ID_INFO id;
                SetLastError(ERROR_SUCCESS);
                if (!open_id(share, id) && offline(GetLastError())) return own ? void() : p.pass(share);
                // under a name of its own, as in game() below
                for (auto& d : folders) p.add(d.first + L"\\", own || d.second, [kept, path = d.first](Places&) {
                    std::wstring r;
                    const DWORD err = real_of(path, r);
                    std::lock_guard l(kept->mx);
                    kept->all.real[path] = {err, r};
                });
            });
        }
        for (auto& lib : those) {
            const std::wstring dir = join(lib.path, L"steamapps\\"), at = dir + L"common\\";
            const bool back = !lib.proton && (leads(lib.path) || !first && drive_kind(lib.path) != 'n');
            const bool own = !lib.listed || !lib.folders.empty() || names_game(lib.path) || back, proton = lib.proton, disk = first && here && drive_kind(lib.path) == 'l';
            const auto entry = [kept, above, proton](const std::wstring& path) {
                bool in = false;
                std::wstring r;
                const DWORD err = proton ? above->has(path, in) : real_of(path, r);
                std::lock_guard l(kept->mx);
                if (proton) kept->all.has[path] = {err, in};
                else kept->all.real[path] = {err, r};
            };
            // marked: its listing says it's a link, or nothing about it
            const auto target = [kept, proton](const std::wstring& path, bool marked) {
                if (proton) return std::wstring();
                const std::wstring to = marked ? link_target(path) : L"";
                std::lock_guard l(kept->mx);
                kept->all.target[path] = to;
                return share_of(to);
            };
            places->add(dir, own, [=](Places& p) {
                std::vector<std::wstring> in_it;
                std::vector<bool> marks;
                if (!first) slow();
                if (const DWORD err = library_names(dir, proton, in_it, &marks)) return !own && !proton && offline(err) && absolute(lib.path) ? p.pass(dir) : void();
                bool there = false, linked = false;
                for (size_t i = 0; i < in_it.size(); ++i)
                    if (same_name(in_it[i], L"common")) there = true, linked = linked || marks[i];
                const std::wstring to = target(dir + L"common", linked || !there);
                const bool strict = back || leads(to);
                const auto game = [=](Places& q, const std::wstring& n, bool marked) {
                    const bool own = strict || named_so(at, n);
                    q.add(at + n, own, [=, path = at + n](Places& r) {
                        const std::wstring to = target(path, marked);
                        if (disk && !to.empty()) return;
                        // under a name of its own: silent there, a later check in this process doesn't take it for the question above
                        if (!own && leads(to)) r.add(path + L"\\", true, [entry, path](Places&) { entry(path); });
                        else entry(path);
                    });
                };
                const auto games = [=](Places& q) {
                    q.add(at, own || proton || leads(to), [=](Places& r) {
                        std::vector<std::wstring> all;
                        std::vector<bool> marks;
                        list_names(at, all, L"*", &marks);
                        for (size_t i = 0; i < all.size(); ++i) game(r, all[i], marks[i]);
                    });
                };
                if (!proton && !(disk && !to.empty())) games(p);
                const auto listed = std::make_shared<std::atomic<bool>>(false);
                const bool sure = own || strict || !proton && drive_kind(lib.path) != 'n';
                for (auto& n : in_it)
                    if (manifest_name(n)) p.add(dir + n, sure, [=, path = dir + n](Places& q) {
                        Manifest m;
                        m.bad = read_manifest(path, m.id, m.folder, m.app);
                        if (proton && !m.bad) game(q, m.folder, false);
                        else if (proton && !listed->exchange(true)) games(q);
                        std::lock_guard l(kept->mx);
                        kept->all.manifests[path] = std::move(m);
                    });
            });
        }
        std::wstring where;
        if (const char* why = ask_places(places, passed, where)) return where.empty() ? why : with_path(why, unix_shown(where));
        std::lock_guard l(kept->mx);
        got.manifests.merge(kept->all.manifests), got.real.merge(kept->all.real), got.has.merge(kept->all.has), got.target.merge(kept->all.target);
        return nullptr;
    };
    if (const char* why = ask(libs, {}, true)) return why;
    const auto silent = [&](const std::wstring& p) { return std::any_of(passed.begin(), passed.end(), [&](const std::wstring& x) { return same_name(x, p); }); };
    const auto add = [&](Lib l) {
        if (silent(join(l.path, L"steamapps\\"))) return;
        if (!l.proton && (!l.once || !dead_library(l.path))) {
            DWORD err;
            vac_at(utf8(l.path));
            l.key = folder_key(l.path, err);
            if (l.once) note_dead(l.path, err);
        }
        const auto o = std::find_if(libs.begin(), libs.end(), [&](const Lib& x) { return !l.key.empty() && x.key == l.key; });
        if (o == libs.end()) libs.push_back(std::move(l));
        else o->folders.insert(o->folders.end(), l.folders.begin(), l.folders.end());
    };
    std::vector<Lib> asked;
    asked.swap(libs);
    for (auto& l : asked) add(l);
    std::vector<uint32_t> apps;
    std::vector<int> claims;  // folder_claim, an app's best
    std::vector<std::wstring> names;
    bool in_library = false;
    // in the libraries whose steamapps\common holds the exe or can't be told: any of them may name the game's folder
    std::vector<UnreadManifest> unread;
    bool own_unread = false;  // one is in a library the exe's path is in
    bool own_app = false;     // a manifest of the exe's own library names its folder
    // another game's folder in a library on this PC that is a link to a server
    struct Away {
        size_t lib;
        uint32_t app;
        std::wstring name, folder, share;
        int claim;
    };
    std::vector<Away> away;  // not asked yet
    const auto claimed = [&](const Lib& lib, uint32_t id, const std::wstring& w, const std::wstring& folder, int claim) -> const char* {
        bool owns = false;
        const DWORD e = lib.proton ? ERROR_SUCCESS : real_at(folder, there);
        if (lib.proton && has_at(folder, owns)) return "VAC: a Steam game's folder can't be resolved";
        if (e == ERROR_CANT_RESOLVE_FILENAME) return "VAC: a Steam game folder's links loop";
        const bool off = offline(e);
        if (e && !off && (!absent(e) || held(folder, in))) {
            if (!absent(e) && !holds(folder) && !vac_of(id, steam)) return nullptr;  // can't make this game VAC
            return "VAC: a Steam game's folder can't be resolved";
        }
        if (e && (off ? holds(folder) : in)) return "VAC: a Steam game's folder that doesn't exist holds the game's path";
        owns = owns || !lib.proton && !e && holds_exe(there);
        for (auto& f : lib.folders)
            if (same_name(f, w)) owns = own_app = true;
        if (!owns) return nullptr;
        const size_t k = std::find(apps.begin(), apps.end(), id) - apps.begin();
        if (k == apps.size()) apps.push_back(id), claims.push_back(0);
        claims[k] = std::max(claims[k], claim);
        return nullptr;
    };
    for (size_t at = 0;; ++at) {
        if (at == libs.size() && !(servers.empty() && away.empty())) {
            // Steam's own game: one app has the folder, its library says so and every local manifest reads. That app decides
            const bool own = common.size() == 2 && same_name(common[0].path, common[1].path) && same_name(common[0].folders[0], common[1].folders[0]);
            if (own && own_app && apps.size() == 1 && unread.empty()) break;
            std::vector<std::pair<std::wstring, std::wstring>> linked;
            for (auto& a : away) linked.emplace_back(a.share, a.folder);
            if (const char* why = ask(servers, linked, false)) return why;
            for (auto& a : away)
                if (!silent(a.share) && !silent(a.folder + L"\\") && !dead_library(a.share))
                    if (const char* why = claimed(libs[a.lib], a.app, a.name, a.folder, a.claim)) return why;
            away.clear();
            for (auto& l : servers) add(l);
            servers.clear();
        }
        if (at == libs.size()) break;
        const Lib& lib = libs[at];
        const std::wstring dir = join(lib.path, L"steamapps\\");
        // the plain name, as for a folder below: a silent linked common is asked per app
        if (silent(dir + L"common\\")) continue;
        vac_at(unix_shown(dir));
        const DWORD dead = lib.once ? dead_library(lib.path) : ERROR_SUCCESS;
        if (const DWORD err = dead ? dead : library_names(dir, lib.proton, names)) {
            if (lib.proton) {  // Wine says "not found" for a dead mount too
                if (lib.listed && lib.folders.empty() && absent(err)) continue;
                return "VAC: a Steam library's folder can't be read";
            }
            if (lib.listed && offline(err) && absolute(lib.path)) {
                if (lib.once) note_dead(lib.path, err);
                if (holds(lib.path)) return "VAC: a Steam library that's offline holds the game's path";
                continue;
            }
            const DWORD e = real_of(dir, there);
            if (e || err != ERROR_FILE_NOT_FOUND) {  // FindFirstFileExW's for no entry at all, not even . and .. (a volume's root)
                if (!lib.listed || !absolute(lib.path) || !absent(e) || held(whole_drive(lib.path) ? join(lib.path, L"steamapps") : lib.path, in)) return "VAC: a Steam library's folder can't be read";
                if (in) return "VAC: a Steam library without its steamapps holds the game's path";
                continue;
            }
        }
        if (!lib.proton) {  // a non-Steam game's own prefix is in the Linux Steam's folder
            if (real_of(lib.path, there)) return "VAC: a Steam library's folder can't be read";
            const bool whole = whole_drive(lib.path);  // a library that only leads to a drive's root counts whole by its own name
            in_library = in_library || holds_exe(whole ? dir : lib.path) || holds_exe(whole || whole_drive(there) ? join(there, L"steamapps\\") : there);
        }
        // the library's steamapps\common holds the exe, by its path or through a link, or that can't be told
        const bool local = here && drive_kind(lib.path) == 'l';
        const std::wstring common_share = local ? share_of(target_at(dir + L"common")) : L"";
        const auto share = [&](const std::wstring& name) { return !local ? L"" : !common_share.empty() ? common_share : share_of(target_at(dir + L"common\\" + name)); };
        int held_here = -1;
        const auto common_holds = [&]() -> bool {
            if (held_here >= 0) return held_here;
            held_here = 1;
            if (!lib.folders.empty()) return true;
            std::vector<std::wstring> entries;
            const std::wstring at = dir + L"common\\";
            if (!common_share.empty()) {
                if (ask(servers, {{common_share, at}}, false)) return true;
                if (silent(common_share) || silent(at + L"\\") || dead_library(common_share)) return held_here = holds(at);
            }
            if (const DWORD err = list_names(at, entries); err && !absent(err) && !offline(err)) return true;
            std::vector<std::wstring> shares;
            std::vector<std::pair<std::wstring, std::wstring>> linked;
            for (auto& name : entries) {
                shares.push_back(!silent(at + name) ? share(name) : L"");
                if (!shares.back().empty()) linked.emplace_back(shares.back(), at + name);
            }
            if (!linked.empty() && ask(servers, linked, false)) return true;
            for (size_t i = 0; i < entries.size(); ++i) {
                const std::wstring& name = entries[i];
                if (silent(at + name)) continue;
                if (lib.proton) {
                    if (has_at(at + name, in) || in) return true;
                    continue;
                }
                std::wstring r;
                if (!shares[i].empty() && (silent(shares[i]) || silent(at + name + L"\\") || dead_library(shares[i]))) {
                    if (holds(at + name)) return true;
                    continue;
                }
                const DWORD e = real_at(at + name, r);
                if (!e ? holds_exe(r) : offline(e) ? holds(at + name) : !absent(e) || held(at + name, in) || in) return true;
            }
            return held_here = 0;
        };
        for (auto& n : names) {
            if (!manifest_name(n) || silent(dir + n)) continue;
            Manifest m;
            const auto k = got.manifests.find(dir + n);
            if (k == got.manifests.end()) m.bad = read_manifest(dir + n, m.id, m.folder, m.app);
            const auto& [bad, id, w, app] = k == got.manifests.end() ? m : k->second;
            if (bad) {
                if (common_holds()) unread.emplace_back(app_id(utf8(n.substr(12, n.size() - 16))), id, bad, unix_shown(dir + n)), own_unread = own_unread || !lib.folders.empty();
                continue;
            }
            const std::wstring folder = dir + L"common\\" + w;
            // the plain name only: a linked folder that common_holds found silent still has to be asked as this app's
            if (silent(folder)) continue;
            const bool own = std::any_of(lib.folders.begin(), lib.folders.end(), [&](const std::wstring& f) { return same_name(f, w); });
            if (const std::wstring to = own || holds(folder) ? L"" : share(w); !to.empty()) away.push_back({at, id, w, folder, to, folder_claim(app)});
            else if (const char* why = claimed(lib, id, w, folder, folder_claim(app))) return why;
        }
    }
    vac_at("Steam's app info");
    // harmless when a manifest that reads names the folder too and the unread one's app is known not to be VAC
    for (auto& m : unread)
        if ((apps.empty() && (own_unread || common.empty())) || !m.app || vac_of(m.app, steam)) return with_path(m.why, m.path);
    if (apps.size() > 1)
        if (const char* why = folder_owner(apps, claims, [&](uint32_t a) { return vac_of(a, steam); })) return why;
    if (!apps.empty()) return vac_of(apps[0], steam);
    // a WeGame install folder no manifest names is no Steam game's, as outside every library (Games.Vac.AppId)
    if (!common.empty()) return wegame_folder(exe) && wegame_folder(real) ? nullptr : "VAC: no Steam manifest names the game's folder";
    return in_library ? "VAC: in a Steam library, not a Steam game folder" : nullptr;
}

// The exe's own app's VAC, else a steam_appid.txt's: a finding that refuses even a risk session ("VAC:") comes first.
static const char* vac_now_here(const std::vector<std::wstring>& dirs) {
    try {
        const char* own = vac_now_unguarded();
        if (own && !strncmp(own, "VAC:", 4)) return own;
        const char* named = vac_named(dirs);
        return named && (!own || !strncmp(named, "VAC:", 4)) ? named : own;
    } catch (...) {
        return "VAC: Steam's files couldn't be checked";
    }
}
static const char* vac_now(const std::vector<std::wstring>& dirs) {
    struct Run : VacRun {
        VacNotes notes{};
    };
    const auto run = std::make_shared<Run>();
    bool ended, inlined;
    const char* why = vac_limited(run, [run, dirs] {
        t_vac_notes = &run->notes;
        const char* w = vac_now_here(dirs);
        t_vac_notes = nullptr;
        return w;
    }, [] {
        HMODULE m;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)(void*)&g_vac_notes, &m);
    }, under_loader_lock(), ended, inlined);
    if (ended) g_vac_notes = run->notes, g_vac_notes.inlined = inlined, g_vac_passed = run->silent;
    return why;
}

static bool g_by_path;  // signed_by_app admitted by the path form

// The recorder folder, held open while admission decides: its files are read relative to this handle, so a ledger, link or
// Wine drive changed meanwhile can't move the reads to another folder.
struct RecFolder {
    HANDLE h = INVALID_HANDLE_VALUE;
    FILE_ID_INFO id{};
    RecFolder() = default;
    RecFolder(const RecFolder&) = delete;
    ~RecFolder() {
        if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
    }
};
// The folder at path opened and held: nullptr, else why not.
static const char* open_rec(const std::wstring& path, RecFolder& r) {
    r.h = CreateFileW(long_path(path).c_str(), FILE_TRAVERSE | FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                      FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    BY_HANDLE_FILE_INFORMATION info;
    if (r.h == INVALID_HANDLE_VALUE || !GetFileInformationByHandle(r.h, &info) || !(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
        || !GetFileInformationByHandleEx(r.h, FileIdInfo, &r.id, sizeof r.id))
        return "SCSKiller's recorder folder can't be resolved";
    return nullptr;
}
// A file in the held folder (name relative to it, its last part never a link), read whole: ERROR_SUCCESS, else why not (the
// open's error, a file that isn't one on disk, more than cap bytes).
static DWORD read_in(HANDLE dir, std::wstring name, std::string& s, size_t cap) {
    s.clear();
    const auto create = reinterpret_cast<decltype(&NtCreateFile)>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtCreateFile"));
    const auto dos_error = reinterpret_cast<ULONG(WINAPI*)(NTSTATUS)>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlNtStatusToDosError"));
    if (!create || !dos_error) return ERROR_PROC_NOT_FOUND;
    UNICODE_STRING relative{USHORT(name.size() * sizeof(WCHAR)), USHORT(name.size() * sizeof(WCHAR)), name.data()};
    OBJECT_ATTRIBUTES oa;
    InitializeObjectAttributes(&oa, &relative, OBJ_CASE_INSENSITIVE, dir, nullptr);
    IO_STATUS_BLOCK io;
    HANDLE h;
    if (const NTSTATUS st = create(&h, GENERIC_READ | SYNCHRONIZE, &oa, &io, nullptr, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, FILE_OPEN,
                                   FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_REPARSE_POINT, nullptr, 0);
        st < 0) {
        const ULONG e = dos_error(st);
        return e ? e : ERROR_GEN_FAILURE;
    }
    FILE_ATTRIBUTE_TAG_INFO tag{};
    DWORD err = GetFileType(h) == FILE_TYPE_DISK && GetFileInformationByHandleEx(h, FileAttributeTagInfo, &tag, sizeof tag)
                        && !(tag.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)
                    ? ERROR_SUCCESS
                    : ERROR_BAD_FILE_TYPE;
    char b[65536];
    for (DWORD n; !err;) {
        if (!ReadFile(h, b, sizeof b, &n, nullptr)) err = last_error();
        else if (!n) break;
        else if (s.size() + n > cap) err = ERROR_FILE_TOO_LARGE;
        else s.append(b, n);
    }
    CloseHandle(h);
    return err;
}
// The recorder folder is out of the game's reach: not the install root, the exe's folder or in them, and under Wine not in
// the prefix either (the game can write all of those, and the prefix's drive links). nullptr, else why not. Under Wine the
// folder's path (\\?\unix\...) and each folder above it as text are opened, following links, and none may be one of those.
static const char* outside_game(const RecFolder& rec, const std::wstring& path, const std::wstring& here, const std::wstring& root) {
    const char* const in_game = "SCSKiller's recorder folder is inside the game's folder";
    // root= is the ini's and can name a narrower folder than the game's
    const std::wstring steam = steam_game_folder(here);
    const std::wstring& game = !steam.empty() && root_above(root, steam) ? steam : root;
    if (!under_wine()) {
        std::wstring f(32768, L'\0');
        const DWORD m = GetFinalPathNameByHandleW(rec.h, f.data(), (DWORD)f.size(), 0);
        if (!m || m >= f.size()) return "SCSKiller's recorder folder can't be resolved";
        f.resize(m);
        f = plain_path(f);
        if (f.back() != L'\\') f += L'\\';
        return root_above(f, game) || root_above(f, here) ? in_game : nullptr;
    }
    std::vector<FILE_ID_128> ids;
    for (auto& d : folders_to(here, game)) {
        FILE_ID_INFO id;
        if (!open_id(d, id)) return "the game's folder can't be resolved";
        ids.push_back(id.FileId);
    }
    // the prefix: the folder of its dosdevices\, as Wine names drive C:'s Unix path
    const auto unix_name = reinterpret_cast<char*(CDECL*)(LPCWSTR)>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "wine_get_unix_file_name"));
    char* c = unix_name ? unix_name(L"C:\\") : nullptr;
    std::string p = c ? c : "";
    if (c) HeapFree(GetProcessHeap(), 0, c);
    const size_t cut = p.find("/dosdevices/");
    if (cut != std::string::npos) p.resize(cut);
    else {
        while (p.size() > 1 && p.back() == '/') p.pop_back();
        p.resize(p.find_last_of('/') == std::string::npos ? 0 : p.find_last_of('/'));
    }
    std::wstring prefix = widen(p);
    for (auto& ch : prefix)
        if (ch == L'/') ch = L'\\';
    FILE_ID_INFO pid;
    if (prefix.size() < 2 || prefix[0] != L'\\' || !open_id(L"\\\\?\\unix" + prefix, pid)) return "the game's Wine prefix can't be found";
    // /proc and /dev name other processes' folders and files
    const std::wstring unix = path.substr(8) + L"\\";
    if (!unix.rfind(L"\\proc\\", 0) || !unix.rfind(L"\\dev\\", 0)) return "SCSKiller's recorder folder can't be resolved";
    FILE_ID_INFO id = rec.id;
    for (std::wstring at = path;;) {
        if (!memcmp(&id.FileId, &pid.FileId, sizeof id.FileId)) return "SCSKiller's recorder folder is inside the game's Wine prefix";
        for (auto& g : ids)
            if (!memcmp(&id.FileId, &g, sizeof g)) return in_game;
        const size_t up = at.find_last_of(L'\\');
        if (up <= 8) return nullptr;  // past \\?\unix\<first folder>
        at.resize(up);
        if (!open_id(at, id)) return "SCSKiller's recorder folder can't be resolved";
    }
}
// The held folder is still the one rec_path names now: false when it isn't, or can't be told.
static bool rec_same(const RecFolder& rec) {
    const char* why;
    const std::wstring path = rec_path(why);
    FILE_ID_INFO id;
    return !why && open_id(path, id) && !memcmp(&id, &rec.id, sizeof id);
}
// This folder's key on the app's revocation list (recorder.revoked in its recorder folder: the file_key of each folder whose
// scskiller.cfg it couldn't take out, one a line, as ScsKiller.Revoke writes them), or the list can't be read whole (only
// a list that doesn't exist is empty): why it refuses; nullptr: neither.
static const char* revoked_here(const RecFolder& rec) {
    std::string list;
    if (const DWORD e = read_in(rec.h, L"recorder.revoked", list, 1 << 20))
        return e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND ? nullptr : "SCSKiller's revocation list can't be read";
    // admitted by the path form, any revoked folder refuses: this process can't tell the folder at this path from one revoked
    // elsewhere and moved here, by identity or by path
    if (g_by_path && list.find_first_not_of(" \t\r\n") != std::string::npos) return "SCSKiller's revocation list isn't empty";
    std::wstring here = admit_dir();
    if (here.size() > 3 && here.back() == L'\\') here.pop_back();
    // the path form too (path_folder_key), as the app writes it beside the identity
    std::string key, path;
    for (wchar_t c : file_key(here)) key += (char)c;
    for (wchar_t c : path_folder_key(here)) path += (char)c;
    if (path.empty()) return "SCSKiller's revocation list can't be read";
    for (size_t at = 0; at < list.size();) {
        size_t end = list.find('\n', at);
        std::string line = list.substr(at, end == std::string::npos ? std::string::npos : end - at);
        if (!line.empty() && line.back() == '\r') line.pop_back();
        if (line == key || line == path) return "revoked by SCSKiller";
        if (end == std::string::npos) break;
        at = end + 1;
    }
    return nullptr;
}
// The ini's arm= is the one the recorder folder keeps in arms\ for this folder (its folder_file_key, its path_folder_key when
// admitted by the path form; ScsKiller.Arm): nullptr, else why not. A removal deletes that file, a new arm makes a new one.
static const char* armed_here(const RecFolder& rec) {
    const std::wstring arm = ini_string(L"arm");
    if (!arm_well_formed(arm)) return "signed by an earlier SCSKiller version";
    std::wstring here = admit_dir();
    if (here.size() > 3 && here.back() == L'\\') here.pop_back();
    const std::wstring key = g_by_path ? path_folder_key(here) : folder_file_key(here);
    std::string kept;
    return key.empty() || read_in(rec.h, L"arms\\" + key, kept, 65536) || arm_line(kept) != arm ? "not armed by SCSKiller" : nullptr;
}
// sig= is recorder_sig of this exe's and this folder's file_key, the stamp lines (signed_stamp: vendor=, arm=, shaders=, out= and the
// countdown's lines too, so a hand edit can't turn the AGS hook, the shader hooks or the panel on), root= and the root's file_key under the
// recorder folder's recorder.key: an ini copied beside another exe or a hard link of it in another folder, or reached
// through a link whose root= resolves to another folder, fails.
static bool signed_by_app(const RecFolder& rec, const std::wstring& root) {
    const std::wstring exe = module_path(nullptr), sig = ini_string(L"sig"), pid = ini_string(L"pid");
    g_by_path = false;
    std::string key;
    if (exe.empty() || sig.size() != 40 || read_in(rec.h, L"recorder.key", key, 256) || key.size() < 32 || key.size() > 128) return false;
    const std::wstring stamp = signed_stamp(ini_string(L"exe_size"), ini_string(L"exe_time"), pid, ini_string(L"pid_time"), ini_string(L"risk"), ini_string(L"vendor"),
                                            ini_string(L"overlay"), ini_string(L"ab_play_s"), ini_string(L"ab_tag"), traversal_lines(ini_string), ini_string(L"arm"), ini_string(L"shaders"),
                                            ini_string(L"out"));
    const auto no_slash = [](const std::wstring& d) { return d.substr(0, d.size() > 3 ? d.size() - 1 : d.size()); };
    const std::wstring exe_key = file_key(exe), want = recorder_sig(key, exe_key, folder_file_key(no_slash(admit_dir())), stamp, ini_string(L"root"),
                                                                      folder_file_key(no_slash(root)));
    if (!want.empty() && sig == want) return true;
    // a process that makes up folder identities (made_up_here), root=. and an exe that is one file with one name (no other
    // hard link, no link of its own): the same HMAC by the folder's path_folder_key for both folders, which the app keeps in
    // stamps\<path_folder_key>, one a line (ScsKiller.Signed), never in the game's folder
    if (ini_string(L"root") != L"." || !made_up_here(no_slash(admit_dir()), exe) || hard_links(exe) != 1
        || (GetFileAttributesW(long_path(exe).c_str()) & FILE_ATTRIBUTE_REPARSE_POINT)) return false;
    const std::wstring here = path_folder_key(no_slash(admit_dir()));
    std::string kept;
    if (here.empty() || read_in(rec.h, L"stamps\\" + here, kept, 4096)) return false;
    for (size_t at = 0; at < kept.size();) {
        size_t end = kept.find('\n', at);
        std::string line = kept.substr(at, end == std::string::npos ? std::string::npos : end - at);
        if (!line.empty() && line.back() == '\r') line.pop_back();
        if (line.size() == 40 && std::wstring(line.begin(), line.end()) == recorder_sig(key, exe_key, here, stamp, L".", here)) return g_by_path = true;
        if (end == std::string::npos) break;
        at = end + 1;
    }
    return false;
}

// Admitted by the path form, the exe's folder must list as the app saw it from this process too: the exe, scskiller.cfg and,
// when it was loaded from there, this module, by long or 8.3 name. The anti-cheat walk lists it through the same layer.
static bool listed_here() {
    HMODULE self = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)&listed_here, &self);
    const std::wstring exe = module_path(nullptr), own = module_path(self), dir = admit_dir();
    const std::wstring want[3] = {exe.substr(exe.find_last_of(L'\\') + 1), config_path(dir).substr(dir.size()), own.substr(own.find_last_of(L'\\') + 1)};
    bool seen[3] = {false, false, _wcsnicmp(own.c_str(), dir.c_str(), dir.size()) || own.find(L'\\', dir.size()) != std::wstring::npos};
    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileExW(long_path(dir + L"*").c_str(), FindExInfoStandard, &fd, FindExSearchNameMatch, nullptr, FIND_FIRST_EX_LARGE_FETCH);
    if (h == INVALID_HANDLE_VALUE) return false;
    for (size_t n = 0; n < 100000; ++n) {
        for (int i = 0; i < 3; ++i) seen[i] |= !_wcsicmp(fd.cFileName, want[i].c_str()) || !_wcsicmp(fd.cAlternateFileName, want[i].c_str());
        if (!FindNextFileW(h, &fd)) break;
    }
    FindClose(h);
    return seen[0] && seen[1] && seen[2];
}

// scskiller.cfg's bytes, read whole; false when it can't be, or is over 64 KB (the app's is a few hundred bytes).
static bool ini_bytes(const std::wstring& path, std::string& out) {
    out.clear();
    FILE* f = _wfsopen(path.c_str(), L"rb", _SH_DENYNO);
    if (!f) return false;
    char b[4096];
    for (size_t n; out.size() <= 65536 && (n = fread(b, 1, sizeof b, f));) out.append(b, n);
    const bool ok = !ferror(f) && out.size() <= 65536;
    fclose(f);
    return ok;
}

// The verdict for the exe beside the recorder (admit_dir()), whose scskiller.cfg read is the bytes ini_string reads
// (t_ini, set by the caller), whole false when it couldn't be read whole: nullptr records, else why not. elsewhere: the
// recorder wasn't loaded from that folder. risk and seen: for the log, as it opens.
// ScsKiller.WineMadeUpRefusal: the app shows it as its own sentence.
static const char* const kWineMadeUp = "the game's folders read otherwise inside the game under Wine";
static const char* admission_verdict(bool whole, const std::string& read, bool elsewhere, bool& risk, std::string& seen) {
    const std::wstring ini = config_path(admit_dir());
    // under Wine, a process whose folder identities are made up is refused before any other call on its folders (wine_made_up),
    // the recorder folder's open too: a ledger could name one of them. A driveless exe's folder (a Unix path) is never opened
    // here: refused below.
    bool made_up = false;
    const std::wstring at = admit_dir();
    const bool unix_exe = driveless(), wine_unread = under_wine() && !at.empty() && !unix_exe && !wine_made_up(at.size() > 3 ? at.substr(0, at.size() - 1) : at, module_path(nullptr), made_up);
    const bool hands_off = unix_exe || wine_unread || made_up;
    // opened once and held: a ledger, link or Wine drive changed meanwhile can't move what is read there
    RecFolder rec;
    const char* rec_why = hands_off ? "SCSKiller's recorder folder can't be resolved" : nullptr;
    const std::wstring rec_at = rec_why ? L"" : rec_path(rec_why);
    if (!rec_why) rec_why = open_rec(rec_at, rec);
    std::string again;
    std::vector<std::wstring> markers;
    // the folders as they are on disk: a launch through a link or junction lists the real exe-to-root chain
    // the root as on disk too: a root= spelled through a link names the same folder as its target
    const std::wstring here = hands_off ? L"" : final_dir(at), root = here.empty() ? L"" : final_dir(install_root(here));
    const bool bound = !ini_string(L"pid").empty();
    risk = !ini_string(L"risk").empty();
    const char* unbound = nullptr;
    const char* reach = nullptr;
    const char* why = admit_dir().empty() ? "the recorder's folder can't be read"
                    : driveless() ? "the game runs from a folder no Wine drive holds"
                    : elsewhere ? "loaded from another folder than the exe"
                    : !exe_as_checked() ? "exe not as checked"
                    : !whole ? "scskiller.ini can't be read whole"
                    : made_up ? kWineMadeUp
                    : here.empty() ? "the exe's folder can't be resolved"
                    : root.empty() ? "no install root"
                    : odd_name(here) || odd_name(root) ? "a folder name ends in a dot or a space"
                    : rec_why ? rec_why
                    : (reach = outside_game(rec, rec_at, here, root)) ? reach
                    : !signed_by_app(rec, root) ? "not signed by SCSKiller"
                    : !root_above(here, root) ? "the game's exe is outside its folder"
                    : g_by_path && (ini_string(L"root") != L"." || !listed_here()) ? "the game's folder reads differently inside the game"
                    : bound && (unbound = bound_here()) ? unbound
                    : !risk_well_formed(ini_string(L"pid"), ini_string(L"risk")) ? "risk= malformed"
                    : !anti_cheat_markers(markers) ? "markers= malformed" : nullptr;
    if (!why) why = revoked_here(rec);
    if (!why) why = armed_here(rec);
    if (!why && bound && !risk) markers.erase(markers.begin(), markers.begin() + kEasyAntiCheatMarkers);  // the app started this process without EasyAntiCheat
    const std::vector<std::wstring> dirs = why ? std::vector<std::wstring>{} : folders_to(here, root);
    if (!why && dirs.empty()) why = "install root too far up";
    if (!why) {
        std::vector<std::string> found;
        const char* found_why = nullptr;
        for (auto& d : dirs) {
            const std::vector<std::string> names = anti_cheat_in(d, markers, risk);
            if (names.empty()) continue;
            const bool beside = d == here;
            if (!found_why || names[0] == "?") found_why = beside ? "anti-cheat next to the exe" : "anti-cheat in the install folder";
            if (names[0] == "?") {
                found.assign(1, "?");
                break;
            }
            for (auto& n : names) found.push_back(n + (beside ? " (next to the exe)" : " (in the install folder)"));
            if (!risk) break;
        }
        why = decide(risk, riot_games(), found, found_why, anti_cheat_loaded(), vac_now(dirs), seen);
    }
#ifdef SCSK_TEST_HOOKS
    // tests: a change in between. SCSKILLER_TEST_ADMIT_GATE=<name>: sets the event <name>.checked, waits for <name>.go.
    // Only in a process exporting SCSKiller_WarmHost (selftest), never a game.
    if (wchar_t gate[64]; !why && GetProcAddress(GetModuleHandleW(nullptr), "SCSKiller_WarmHost") && env(L"SCSKILLER_TEST_ADMIT_GATE", gate)) {
        HANDLE checked = OpenEventW(EVENT_MODIFY_STATE, FALSE, (gate + std::wstring(L".checked")).c_str());
        HANDLE go = OpenEventW(SYNCHRONIZE, FALSE, (gate + std::wstring(L".go")).c_str());
        if (checked) SetEvent(checked), CloseHandle(checked);
        if (go) WaitForSingleObject(go, 60000), CloseHandle(go);
    }
#endif
    // the app took it out meanwhile, or another name is the one read now
    if (!why && (!ini_bytes(ini, again) || again != read || config_path(admit_dir()) != ini)) why = "scskiller.ini changed while deciding";
    if (!why && !rec_same(rec)) why = "SCSKiller's recorder folder changed while deciding";
    if (!why) why = revoked_here(rec);
    if (!why) why = armed_here(rec);
    if (!why) g_rec_admitted = rec_at;
    return why;
}

// A successor of an Always record session's process (a self-update) the app hands the session over to (ScsKiller.Follow):
// the verdict refuses only the cfg's risk session binding (bound_here), that process (pid=, pid_time=) started this one
// (descends_from), and the recorder folder's handover note names it with an app that runs. Then the verdict again on the cfg
// the app signs for this process, until the note goes or kHandoverCapMs pass, after which the refusal stands. Called in the
// game's own first vkCreateInstance; under the loader lock (an instance made in a DllMain) it never waits. read: the cfg's
// bytes, which t_ini points at.
static const char* successor_wait(const char* why, std::string& read, bool& risk, std::string& seen) {
    uint64_t pid, at;
    if (!why || strcmp(why, kBoundElsewhere) || !risk || under_wine() || !ini_number(L"pid", pid) || !ini_number(L"pid_time", at)) return why;
    const char* unused;
    const std::wstring rec = rec_path(unused), exe = module_path(nullptr), note = rec.empty() || exe.empty() ? L"" : rec + L"\\handover\\" + file_key(exe);
    auto due = [&] {
        std::string s;
        uint64_t app, app_at;
        return !note.empty() && !read_whole(note, s, 256) && handover_names(s, pid, at, app, app_at) && process_runs(app, app_at);
    };
    if (under_loader_lock() || !descends_from(pid, at)) return why;

    return handover_wait(why, due, [&](const char* last) {
        std::string again;
        if (!ini_bytes(config_path(admit_dir()), again) || again == read) return last;
        read = again;
        return admission_verdict(true, read, false, risk, seen);
    }, kHandoverCapMs);
}
