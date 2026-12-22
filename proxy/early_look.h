// The look before a load-time hook (AGS, Streamline 1.x, OptiScaler) goes in. Under the loader lock, so: no thread, no DLL
// load (command_path loads shell32.dll, as does recorder_dir), no server asked, no link followed, and at most kEarlyMs. Any
// doubt leaves the hooks out. A yes counts for these hooks alone: admission decides on its own at the first device.
#pragma once
#include "admit.h"

static const ULONGLONG kEarlyMs = 300;

// A path on a disk of this PC, by its drive letter alone. Wine's device names aren't Windows', its drive type is asked instead.
static bool on_this_pc(const std::wstring& path) {
    const std::wstring p = trimmed(plain_path(path));
    if (!under_wine()) return drive_kind(p) == 'l';
    if (!absolute(p) || p[1] != L':') return false;
    const UINT type = GetDriveTypeW(p.substr(0, 3).c_str());
    return type == DRIVE_FIXED || type == DRIVE_REMOVABLE;
}

static bool has_line(const std::string& list, const std::wstring& key) {
    std::string k;
    for (wchar_t c : key) k += (char)c;
    for (size_t at = 0; !k.empty() && at < list.size();) {
        size_t end = list.find('\n', at);
        std::string line = list.substr(at, end == std::string::npos ? std::string::npos : end - at);
        if (!line.empty() && line.back() == '\r') line.pop_back();
        if (line == k) return true;
        if (end == std::string::npos) break;
        at = end + 1;
    }
    return false;
}

// Wine's major version when its two names in wine_linked were measured on links, mount points and drive letters, else 0: any
// other gets no early hooks.
static int wine_measured() {
    const auto version = (const char*(CDECL*)())GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "wine_get_version");
    const int v = version ? atoi(version()) : 0;
    return v == 10 || v == 11 ? v : 0;
}

// The Unix path Wine gives a file or folder, with backslashes, "" when it gives none. direct: not by way of the prefix's drive
// links, whose part is left out (the prefix can be in a steamapps folder of its own).
static std::wstring wine_unix_path(const std::wstring& path, bool& direct) {
    const auto name = (char*(CDECL*)(LPCWSTR))GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "wine_get_unix_file_name");
    char* u = name ? name(path.c_str()) : nullptr;
    std::string s = u ? u : "";
    if (u) HeapFree(GetProcessHeap(), 0, u);
    const size_t at = s.find("/dosdevices/");
    direct = at == std::string::npos;
    if (!direct) s = s.size() > at + 14 && s[at + 13] == ':' ? s.substr(at + 14) : "";
    if (s.empty() || s[0] != '/') return L"";
    for (char& c : s) if (c == '/') c = '\\';
    return widen(s);
}

// Where path holds a steamapps folder, any case; count: how many.
static size_t steamapps_in(std::wstring path, size_t& count) {
    for (auto& c : path) c = towlower(c);
    path += L'\\', count = 0;
    const std::wstring one = L"\\steamapps\\";
    const size_t first = path.find(one);
    for (size_t at = first; at != std::wstring::npos; at = path.find(one, at + 1)) ++count;
    return first;
}

// Under Wine, whether a link may lead the exe out of base: its library's steamapps folder, whose manifests the look reads, or
// the install root outside every library. A link at or above base changes both names alike. Wine 11 resolves links in the
// Unix path, Wine 10 in the final path: names are only compared with Wine's own. The link attribute can't tell: every mount
// point has it, a linked file doesn't.
static bool wine_linked(const std::wstring& exe, const std::wstring& base, bool library) {
    if (base.size() <= 3 || exe.size() <= base.size() || !same_name(exe.substr(0, base.size()), base)) return true;
    const auto final_path = [](const std::wstring& path) {
        std::wstring r;
        return real_of(path, r) ? std::wstring() : r;
    };
    size_t count;
    bool root_direct, exe_direct, base_direct;
    const std::wstring names[2][2] = {{wine_unix_path(exe, exe_direct), wine_unix_path(base, base_direct)}, {final_path(exe), final_path(base)}};
    const bool ten = wine_measured() == 10;
    // The drive can lead into another game's folder, which a name on it needn't show. Wine 10 tells no drive's place but Z:'s,
    // and its final path takes any drive that leads to a folder above.
    for (auto& p : {exe, names[1][0], names[1][1]}) {
        const std::wstring drive = p.substr(0, 3), root = wine_unix_path(drive, root_direct);
        if (root.empty() || !root_direct || steamapps_in(root, count) != std::wstring::npos || ten && (!same_name(drive, L"Z:\\") || root != L"\\")) return true;
    }
    if (!ten && (!exe_direct || !base_direct)) return true;
    FILE_ID_INFO asked, named;
    if (!open_id(exe, asked) || !open_id(L"\\\\?\\unix" + names[0][0], named) || memcmp(&asked.FileId, &named.FileId, sizeof asked.FileId)) return true;
    for (auto& [name, at] : names) {
        if (name.empty() || at.empty() || !same_name(name, at + exe.substr(base.size()))) return true;
        const size_t first = steamapps_in(name, count);
        // a second one: a link above base leads into another library's game
        if (library ? count != 1 || first + 10 != at.size() : count) return true;
    }
    return false;
}

// revoked_here's rules, with the recorder folder the environment names.
static const char* early_revoked(const std::wstring& here, bool made_up) {
    static const char kUnread[] = "SCSKiller's revocation list can't be read";
    std::wstring rec = key_folder(admit_dir());
    std::string list;
    if (!rec.empty() && !under_wine() && !on_this_pc(rec)) return "SCSKiller's recorder folder isn't on a disk of this PC";
    if (!key_in(rec)) return kUnread;   // not the folder admission reads, or a removed SCSKiller's
    if (under_wine()) {  // rec_path's form: a drive link is the game's to change
        if ((rec[0] | 0x20) != L'z' || rec[1] != L':') return kUnread;
        rec = L"\\\\?\\unix" + rec.substr(2);
    }
    if (const DWORD e = read_whole(rec + L"\\recorder.revoked", list, 65536)) return e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND ? nullptr : kUnread;
    if (list.find_first_not_of(" \t\r\n") == std::string::npos) return nullptr;
    if (made_up) return "SCSKiller's revocation list isn't empty";
    // BCryptHash loads this one at its first call
    if (!under_wine() && !GetModuleHandleW(L"bcryptprimitives.dll")) return "SCSKiller's revocation list can't be compared this early";
    const std::wstring key = file_key(here), path = path_folder_key(here);
    if (key.empty() || path.empty()) return kUnread;
    return has_line(list, key) || has_line(list, path) ? "revoked by SCSKiller" : nullptr;
}

// SteamAppId, the app Steam started this process as, in app: 0 without one. A value over 32 bits is a shortcut's.
static bool early_steam_app(uint32_t& app) {
    app = 0;
    wchar_t v[32];
    const DWORD n = GetEnvironmentVariableW(L"SteamAppId", v, 32);
    if (n >= 32) return false;
    unsigned long long id = 0;
    for (DWORD i = 0; i < n; ++i) {
        if (v[i] < L'0' || v[i] > L'9') return false;
        if (id <= UINT32_MAX) id = id * 10 + (v[i] - L'0');
    }
    if (id <= UINT32_MAX) app = (uint32_t)id;
    return true;
}

static const char* early_look_unguarded() {
    const std::wstring exe = trimmed(plain_path(module_path(nullptr))), here = admit_dir().substr(0, admit_dir().size() > 3 ? admit_dir().size() - 1 : admit_dir().size());
    if (exe.empty() || here.empty()) return "the game's path can't be read";
    if (!on_this_pc(exe)) return "the game isn't on a disk of this PC";
    if (odd_name(exe)) return "a folder name ends in a dot or a space";
    if (under_wine() && !wine_measured()) return "this Wine version isn't checked for it";
    bool made_up = false;
    if (!under_wine()) made_up = made_up_here(here, exe);
    else if (!wine_made_up(here, exe, made_up) || made_up) return "the game's folders read otherwise inside the game";   // it can die on any further call on them
    std::wstring real;
    if (real_of(exe, real)) return "the game's path can't be resolved";
    std::wstring lower = exe;
    for (auto& c : lower) c = towlower(c);
    const std::wstring common = L"\\steamapps\\common\\";
    const size_t at = lower.find(common);
    const bool library = at != std::wstring::npos;
    if (!library && lower.find(L"\\steamapps\\") != std::wstring::npos) return "VAC: in a Steam library, not a Steam game folder";
    if (under_wine() ? wine_linked(exe, library ? exe.substr(0, at) + L"\\steamapps" : trimmed(plain_path(install_root(admit_dir()))), library) : !same_name(exe, real))
        return "the game's path goes through a link";
    if (const char* why = early_revoked(here, made_up)) return why;

    std::wstring steam;
    bool asked = false, far_away = false;
    std::unordered_map<uint32_t, const char*> known;
    const auto vac_app = [&](uint32_t app) -> const char* {
        if (const auto k = known.find(app); k != known.end()) return k->second;
        if (!asked) {
            asked = true;
            if (!steam_root(steam, [&](const std::wstring& p) { return on_this_pc(p) || (far_away = true, false); })) steam.clear();
            steam = steam.empty() ? L"" : trimmed(plain_path(steam));
            const std::wstring info = far_away ? L"" : appinfo_path(steam);
            far_away = far_away || (!steam.empty() || under_wine()) && !on_this_pc(info);
        }
        return known[app] = far_away ? "VAC: Steam's folder isn't on a disk of this PC" : vac_of(app, steam);
    };

    if (library) {
        const std::wstring rest = exe.substr(at + common.size()), own = rest.substr(0, rest.find(L'\\')), dir = exe.substr(0, at) + L"\\steamapps\\";
        std::vector<std::wstring> names, games;
        std::vector<bool> links;
        if (list_names(dir, names) || list_names(dir + L"common\\", games, L"*", &links)) return "VAC: a Steam library's folder can't be read";
        std::vector<uint32_t> apps;
        std::vector<int> claims;
        std::vector<UnreadManifest> unread;
        for (auto& n : names) {
            if (!manifest_name(n)) continue;
            if (vac_late()) return kVacSlow;
            Vdf app;
            uint32_t id;
            std::wstring w;
            if (const char* bad = read_manifest(dir + n, id, w, app)) {
                unread.emplace_back(app_id(utf8(n.substr(12, n.size() - 16))), id, bad, "");
                continue;
            }
            if (!same_name(w, own)) {
                for (size_t i = 0; i < games.size(); ++i)
                    if (links[i] && same_name(games[i], w) && vac_app(id)) return "VAC: a linked Steam game folder may lead to the game's";
                continue;
            }
            const size_t k = std::find(apps.begin(), apps.end(), id) - apps.begin();
            if (k == apps.size()) apps.push_back(id), claims.push_back(0);
            claims[k] = std::max(claims[k], folder_claim(app));
        }
        for (auto& m : unread)
            if (apps.empty() || !m.app || vac_app(m.app)) return m.why;
        if (apps.size() > 1)
            if (const char* why = folder_owner(apps, claims, vac_app)) return why;
        if (apps.empty()) {
            if (!wegame_folder(exe)) return "VAC: no Steam manifest names the game's folder";
        } else if (const char* why = vac_app(apps[0])) return why;
    }

    uint32_t started;
    if (!early_steam_app(started)) return "VAC: SteamAppId is malformed";
    if (started)
        if (const char* why = vac_app(started)) return why;
    const std::wstring root = install_root(admit_dir());
    if (root.empty() || !on_this_pc(root) || !root_above(admit_dir(), root)) return "the game's install folder can't be told";
    const std::vector<std::wstring> dirs = folders_to(admit_dir(), root);
    if (dirs.empty()) return "install root too far up";
    return vac_named(dirs, vac_app);
}

// why for the exit note, which app.log shows as written: what Steam's files say isn't in it.
static const char* early_short(const char* why) {
    return why == kVacSlow ? "Steam's files took too long to read" : strncmp(why, "VAC", 3) ? why : "Steam's files didn't clear them";
}

// nullptr: the hooks may go in; else why they stay out, a literal.
static const char* early_look() {
    VacNotes own{};
    own.until = GetTickCount64() + kEarlyMs;
    t_vac_notes = &own;
    const char* why;
    try {
        why = early_look_unguarded();
        if (!why && vac_late()) why = kVacSlow;
    } catch (...) {
        why = "VAC: Steam's files couldn't be checked";
    }
    t_vac_notes = nullptr;
    return why;
}
