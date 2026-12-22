// The parts of the recorder's admission that read values alone, shared with `selftest admission`: the stamp sig= covers and
// the verdict from what the checks found.
#pragma once
#include <atomic>
#include <cstdlib>
#ifdef _WIN32
#include <windows.h>
#include <intrin.h>
#else
#include <signal.h>
#include <strings.h>
#include <wchar.h>
static inline int _wcsicmp(const wchar_t* a, const wchar_t* b) { return wcscasecmp(a, b); }
static inline int _stricmp(const char* a, const char* b) { return strcasecmp(a, b); }
static inline int _wcsnicmp(const wchar_t* a, const wchar_t* b, size_t n) { return wcsncasecmp(a, b, n); }
// UTF-8 into out (one wchar_t a code point); false for anything that isn't well-formed UTF-8.
static inline bool from_utf8(const std::string& s, std::wstring& out) {
    out.clear();
    for (size_t i = 0; i < s.size();) {
        const unsigned char c = (unsigned char)s[i];
        const int n = c < 0x80 ? 0 : (c & 0xe0) == 0xc0 ? 1 : (c & 0xf0) == 0xe0 ? 2 : (c & 0xf8) == 0xf0 ? 3 : -1;
        if (n < 0 || (n && i + n >= s.size())) return false;
        uint32_t cp = n ? c & (0x3f >> n) : c;
        for (int k = 1; k <= n; ++k) {
            const unsigned char d = (unsigned char)s[i + k];
            if ((d & 0xc0) != 0x80) return false;
            cp = cp << 6 | (d & 0x3f);
        }
        static const uint32_t least[] = {0, 0x80, 0x800, 0x10000};
        if (cp < least[n] || cp > 0x10ffff || (cp >= 0xd800 && cp < 0xe000)) return false;
        out += (wchar_t)cp, i += n + 1;
    }
    return true;
}
// A code point a wchar_t into UTF-8.
static inline std::string to_utf8(const std::wstring& w) {
    std::string s;
    for (wchar_t wc : w) {
        const uint32_t c = (uint32_t)wc;
        if (c < 0x80) s += (char)c;
        else if (c < 0x800) s += (char)(0xc0 | c >> 6), s += (char)(0x80 | (c & 0x3f));
        else if (c < 0x10000) s += (char)(0xe0 | c >> 12), s += (char)(0x80 | (c >> 6 & 0x3f)), s += (char)(0x80 | (c & 0x3f));
        else s += (char)(0xf0 | c >> 18), s += (char)(0x80 | (c >> 12 & 0x3f)), s += (char)(0x80 | (c >> 6 & 0x3f)), s += (char)(0x80 | (c & 0x3f));
    }
    return s;
}
#endif
#include <cerrno>
#include <chrono>
#include <sys/stat.h>
#ifdef _WIN32
#include <io.h>
// whole Unix seconds, floored (before 1970 too, which _fstat64 reports as -1)
static int64_t filetime_seconds(const FILETIME& t) { return (int64_t)((((uint64_t)t.dwHighDateTime << 32) | t.dwLowDateTime) / 10000000ull) - 11644473600ll; }
#endif
#include <algorithm>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <functional>
#include <memory>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

// why with the path of the one file it is about, for the app to show ("<why>: <path>"), until this thread's next call. The
// path is the file system's: a byte that isn't UTF-8, a control or bidi character or a line break becomes '?', and a longer
// one keeps its last 400 bytes.
inline const char* with_path(const char* why, const std::string& p) {
    std::string s;
    for (size_t i = 0; i < p.size();) {
        const unsigned char c = (unsigned char)p[i];
        const size_t n = c < 0x80 ? 1 : (c & 0xe0) == 0xc0 ? 2 : (c & 0xf0) == 0xe0 ? 3 : (c & 0xf8) == 0xf0 ? 4 : 0;
        uint32_t cp = n == 1 ? c : c & (0x7f >> n);
        bool ok = n && i + n <= p.size();
        for (size_t k = 1; ok && k < n; ++k) ok = ((unsigned char)p[i + k] & 0xc0) == 0x80, cp = cp << 6 | (p[i + k] & 0x3f);
        static const uint32_t least[] = {0, 0, 0x80, 0x800, 0x10000};
        const bool whole = ok && cp >= least[n] && cp <= 0x10ffff && (cp < 0xd800 || cp >= 0xe000);
        const bool shown = whole && cp >= 0x20 && (cp < 0x7f || cp >= 0xa0) && cp != 0x61c && (cp < 0x200e || cp > 0x200f) && (cp < 0x2028 || cp > 0x202e)
                           && (cp < 0x2066 || cp > 0x2069);
        if (shown) s.append(p, i, n);
        else s += '?';
        i += whole ? n : 1;
    }
    if (s.size() > 400) {
        size_t cut = s.size() - 400;
        while (((unsigned char)s[cut] & 0xc0) == 0x80) ++cut;
        s = "..." + s.substr(cut);
    }
    static thread_local char b[512];
    snprintf(b, sizeof b, "%s: %s", why, s.c_str());
    return b;
}

// The VAC check's limit. A drive that never answers holds a file call for good, so the check runs on a thread of its own and
// the game's start waits kVacMs for it in all; past that it isn't known, which refuses. Whatever a thread left in such a call
// uses is its own (VacRun, Places), and what it finds later is dropped.
#ifdef _WIN32
using PathText = std::wstring;
#else
using PathText = std::string;
#endif
using VacClock = std::chrono::steady_clock;
constexpr auto kPlaceLimit = std::chrono::milliseconds(3000), kVacLimit = std::chrono::milliseconds(10000);
constexpr size_t kPlaceThreads = 32;
struct VacOver {};
struct VacRun {
    std::mutex mx;
    std::condition_variable cv;
    enum { waiting, taken, done } state = waiting;
    bool over = false;            // the caller has gone on without it
    bool left = false;            // a thread of its stays in a call
    bool refuses = false;
    char why[640]{};
    std::string at;               // where it is, for the refusal
    std::vector<PathText> silent;  // places that didn't answer, those of an earlier check too
};
static thread_local VacRun* t_vac;  // null: on the caller's thread, no limit
static void vac_at(const std::string& place) {
    if (!t_vac) return;
    std::lock_guard l(t_vac->mx);
    if (t_vac->over) throw VacOver{};
    t_vac->at = place;
}
// The places a check reads, asked side by side: each has kPlaceLimit to answer from when it is asked.
struct Places {
    struct Place {
        PathText path;
        bool own;  // the game's or Steam's own: silent, nothing is known
        std::function<void(Places&)> ask;
        VacClock::time_point since{};
        enum { unasked, asked, answered } state = unasked;
    };
    std::mutex mx;
    std::condition_variable cv;
    std::deque<Place> all;
    size_t next = 0, live = 0, answers = 0;
    bool over = false, failed = false;
    std::vector<PathText> before;  // silent in an earlier check: not waited for again
    std::vector<PathText> dead;    // answered that it is offline, only Steam's list names it
    void add(PathText path, bool own, std::function<void(Places&)> ask) {
        std::lock_guard l(mx);
        if (!over) all.push_back({std::move(path), own, std::move(ask)});
    }
    void pass(PathText path) {
        std::lock_guard l(mx);
        if (!over) dead.push_back(std::move(path));
    }
    void work() {
        std::unique_lock l(mx);
        while (!over && next < all.size()) {
            Place& p = all[next++];
            p.since = VacClock::now(), p.state = Place::asked;
            if (std::find(before.begin(), before.end(), p.path) != before.end()) {
                p.since -= kPlaceLimit;
                continue;
            }
            l.unlock();
            bool ok = true;
            try {
                p.ask(*this);
            } catch (...) {
                ok = false;
            }
            l.lock();
            p.state = Place::answered, ++answers, failed = failed || !ok;
        }
        --live;
        cv.notify_all();
    }
};
// Asks them all: nullptr with the silent ones only Steam's list names in passed, else why nothing is known, with where.
static const char* ask_places(const std::shared_ptr<Places>& p, std::vector<PathText>& passed, PathText& where) {
    if (t_vac) p->before = t_vac->silent;
    std::vector<std::thread> threads;
    const char* why = nullptr;
    bool stuck;
    {
        std::unique_lock l(p->mx);
        size_t seen = 0;
        auto moved = VacClock::now();
        for (;;) {
            const auto now = VacClock::now();
            const bool more = p->next < p->all.size();
            const bool busy = std::any_of(p->all.begin(), p->all.end(), [&](const Places::Place& x) { return x.state == Places::Place::asked && now - x.since < kPlaceLimit; });
            if (!more && !busy) break;
            if (p->next + p->answers != seen) seen = p->next + p->answers, moved = now;
            if (more && now - moved >= kPlaceLimit) break;
            if (more && p->live < kPlaceThreads && (!p->live || now - moved >= std::chrono::milliseconds(2))) {
                ++p->live;
                try {
                    threads.emplace_back([p] { p->work(); });
                } catch (...) {
                    --p->live;
                    if (!p->live) break;
                }
            }
            p->cv.wait_for(l, std::chrono::milliseconds(more ? 2 : 20));
        }
        p->over = true, passed.insert(passed.end(), p->dead.begin(), p->dead.end());
        stuck = p->live;
        if (p->failed) why = "VAC: Steam's files couldn't be checked";
        for (auto& x : p->all) {
            if (x.state == Places::Place::answered) continue;
            const bool silent = x.state == Places::Place::asked;
            if (silent) passed.push_back(x.path);
            if (!why && (x.own || !silent)) why = x.own ? "VAC: a folder of the game or of Steam didn't answer" : "VAC: a Steam library's folders couldn't all be asked", where = x.path;
        }
    }
    for (auto& t : threads)
#ifdef _WIN32
        t.detach();  // each holds the module; its end takes the loader lock, which nothing here waits for
#else
        stuck ? t.detach() : t.join();
#endif
    if (t_vac) {
        std::lock_guard l(t_vac->mx);
        for (auto& x : passed)
            if (std::find(t_vac->silent.begin(), t_vac->silent.end(), x) == t_vac->silent.end()) t_vac->silent.push_back(x);
        t_vac->left = t_vac->left || stuck;
    }
    return why;
}
// check(run) on a thread of its own, within what is left of the process's kVacLimit. ended: it answered in time, its notes
// are the caller's. pin: keeps this module for a thread that stays behind. here: check on this thread, where a new one
// can't start (the loader lock held): no limit there.
template <class Check, class Pin> static const char* vac_limited(const std::shared_ptr<VacRun>& run, Check check, Pin pin, bool here, bool& ended, bool& inlined) {
    static std::mutex& mx = *new std::mutex;
    static std::vector<PathText>& silent = *new std::vector<PathText>;
    static VacClock::duration spent{};
    std::lock_guard one(mx);
    run->silent = silent;
    ended = inlined = true;
    if (here) return check();
    const auto start = VacClock::now();
    std::thread t;
#ifndef _WIN32
    sigset_t all, old;  // the game's signal handlers never run on it
    sigfillset(&all), pthread_sigmask(SIG_SETMASK, &all, &old);
#endif
    try {
        t = std::thread([run, check] {
            {
                std::lock_guard l(run->mx);
                if (run->state != VacRun::waiting) return;
                run->state = VacRun::taken;
            }
            t_vac = run.get();
            const char* why = check();
            t_vac = nullptr;
            std::lock_guard l(run->mx);
            run->refuses = why, snprintf(run->why, sizeof run->why, "%s", why ? why : ""), run->state = VacRun::done;
            run->cv.notify_all();
        });
    } catch (...) {
    }
#ifndef _WIN32
    pthread_sigmask(SIG_SETMASK, &old, nullptr);
#endif
    if (!t.joinable()) return check();
    std::unique_lock l(run->mx);
    run->cv.wait_for(l, std::chrono::seconds(2), [&] { return run->state != VacRun::waiting; });
    if (run->state == VacRun::waiting) {  // another thread holds the loader lock, and may wait for this one
        run->state = VacRun::taken;
        l.unlock();
        pin();
        t.detach();
        return check();
    }
    inlined = false;
    ended = run->cv.wait_until(l, start + kVacLimit - spent, [&] { return run->state == VacRun::done; });
    run->over = !ended;
    spent += VacClock::now() - start;
    if (ended) silent = run->silent;
    static thread_local char text[640];
    snprintf(text, sizeof text, "%s", ended ? run->why : with_path("VAC: a folder didn't answer in time", run->at));
    const bool refuses = !ended || run->refuses, stays = !ended || run->left;
    l.unlock();
    if (stays) pin();
#ifdef _WIN32
    t.detach();
#else
    ended ? t.join() : t.detach();
#endif
    return refuses ? text : nullptr;
}

// The stamp lines sig= covers, as ScsKiller.Signed writes them: exe_size=, exe_time=, arm= when it is there, then pid= and
// pid_time= when pid= is there, then risk= when it is there, then the others, the traversal_ lines (traversal_lines), shaders= and out=.
inline std::wstring signed_stamp(const std::wstring& size, const std::wstring& time, const std::wstring& pid, const std::wstring& pid_time, const std::wstring& risk,
                                 const std::wstring& vendor = L"", const std::wstring& overlay = L"", const std::wstring& play_s = L"", const std::wstring& tag = L"",
                                 const std::wstring& traversal = L"", const std::wstring& arm = L"", const std::wstring& shaders = L"",
                                 const std::wstring& out = L"") {
    std::wstring s = L"exe_size=" + size + L"\r\nexe_time=" + time + L"\r\n";
    if (!arm.empty()) s += L"arm=" + arm + L"\r\n";
    if (!pid.empty()) s += L"pid=" + pid + L"\r\npid_time=" + pid_time + L"\r\n";
    if (!risk.empty()) s += L"risk=" + risk + L"\r\n";
    if (!vendor.empty()) s += L"vendor=" + vendor + L"\r\n";
    if (!overlay.empty()) s += L"overlay=" + overlay + L"\r\n";
    if (!play_s.empty()) s += L"ab_play_s=" + play_s + L"\r\n";
    if (!tag.empty()) s += L"ab_tag=" + tag + L"\r\n";
    s += traversal;
    if (!shaders.empty()) s += L"shaders=" + shaders + L"\r\n";
    return out.empty() ? s : s + L"out=" + out + L"\r\n";
}

// traversal.h's keys, in the order ScsKiller.TraversalKeys writes them: sig= covers their lines, so a hand edit can't turn the
// fix on. get(key): the ini's value, "" without the line.
template <class Get> std::wstring traversal_lines(Get get) {
    static const wchar_t* const keys[] = {L"suballocate", L"buffers", L"textures", L"upload", L"readback", L"uav_buffers", L"uav_textures", L"reuse_frames",
                                          L"reuse_ms", L"heap_mb", L"spare_heaps", L"max_pool_mb", L"max_resource_mb", L"probe_ms", L"dred", L"zeroed", L"zeroed_textures",
                                          L"zeroed_upload", L"zeroed_reuse", L"copy_high", L"test_budget_mb"};
    std::wstring s;
    for (auto* k : keys) {
        const std::wstring key = std::wstring(L"traversal_") + k, v = get(key.c_str());
        if (!v.empty()) s += key + L"=" + v + L"\r\n";
    }
    return s;
}

// arm=: 32 lower-case hex characters (ScsKiller.Arm), the nonce the recorder folder's arms\<folder key> holds while
// SCSKiller keeps the recorder in that folder. A removal deletes that file, so an ini put back after it no longer matches.
inline bool arm_well_formed(const std::wstring& arm) {
    if (arm.size() != 32) return false;
    for (wchar_t c : arm)
        if (!(c >= L'0' && c <= L'9') && !(c >= L'a' && c <= L'f')) return false;
    return true;
}

// The first line of an arms\ file's bytes.
inline std::wstring arm_line(const std::string& bytes) {
    std::wstring w;
    for (char c : bytes) {
        if (c == '\r' || c == '\n') break;
        w += (wchar_t)(unsigned char)c;
    }
    return w;
}

// risk= is either missing, or 1 together with pid=.
inline bool risk_well_formed(const std::wstring& pid, const std::wstring& risk) { return risk.empty() || (!pid.empty() && risk == L"1"); }

// The verdict from what the checks found, in their order: a Riot Games install, the markers in the folders up to the install
// root ("name (where)"; {"?"} when one couldn't be listed whole) with found_why the reason for the first, the anti-cheat client
// modules loaded, vac_now's reason ("VAC: ..." when Steam's files couldn't tell). Without risk the first finding refuses.
// Under risk a definite finding admits and goes to seen as the log lists it; what couldn't be inspected refuses as without risk.
inline const char* decide(bool risk, bool riot, const std::vector<std::string>& found, const char* found_why, const std::vector<std::string>& loaded, const char* vac,
                          std::string& seen) {
    if (!risk) return riot ? "Riot Games install" : !found.empty() ? found_why : !loaded.empty() ? "anti-cheat client loaded" : vac;
    if (!found.empty() && found[0] == "?") return found_why;
    if (vac && !strncmp(vac, "VAC:", 4)) return vac;
    for (auto& m : found) seen += (seen.empty() ? "" : ", ") + m;
    for (auto& m : loaded) seen += (seen.empty() ? "" : ", ") + m + " loaded";
    if (riot) seen += (seen.empty() ? "" : ", ") + std::string("Riot Games install");
    if (vac) seen += (seen.empty() ? "" : ", ") + std::string("VAC");
    if (seen.empty()) seen = "none at the first device";
    return nullptr;
}

// The key's value in scskiller.cfg's bytes, read as GetPrivateProfileStringW reads an ANSI file: the first [scskiller]
// section, the key's first line, trimmed, quotes stripped. A file whose lines the two could split differently (a CR without
// LF, a NUL, a section header other than [scskiller] exactly, or two of them) reads as empty: not signed.
inline std::wstring ini_value(const std::string& bytes, const wchar_t* key) {
    if (bytes.find('\0') != std::string::npos) return L"";
    for (size_t cr = bytes.find('\r'); cr != std::string::npos; cr = bytes.find('\r', cr + 1))
        if (cr + 1 == bytes.size() || bytes[cr + 1] != '\n') return L"";
    std::wstring text(bytes.size(), L'\0');
#ifdef _WIN32
    const int n = bytes.empty() ? 0 : MultiByteToWideChar(CP_ACP, 0, bytes.data(), (int)bytes.size(), text.data(), (int)text.size());
#else
    // the app writes it as UTF-8: bytes that aren't read as empty
    const int n = from_utf8(bytes, text) ? (int)text.size() : 0;
#endif
    text.resize(n > 0 ? n : 0);
    const auto trim = [](const std::wstring& s) {
        const size_t a = s.find_first_not_of(L" \t\r"), b = s.find_last_not_of(L" \t\r");
        return a == std::wstring::npos ? std::wstring() : s.substr(a, b - a + 1);
    };
    int sections = 0;
    for (size_t at = 0; at <= text.size();) {
        const size_t end = text.find(L'\n', at);
        const std::wstring line = trim(text.substr(at, end == std::wstring::npos ? std::wstring::npos : end - at));
        at = end == std::wstring::npos ? text.size() + 1 : end + 1;
        if (!line.empty() && line[0] == L'[' && (_wcsicmp(line.c_str(), L"[scskiller]") || ++sections > 1)) return L"";
    }
    bool in = false;
    for (size_t at = 0; at <= text.size();) {
        const size_t end = text.find(L'\n', at);
        std::wstring line = text.substr(at, end == std::wstring::npos ? std::wstring::npos : end - at);
        at = end == std::wstring::npos ? text.size() + 1 : end + 1;
        if (!line.empty() && line.back() == L'\r') line.pop_back();
        line = trim(line);
        if (!line.empty() && line[0] == L'[') {
            if (in) break;
            in = !_wcsicmp(line.c_str(), L"[scskiller]");
            continue;
        }
        const size_t eq = line.find(L'=');
        if (!in || line.empty() || line[0] == L';' || eq == std::wstring::npos || _wcsicmp(trim(line.substr(0, eq)).c_str(), key)) continue;
        std::wstring v = trim(line.substr(eq + 1));
        if (v.size() >= 2 && (v[0] == L'"' || v[0] == L'\'') && v.back() == v[0]) v = v.substr(1, v.size() - 2);
        return v;
    }
    return L"";
}

// The anti-cheat markers of the admission's folder listings (admit.h, admit_posix.h).
static const wchar_t* const kAntiCheatMarkers[] = {  // GameFiles.Markers; "*x": a name ending in x
    L"EasyAntiCheat", L"EasyAntiCheat_EOS", L"start_protected_game.exe", L"EasyAntiCheat_EOS_Setup.exe", L"EasyAntiCheat_Setup.exe",
    L"BattlEye", L"BEService.exe", L"BEService_x64.exe", L"BELauncher.exe", L"BEClient_x64.dll", L"BEClient.dll",
    L"EAAntiCheat.Installer.exe", L"GameGuard", L"XIGNCODE", L"nProtect", L"randgrid.sys", L"NCGuardSDK", L"NCGuard", L"AntiCheatExpert",
    L"AceAntibotClient", L"TP3Helper.exe", L"SGuard", L"SGuard64.exe", L"SGuardSvc64.exe", L"ACE-Base64.dll", L"ACE-Base.dat",
    L"ACE-Setup64.exe", L"ACE-Service64.exe", L"ACE-ATS64.dll", L"ACE-CSI64.dll", L"ACE-DFS64.dll", L"TenProtect", L"TesSafe.sys",
    L"HoYoKProtect.sys", L"mhypbase.dll", L"mhyprot.sys", L"mhyprot2.sys", L"mhyprot3.sys", L"ACE-BASE.sys",
    L"GenshinImpact.exe", L"YuanShen.exe", L"StarRail.exe", L"ZenlessZoneZero.exe", L"BH3.exe", L"HYP.exe", L"HYPHelper.exe",
    L"HYPWorker.exe", L"EAAntiCheat.GameServiceLauncher.exe", L"EAAntiCheat.GameServiceLauncher.dll", L"vgk.sys", L"vgc.exe",
    L"VALORANT.exe", L"VALORANT-Win64-Shipping.exe", L"League of Legends.exe", L"LeagueClient.exe", L"LeagueClientUx.exe",
    L"LeagueClientUxRender.exe", L"LoR.exe", L"Lion-Win64-Shipping.exe", L"RiotClientServices.exe", L"RiotClientUx.exe",
    L"RiotClientUxRender.exe",
    L"NeacClient.exe", L"NeacSafe64.sys", L"NeacSafe64_ex.sys",
    L"NEP2.dll", L"NEPCleaner.exe",
    L"BlackCall.aes", L"BlackCall64.aes", L"BlackCat64.sys", L"HShield", L"PunkBuster", L"PnkBstrA.exe", L"pbsvc.exe", L"pbsv.dll",
    L"equ8_conf.json", L".build.info", L".product.db", L"Warframe.x64.exe", L"ONCE_HUMAN.exe",
    L"Marvel-Win64-Shipping.exe", L"Marvel-Win64-Test.exe", L"Marvel.exe", L"MarvelRivals_Launcher.exe", L"FragPunk.exe", L"nshm.exe",
    L"NarakaBladepoint.exe", L"wwm.exe", L"Discovery.exe", L"Discovery-e.exe", L"Discovery-d.exe", L"DungeonCrawler.exe", L"ModernWarfare.exe", L"cod.exe",
    L"forzahorizon5.exe", L"forzahorizon6.exe",
    L"PathOfExile.exe", L"PathOfExile_x64.exe", L"PathOfExileSteam.exe", L"PathOfExile_x64Steam.exe", L"PathOfExileEGS.exe",
    L"PathOfExile_x64EGS.exe", L"PathOfExile_KG.exe", L"PathOfExile_x64_KG.exe",
    L"RobloxPlayerBeta.exe", L"RobloxPlayerBeta.dll", L"RobloxPlayerLauncher.exe", L"RobloxPlayerInstaller.exe",
    L"arbiter.dll", L"gameguard.des", L"DenuvoAC", L"denuvo-anti-cheat.sys", L"denuvo-anti-cheat-runtime.dll",
    L"denuvo-anti-cheat-update-service.exe", L"Denuvo Anti-Cheat Installer.exe", L"Elytra", L"Elytra.exe", L"Elytra-Setup.exe", L"*.xem", L"*_BE.exe"};
static const size_t kEasyAntiCheatMarkers = 5;  // the list's first entries

static std::string lower_az(std::string s) {
    for (auto& c : s)
        if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
    return s;
}

// A text VDF as Steam writes it (libraryfolders.vdf, appmanifest_*.acf): quoted strings with backslash escapes and braces,
// nothing else. A node is a "key" "value" pair or a "key" { ... } object, in file order with duplicate keys kept.
struct Vdf {
    std::string key, value;
    bool object = false;
    std::vector<Vdf> kids;
};

static void vdf_space(const std::string& t, size_t& i) {
    while (i < t.size() && (t[i] == ' ' || t[i] == '\t' || t[i] == '\r' || t[i] == '\n')) ++i;
}

static bool vdf_string(const std::string& t, size_t& i, std::string& s) {
    if (i >= t.size() || t[i] != '"') return false;
    s.clear();
    for (++i; i < t.size() && t[i]; ++i) {
        if (t[i] == '"') return ++i, true;
        if (t[i] != '\\') { s += t[i]; continue; }
        if (++i >= t.size() || !t[i]) return false;
        s += t[i] == 'n' ? '\n' : t[i] == 't' ? '\t' : t[i] == 'r' ? '\r' : t[i];
    }
    return false;
}

// The pairs up to the end of the text (depth 0) or the object's closing brace.
static bool vdf_pairs(const std::string& t, size_t& i, std::vector<Vdf>& out, int depth) {
    for (;;) {
        vdf_space(t, i);
        if (i >= t.size()) return !depth;
        if (t[i] == '}') return depth && (++i, true);
        Vdf n;
        if (!vdf_string(t, i, n.key)) return false;
        vdf_space(t, i);
        if (i < t.size() && t[i] == '{') {
            if (depth >= 32) return false;
            n.object = true, ++i;
            if (!vdf_pairs(t, i, n.kids, depth + 1)) return false;
        } else if (!vdf_string(t, i, n.value)) return false;
        out.push_back(std::move(n));
    }
}

// The file's one top-level object, named root (any case of A-Z): false when the text isn't that.
static bool vdf_root(const std::string& t, const char* root, Vdf& top) {
    std::vector<Vdf> all;
    size_t i = 0;
    if (!vdf_pairs(t, i, all, 0) || all.size() != 1 || !all[0].object || lower_az(all[0].key) != root) return false;
    top = std::move(all[0]);
    return true;
}

// The one string value of key directly in o (any case of A-Z): false when it is missing, an object or there twice.
static bool vdf_one(const Vdf& o, const char* key, std::string& v) {
    int n = 0;
    for (auto& k : o.kids) {
        if (lower_az(k.key) != key) continue;
        if (k.object || n++) return false;
        v = k.value;
    }
    return n == 1;
}

static bool all_digits(const std::string& s) { return !s.empty() && s.find_first_not_of("0123456789") == std::string::npos; }

// A Steam manifest's claim on its folder: 2 when it has bytes there (SizeOnDisk) and is fully installed (StateFlags 4), 1 with
// bytes otherwise, 0 without. A pack or licence that installs into another app's folder writes SizeOnDisk 0.
static int folder_claim(const Vdf& app) {
    std::string s, f;
    if (!vdf_one(app, "sizeondisk", s) || !all_digits(s) || s.find_first_not_of('0') == std::string::npos) return 0;
    return vdf_one(app, "stateflags", f) && all_digits(f) && f.size() <= 10 && (strtoull(f.c_str(), nullptr, 10) & 4) ? 2 : 1;
}

// Several Steam apps' manifests name the game's folder (claims: each one's folder_claim): apps becomes the one with bytes in
// it, fully installed, when it is the only one with bytes and vac_of clears every other. Else the refusal.
template <class VacOf>
static const char* folder_owner(std::vector<uint32_t>& apps, const std::vector<int>& claims, const VacOf& vac_of) {
    const char* const two = "VAC: two Steam manifests name the game's folder";
    size_t own = apps.size();
    for (size_t i = 0; i < apps.size(); ++i) {
        if (!claims[i]) continue;
        if (own < apps.size()) return two;
        own = i;
    }
    if (own == apps.size() || claims[own] != 2) return two;
    for (size_t i = 0; i < apps.size(); ++i)
        if (i != own && vac_of(apps[i])) return two;
    apps = {apps[own]};
    return nullptr;
}

static const uint32_t kValveVac[] = {10, 80, 240, 300, 320, 440, 500, 550, 570, 730, 4000, 1422450};  // Games.Vac.Valve
// vac_of's findings that Steam has no info about the app, compared by address
static const char kVacNoSteam[] = "VAC: Steam's folder is unknown";
static const char kVacNoAppinfo[] = "VAC: Steam has no appinfo.vdf";
static const char kVacNoAppinfoInstalled[] = "VAC: Steam has no appinfo.vdf";  // beside a library, or a link to nowhere: named_vac refuses it
static const char kVacNotListed[] = "VAC: the game isn't in Steam's appinfo.vdf";
static const char kVacNoInfo[] = "VAC: Steam has no info about the game";
// A steam_appid.txt naming an app Steam doesn't know (Games.Vac.Named): no Steam data names the game as VAC, it records. One
// appinfo.vdf lists without its info is refused, but a risk session may record it. An installed Steam without appinfo.vdf
// can't say, and refuses.
static const char* named_vac(const char* why) {
    if (why == kVacNoSteam || why == kVacNoAppinfo || why == kVacNotListed) return nullptr;
    return why == kVacNoInfo ? "VAC (Steam has no info about the app steam_appid.txt names)" : why;
}

// A binary KeyValues object (appinfo.vdf's app entries), walked with every read bounded: keys are inline names (v28) or
// u32 indexes into the file's string table (v29). Finds root/[appinfo/]common and its category object. False: malformed.
struct Kv {
    const std::string& b;
    size_t at;
    const std::vector<std::string>* names;  // v29's string table; null: v28
    bool common = false, category = false, vac = false;
    bool key(std::string& out) {
        if (names) {
            uint32_t i;
            if (at + 4 > b.size()) return false;
            memcpy(&i, b.data() + at, 4), at += 4;
            if (i >= names->size()) return false;
            return out = (*names)[i], true;
        }
        size_t z = b.find('\0', at);
        if (z == std::string::npos) return false;
        return out = b.substr(at, z - at), at = z + 1, true;
    }
    // path: 0 root, 1 appinfo, 2 common, 3 common/category, 4 anything else
    bool object(int path, int depth) {
        if (depth > 32) return false;
        for (;;) {
            if (at >= b.size()) return false;
            uint8_t t = (uint8_t)b[at++];
            if (t == 8) return true;
            std::string k;
            if (!key(k)) return false;
            if (path == 3 && !_stricmp(k.c_str(), "category_8")) vac = true;
            switch (t) {
            case 0: {
                int sub = path <= 1 && !_stricmp(k.c_str(), "common") ? 2 : path == 0 && !_stricmp(k.c_str(), "appinfo") ? 1
                        : path == 2 && !_stricmp(k.c_str(), "category") ? 3 : 4;
                if (sub == 2) common = true;
                if (sub == 3) category = true;
                if (!object(sub, depth + 1)) return false;
                break;
            }
            case 1: {
                size_t z = b.find('\0', at);
                if (z == std::string::npos) return false;
                at = z + 1;
                break;
            }
            case 2: case 3: case 4: case 6: at += 4; break;
            case 7: case 10: at += 8; break;
            default: return false;
            }
            if (at > b.size()) return false;
        }
    }
};

// vac_of's verdict on an app's binary KeyValues at entry[at] (names: its key table, null: inline keys) and info state.
static const char* vac_verdict(const std::string& entry, size_t at, const std::vector<std::string>* names, uint32_t state) {
    Kv kv{entry, at, names};
    if (!kv.object(0, 0)) return "VAC: the game's entry in appinfo.vdf is damaged";
    if (!kv.common) return kVacNoInfo;
    if (kv.vac) return "VAC (Steam marks the game)";
    if (!kv.category && state != 2) return kVacNoInfo;
    return nullptr;
}

// The least size of an appinfo.vdf entry: its 60-byte head and the KeyValues' end. A smaller one is a wiped size field.
static const uint32_t kAppInfoMinEntry = 61;

// shard_find's findings: no shard is there; some aren't (Steam writes none for a shard without apps) and no other lists the
// app; the set reads but the app's entry in it doesn't
static const char kNoShards[] = "VAC: Steam has no app info shards";
static const char kNoShardLists[] = "VAC: Steam has no app info shard that lists the game";
static const char kShardEntryDamaged[] = "VAC: the game's entry in Steam's app info shards is damaged";

// The shard Steam keeps an app in: MurmurHash3's 32-bit finalizer (Games.SteamSource.ShardOf). Measured, not documented: it
// only ever narrows what an unread shard could hold.
static uint32_t shard_of(uint32_t h) {
    h ^= h >> 16, h *= 0x85ebca6b, h ^= h >> 13, h *= 0xc2b2ae35;
    return (h ^ h >> 16) & 0xff;
}

struct ShardSet {
    const char* why = nullptr;  // the set isn't whole: the first unread shard's reason, one that doesn't exist last
    bool unread[256] = {};
};

// The app's entry in the 256 shards that replace appinfo.vdf (Games.SteamSource.Shards, same layout and checks): open(i)
// opens appinfo_<i as 2 hex digits>.vdf, null when it can't. Each shard is read whole once, then parsed, and every one is
// checked. Found (nullptr): kv is its binary KeyValues, names its shard's key table, state 2 when Steam has its info, else 1.
// Not in a whole set: kVacNotListed. Listed twice or oversized: kShardEntryDamaged. No shard there: kNoShards. In a set with
// unread shards an app is found only in its own shard, every entry read being in its own, else set.why.
template <class Open> const char* shard_find(uint32_t app, Open open, std::string& kv, std::vector<std::string>& names, uint32_t& state, ShardSet& set) {
    static const char kUnread[] = "VAC: Steam's app info shards can't be read", kDamaged[] = "VAC: Steam's app info shards are damaged";
    kv.clear(), names.clear(), set = {};
    int found = 0, missing = 0;
    bool oversized = false, placed = true;  // placed: every entry read is in the shard shard_of names
    const auto shard = [&](int i) -> const char* {
        errno = 0;
        FILE* f = open(i);
        if (!f) return errno == ENOENT ? missing++, kNoShardLists : kUnread;
        std::string b, again;
        long flen = -1;
        // read twice: a shard Steam rewrites in place meanwhile can't mix two writes
        const bool read = !fseek(f, 0, SEEK_END) && (flen = ftell(f)) >= 44 && flen <= (192l << 20) + 44 && !fseek(f, 0, SEEK_SET)
                          && (b.resize((size_t)flen), fread(&b[0], 1, b.size(), f) == b.size()) && !fseek(f, 0, SEEK_SET)
                          && (again.resize(b.size()), fread(&again[0], 1, again.size(), f) == again.size()) && fgetc(f) == EOF && again == b;
        fclose(f);
        if (!read) return flen > (192l << 20) + 44 ? kDamaged : kUnread;
        uint32_t h[11];
        memcpy(h, b.data(), 44);
        if (h[0] != 0x0756442A) return "VAC: Steam's app info shards aren't understood";
        // magic, universe, shard, count, apps, index bytes, keys, key bytes, data bytes, 8 more bytes
        if (h[2] != (uint32_t)i || h[3] != 256 || 44ull + h[5] + h[7] + h[8] != b.size() || h[4] > h[5] / 80 || h[6] > h[7] || h[5] > (64u << 20) || h[7] > (64u << 20))
            return kDamaged;
        // index records: u32 app, payload offset, payload size, 50 bytes (byte 20: 0 when Steam has the info), u32 n, n u32s,
        // 13 bytes, a NUL-terminated string
        const size_t end = 44 + (size_t)h[5], data = end + h[7];
        size_t at = 44, off = 0, size = 0;
        int here = 0;
        bool each = true;
        uint8_t flag = 0;
        for (uint32_t n = 0; n < h[4]; n++) {
            uint32_t r[3], extra;
            if (end - at < 66) return kDamaged;
            memcpy(r, b.data() + at, 12), memcpy(&extra, b.data() + at + 62, 4);
            if (r[2] < 20 || (uint64_t)r[1] + r[2] > h[8] || extra > h[5] / 4 || end - at - 66 < 4ull * extra + 14) return kDamaged;
            const size_t z = b.find('\0', at + 66 + 4 * (size_t)extra + 13);
            if (z == std::string::npos || z >= end) return kDamaged;
            if (r[0] == app) here++, off = r[1], size = r[2], flag = (uint8_t)b[at + 32];
            each = each && shard_of(r[0]) == (uint32_t)i;
            at = z + 1;
        }
        if (at != end) return kDamaged;
        size_t keys = 0;
        std::vector<std::string> table;
        for (size_t p = end; p < data; keys++) {
            const size_t z = b.find('\0', p);
            if (z == std::string::npos || z >= data) return kDamaged;
            if (here) table.push_back(b.substr(p, z - p));
            p = z + 1;
        }
        if (keys != h[6]) return kDamaged;
        placed = placed && each;
        if (here) {
            found += here;
            oversized = size > (16u << 20);
            if (!oversized) kv = b.substr(data + off + 20, size - 20);
            names.swap(table), state = flag ? 1 : 2;
        }
        return nullptr;
    };
    for (int i = 0; i < 256; i++)
        if (const char* why = shard(i)) {
            set.unread[i] = true;
            if (!set.why || set.why == kNoShardLists) set.why = why;
        }
    if (missing == 256) return kNoShards;
    if (found > 1 || oversized) return kv.clear(), names.clear(), kShardEntryDamaged;
    if (set.why && !(found && placed)) return kv.clear(), names.clear(), set.why;
    return found ? nullptr : kVacNotListed;
}

// The latest modification time of all 256 shards in whole seconds (Games.SteamSource.LegacyNewer): mtime(i, t) is false
// when shard i has none. INT64_MAX then, as a shard without a time can't be shown older than appinfo.vdf.
template <class Mtime> int64_t shards_newest(Mtime mtime) {
    int64_t newest = INT64_MIN;
    for (int i = 0; i < 256; i++) {
        int64_t t = 0;
        if (!mtime(i, t)) return INT64_MAX;
        if (t > newest) newest = t;
    }
    return newest;
}
// A manifest that can't be read as one folder and app: the app its file names (0: none, or it says another), why, its path.
struct UnreadManifest {
    uint32_t app;
    const char* why;
    std::string path;
    UnreadManifest(uint32_t named, uint32_t said, const char* why, std::string path) : app(said && said != named ? 0 : named), why(why), path(std::move(path)) {}
};

// Every shard read has a time and one is as late as legacy, an appinfo.vdf's: an older Steam put back writes that file and
// leaves the shards behind.
template <class Mtime> bool shards_as_late(const ShardSet& set, int64_t legacy, Mtime mtime) {
    int64_t newest = INT64_MIN;
    for (int i = 0; i < 256; i++) {
        int64_t t = 0;
        if (set.unread[i]) continue;
        if (!mtime(i, t)) return false;
        if (t > newest) newest = t;
    }
    return newest >= legacy;
}

// The binding's refusal (admit.h's bound_here): the cfg names another process.
static const char* const kBoundElsewhere = "bound to another process";
// How long a successor's recorder waits for the app's handover (ScsKiller.HandoverCap): the app decides within 8 s.
static const unsigned kHandoverCapMs = 10000;

// ScsKiller.HandoverFile's note, "<pid> <pid_time> <app pid> <app's creation time>", names the binding pid and at; app and
// app_at: the app that wrote it.
inline bool handover_names(const std::string& note, uint64_t pid, uint64_t at, uint64_t& app, uint64_t& app_at) {
    unsigned long long p, t, a, b;
    char end;
    if (sscanf(note.c_str(), "%llu %llu %llu %llu%c", &p, &t, &a, &b, &end) != 4) return false;
    app = a, app_at = b;
    return p == pid && t == at;
}

// A successor's wait for its handover: while why is the binding's refusal and due() holds (the note names the binding, its app
// runs), again(why) every 25 ms, the verdict on a changed cfg (why while it is unchanged), until one isn't the binding's or
// cap_ms pass. Once due() fails, again() once more: the app may have signed this process's cfg and named it in the note since.
template <class Due, class Again> const char* handover_wait(const char* why, Due due, Again again, unsigned cap_ms) {
    const auto end = std::chrono::steady_clock::now() + std::chrono::milliseconds(cap_ms);
    while (why && !strcmp(why, kBoundElsewhere) && std::chrono::steady_clock::now() < end) {
        if (!due()) return again(why);
        std::this_thread::sleep_for(std::chrono::milliseconds(25));
        why = again(why);
    }
    return why;
}

#ifdef _WIN32
static uint64_t created_of(HANDLE h) {
    FILETIME c, x1, x2, x3;
    return GetProcessTimes(h, &c, &x1, &x2, &x3) ? (uint64_t)c.dwHighDateTime << 32 | c.dwLowDateTime : 0;
}
// The process pid runs, created at at (FILETIME, UTC).
static bool process_runs(uint64_t pid, uint64_t at) {
    HANDLE h = pid && pid <= MAXDWORD ? OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, (DWORD)pid) : nullptr;
    const bool runs = h && created_of(h) == at && WaitForSingleObject(h, 0) == WAIT_TIMEOUT;
    if (h) CloseHandle(h);
    return runs;
}
// This thread holds the loader lock (the PEB's LoaderLock); unknown counts as held.
static bool under_loader_lock() {
#ifdef _WIN64
    void* cs = *(void* const*)((const uint8_t*)__readgsqword(0x60) + 0x110);
#else
    void* cs = *(void* const*)((const uint8_t*)__readfsdword(0x30) + 0xa0);
#endif
    using Locked = BOOL(NTAPI*)(void*);
    // no static, here and in the other loader lookups: its guard held across a loader call can deadlock
    const auto locked = (Locked)GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlIsCriticalSectionLockedByThread");
    return !locked || !cs || locked(cs);
}
// The pid of h's parent as it was at h's start; 0 when it can't be read.

static uint64_t parent_of(HANDLE h) {
    struct Basic {
        LONG status;
        void* peb;
        ULONG_PTR affinity;
        LONG priority;
        ULONG_PTR pid, parent;
    } b{};
    using Query = LONG(WINAPI*)(HANDLE, int, void*, ULONG, ULONG*);
    const auto query = (Query)GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtQueryInformationProcess");
    ULONG n = 0;
    return query && query(h, 0 /* ProcessBasicInformation */, &b, sizeof b, &n) >= 0 ? b.parent : 0;
}
// The process pid, created at at, started this one, directly or through up to 3 between: each still running and created
// before the one it started (a pid reused since can't pass).
static bool descends_from(uint64_t pid, uint64_t at) {
    HANDLE h = GetCurrentProcess();
    uint64_t made = created_of(h);
    bool yes = false;
    for (int step = 0; step < 4 && made; ++step) {
        const uint64_t up = parent_of(h);
        if (h != GetCurrentProcess()) CloseHandle(h);
        h = up && up <= MAXDWORD ? OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, (DWORD)up) : nullptr;
        const uint64_t t = h ? created_of(h) : 0;
        if (!t || t >= made) break;
        if (up == pid) {
            yes = t == at;
            break;
        }
        made = t;
    }
    if (h && h != GetCurrentProcess()) CloseHandle(h);
    return yes;
}
#endif
