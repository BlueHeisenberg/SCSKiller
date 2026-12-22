// scskiller_warm9: the DirectX 9 warm, through DXVK (x86 and x64 builds: a game's own bitness, whose driver cache it fills).
// NVIDIA's DirectX 9 driver keeps no shader cache (measured); its Vulkan driver keeps one keyed on the exe's file name. A
// DirectX 9 game SCSKiller compiles runs on DXVK's d3d9.dll beside its exe (Dx9/DxvkD3D9.cs), and this exe, staged under the
// game's exe name beside the same d3d9.dll, creates each of the game's shaders through it (scskiller_gen.db: 'B' blobs, then
// '7' items, u32 stage (1 VS, 2 PS) + sha1[20], Dx9/Dx9Plan.cs) and draws once with each, so DXVK builds its Vulkan pipeline
// libraries (DXVK 3.2.1: a shader's library is queued to its workers when it is created, and a draw that uses it before they
// got to it builds it at once) and the driver caches them under the game's name, as it does DXVK's own cache files. A batch
// is created whole before its draws, so the workers build it in parallel.
// The draw is a degenerate triangle on a 64x64 target: no pixel is shaded, and a D3D9 program has no unbounded loop (loop
// and rep counts are integer constants, at most 255), so nothing of the game's code runs for long.
//
// scskiller_warm9 <workdir> <game exe file name> --d3d9 <DXVK d3d9.dll> [--dxvk-conf <file>] [--start N] [--skip i,j,...]
//                 [--stop-event <name>] [--adapter-luid <hex>] [--priority below|idle] [--out <file>] [--err <file>]
// The other options of scskiller_warm (Warmer.cs passes them all) are read and ignored. Output: scskiller_warm's JSON lines
// (stage, start, progress, done, error, exit), so the app drives it as it drives scskiller_warm.
// The parent stages itself as <exe>, the DLL as d3d9.dll and dxvk.conf in a new work\stage-<pid>-<n>\ folder and runs the
// staged copy (--child). A child that dies or hangs mid-batch is run again from the batch's start one shader at a time; the
// shader it dies on then is skipped (driverSkipped) and the next child goes on past it. A 32-bit child ends after 16384
// shaders and the next one goes on: DXVK keeps every library it built, and Borderlands 2's 60,000 don't fit in its memory.
#define NOMINMAX
#include <windows.h>
#include <d3d9.h>
#include <fcntl.h>
#include <io.h>
#include <algorithm>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <initializer_list>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace {

void emit(const char* fmt, ...) {
    va_list a;
    va_start(a, fmt);
    vfprintf(stdout, fmt, a);
    va_end(a);
    fputc('\n', stdout);
    fflush(stdout);
}

void err_printf(const wchar_t* fmt, ...) {
    va_list a;
    va_start(a, fmt);
    vfwprintf(stderr, fmt, a);
    va_end(a);
    fflush(stderr);
}

std::string utf8(const std::wstring& w) {
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s(n > 0 ? n : 0, '\0');
    if (n > 0) WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), s.data(), n, nullptr, nullptr);
    return s;
}

std::string json(const std::wstring& w) {
    std::string s = utf8(w), o = "\"";
    for (unsigned char c : s) {
        if (c == '"' || c == '\\') o += '\\', o += (char)c;
        else if (c < 0x20) {
            char b[8];
            snprintf(b, sizeof b, "\\u%04x", c);
            o += b;
        } else o += (char)c;
    }
    return o + "\"";
}

int fail(const std::wstring& msg) { return emit("{\"event\":\"error\",\"message\":%s}", json(msg).c_str()), 1; }

std::wstring quoted(const std::wstring& a) {
    if (!a.empty() && a.find_first_of(L" \t\"") == std::wstring::npos) return a;
    std::wstring o = L"\"";
    for (size_t i = 0; i < a.size(); ++i) {
        size_t bs = 0;
        while (i < a.size() && a[i] == L'\\') ++bs, ++i;
        if (i == a.size()) { o.append(bs * 2, L'\\'); break; }
        if (a[i] == L'"') o.append(bs * 2 + 1, L'\\');
        else o.append(bs, L'\\');
        o += a[i];
    }
    return o + L"\"";
}

struct Opts {
    std::wstring d3d9, conf, stop_event, adapter;
    long long start = 0, careful_to = -1, failed_base = 0, skipped_base = 0;
    bool idle = false, quiet_start = false;
    std::unordered_set<long long> skip;
};

bool parse(int argc, wchar_t** argv, int first, Opts& o) {
    for (int i = first; i < argc; i += 2) {
        if (i + 1 >= argc || wcsncmp(argv[i], L"--", 2)) return false;
        std::wstring k = argv[i], v = argv[i + 1];
        if (k == L"--d3d9") o.d3d9 = v;
        else if (k == L"--dxvk-conf") o.conf = v;
        else if (k == L"--stop-event") o.stop_event = v;
        else if (k == L"--adapter-luid") o.adapter = v;
        else if (k == L"--priority") o.idle = v == L"idle";
        else if (k == L"--start") o.start = _wtoi64(v.c_str());
        else if (k == L"--careful-to") o.careful_to = _wtoi64(v.c_str());
        else if (k == L"--failed-base") o.failed_base = _wtoi64(v.c_str());
        else if (k == L"--skipped-base") o.skipped_base = _wtoi64(v.c_str());
        else if (k == L"--quiet-start") o.quiet_start = v == L"1";
        else if (k == L"--skip")
            for (const wchar_t* p = v.c_str(); *p;) {
                wchar_t* e = nullptr;
                long long n = wcstoll(p, &e, 10);
                if (e == p) return false;
                o.skip.insert(n);
                p = *e == L',' ? e + 1 : e;
            }
        // every other scskiller_warm option (threads, memory, keys, passes, stage path, ...) has no meaning here
    }
    return o.start >= 0;
}

// What the child shows its parent: the item it is on, where its batch started, how far it got with the failed and skipped
// counts there, and that it printed its last line.
struct Shared {
    volatile LONG64 at, batch, done, failed, skipped;
    volatile LONG final, more;
};

std::wstring shared_name(DWORD parent) { return L"Local\\scskiller_warm9_" + std::to_wstring(parent); }

Shared* map_shared(DWORD parent, bool create, HANDLE* h) {
    *h = create ? CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(Shared), shared_name(parent).c_str())
                : OpenFileMappingW(FILE_MAP_WRITE, FALSE, shared_name(parent).c_str());
    return *h ? (Shared*)MapViewOfFile(*h, FILE_MAP_WRITE, 0, 0, sizeof(Shared)) : nullptr;
}

// --- the child ---

struct Item { uint32_t stage; std::string sha; };

// proxy.cpp's db format: u8 tag, u32 length, payload. 'B': sha1[20] + bytes. '7': u32 stage + sha1[20].
bool load_db(const std::wstring& path, std::unordered_map<std::string, std::string>& blobs, std::vector<Item>& items) {
    FILE* f = _wfopen(path.c_str(), L"rb");
    if (!f) return false;
    std::vector<char> buf;
    for (;;) {
        unsigned char hd[5];
        size_t n = fread(hd, 1, 5, f);
        if (n == 0) break;
        if (n != 5) return fclose(f), false;
        uint32_t len;
        memcpy(&len, hd + 1, 4);
        if (len > (64u << 20)) return fclose(f), false;
        buf.resize(len);
        if (len && fread(buf.data(), 1, len, f) != len) return fclose(f), false;
        if (hd[0] == 'B' && len > 20) blobs.emplace(std::string(buf.data(), 20), std::string(buf.data() + 20, len - 20));
        else if (hd[0] == '7' && len == 24) {
            uint32_t stage;
            memcpy(&stage, buf.data(), 4);
            items.push_back({stage, std::string(buf.data() + 4, 20)});
        }
    }
    fclose(f);
    return true;
}

// Partner programs, hand-assembled: a stage the item doesn't have. ps_3_0 pairs only with vs_3_0 (D3D9's rule), the rest with
// vs_1_1 / ps_2_0. Each writes the position or colour and nothing else.
const DWORD kVs11[] = {0xFFFE0101, 0x0000001F, 0x80000000, 0x900F0000,                    // dcl_position v0
                       0x00000001, 0xC00F0000, 0x90E40000, 0x0000FFFF};                   // mov oPos, v0
const DWORD kVs30[] = {0xFFFE0300, 0x0200001F, 0x80000000, 0x900F0000,                    // dcl_position v0
                       0x0200001F, 0x80000000, 0xE00F0000,                                 // dcl_position o0
                       0x02000001, 0xE00F0000, 0x90E40000, 0x0000FFFF};                   // mov o0, v0
const DWORD kPs20[] = {0xFFFF0200, 0x05000051, 0xA00F0000, 0, 0, 0, 0x3F800000,           // def c0, 0, 0, 0, 1
                       0x02000001, 0x800F0800, 0xA0E40000, 0x0000FFFF};                   // mov oC0, c0
const DWORD kPs30[] = {0xFFFF0300, 0x05000051, 0xA00F0000, 0, 0, 0, 0x3F800000,           // def c0, 0, 0, 0, 1
                       0x02000001, 0x800F0800, 0xA0E40000, 0x0000FFFF};                   // mov oC0, c0

bool sm3(const std::string& b) { return b.size() >= 4 && (unsigned char)b[1] == 3; }   // the version token's major

LRESULT CALLBACK wndproc(HWND h, UINT m, WPARAM w, LPARAM l) { return DefWindowProcW(h, m, w, l); }

int child(DWORD parent, const Opts& o) {
    HANDLE mh;
    Shared* sh = map_shared(parent, false, &mh);
    if (!sh) return fail(L"the parent's shared state can't be opened (error " + std::to_wstring(GetLastError()) + L")");
    sh->at = -1;
    sh->batch = o.start;
    sh->done = o.start;
    sh->failed = o.failed_base;
    sh->skipped = o.skipped_base;
    wchar_t self[MAX_PATH];
    GetModuleFileNameW(nullptr, self, MAX_PATH);
    std::wstring dir = self, exe;
    exe = dir.substr(dir.find_last_of(L'\\') + 1);
    dir.resize(dir.find_last_of(L'\\') + 1);

    std::unordered_map<std::string, std::string> blobs;
    std::vector<Item> items;
    if (!load_db(dir + L"scskiller_gen.db", blobs, items)) return fail(L"the plan's scskiller_gen.db can't be read");
    const long long total = (long long)items.size();

    HMODULE dll = LoadLibraryExW((dir + L"d3d9.dll").c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!dll) return fail(L"the staged d3d9.dll (DXVK) didn't load (error " + std::to_wstring(GetLastError()) + L")");
    using Create9 = IDirect3D9*(WINAPI*)(UINT);
    using Create9Ex = HRESULT(WINAPI*)(UINT, IDirect3D9Ex**);
    auto create = (Create9)(void*)GetProcAddress(dll, "Direct3DCreate9");
    auto create_ex = (Create9Ex)(void*)GetProcAddress(dll, "Direct3DCreate9Ex");
    if (!create) return fail(L"the staged d3d9.dll has no Direct3DCreate9");

    WNDCLASSW wc = {};
    wc.lpfnWndProc = wndproc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"scskiller_warm9";
    RegisterClassW(&wc);
    HWND wnd = CreateWindowExW(0, wc.lpszClassName, L"scskiller_warm9", WS_POPUP, 0, 0, 64, 64, nullptr, nullptr, wc.hInstance, nullptr);
    if (!wnd) return fail(L"the warm's window couldn't be made (error " + std::to_wstring(GetLastError()) + L")");

    // the adapter the app named (its LUID), else the first; a plain IDirect3D9 as most games make, an Ex one only to read LUIDs
    UINT adapter = D3DADAPTER_DEFAULT;
    IDirect3D9* d3d = nullptr;
    if (!o.adapter.empty() && create_ex) {
        IDirect3D9Ex* ex = nullptr;
        unsigned long long want = wcstoull(o.adapter.c_str(), nullptr, 16);
        if (SUCCEEDED(create_ex(D3D_SDK_VERSION, &ex)) && ex) {
            for (UINT i = 0, n = ex->GetAdapterCount(); i < n; ++i) {
                LUID l = {};
                if (SUCCEEDED(ex->GetAdapterLUID(i, &l)) && (((unsigned long long)(uint32_t)l.HighPart << 32) | l.LowPart) == want) adapter = i;
            }
            ex->Release();
        }
    }
    d3d = create(D3D_SDK_VERSION);
    if (!d3d) return fail(L"Direct3DCreate9 failed: DXVK found no Vulkan device (see the stage's *_d3d9.log)");
    D3DADAPTER_IDENTIFIER9 id = {};
    d3d->GetAdapterIdentifier(adapter, 0, &id);
    wchar_t desc[512] = {};
    MultiByteToWideChar(CP_ACP, 0, id.Description, -1, desc, 511);

    D3DPRESENT_PARAMETERS pp = {};
    pp.BackBufferWidth = 64, pp.BackBufferHeight = 64, pp.BackBufferFormat = D3DFMT_X8R8G8B8, pp.BackBufferCount = 1;
    pp.SwapEffect = D3DSWAPEFFECT_DISCARD, pp.hDeviceWindow = wnd, pp.Windowed = TRUE;
    pp.EnableAutoDepthStencil = TRUE, pp.AutoDepthStencilFormat = D3DFMT_D24S8;
    IDirect3DDevice9* dev = nullptr;
    HRESULT hr = E_FAIL;
    for (DWORD vp : {(DWORD)D3DCREATE_HARDWARE_VERTEXPROCESSING, (DWORD)D3DCREATE_MIXED_VERTEXPROCESSING})
        if (SUCCEEDED(hr = d3d->CreateDevice(adapter, D3DDEVTYPE_HAL, wnd, vp | D3DCREATE_FPU_PRESERVE, &pp, &dev))) break;
    if (!dev) return fail(L"CreateDevice failed (0x" + std::to_wstring((unsigned)hr) + L")");

    if (!o.quiet_start) emit("{\"event\":\"start\",\"total\":%lld,\"adapter\":%s,\"exe\":%s}", total, json(desc).c_str(), json(exe).c_str());

    IDirect3DVertexShader9 *vs11 = nullptr, *vs30 = nullptr;
    IDirect3DPixelShader9 *ps20 = nullptr, *ps30 = nullptr;
    dev->CreateVertexShader(kVs11, &vs11), dev->CreateVertexShader(kVs30, &vs30);
    dev->CreatePixelShader(kPs20, &ps20), dev->CreatePixelShader(kPs30, &ps30);
    const D3DVERTEXELEMENT9 el[] = {{0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0}, D3DDECL_END()};
    IDirect3DVertexDeclaration9* decl = nullptr;
    dev->CreateVertexDeclaration(el, &decl);
    IDirect3DQuery9* q = nullptr;
    dev->CreateQuery(D3DQUERYTYPE_EVENT, &q);
    if (!vs11 || !vs30 || !ps20 || !ps30 || !decl || !q) return fail(L"the warm's own shaders or queries couldn't be made through DXVK");
    dev->SetVertexDeclaration(decl);
    dev->SetRenderState(D3DRS_CULLMODE, D3DCULL_NONE);
    dev->SetRenderState(D3DRS_ZENABLE, D3DZB_FALSE);
    const float tri[12] = {};   // three points at the origin with w 0: clipped away, so no pixel is shaded

    HANDLE stop = o.stop_event.empty() ? nullptr : OpenEventW(SYNCHRONIZE, FALSE, o.stop_event.c_str());
    const ULONGLONG t0 = GetTickCount64();
    ULONGLONG printed = 0;
    long long failed = o.failed_base, skipped = o.skipped_base, i = o.start;
    bool stopped = false;
    // a draw builds the shader's library on DXVK's submission thread at the latest; the event query returns once that thread
    // and the GPU went past it. A driver that hangs in a build never lets it return: the parent ends this process then
    auto wait_idle = [&] {
        if (FAILED(q->Issue(D3DISSUE_END))) return;
        for (ULONGLONG t = GetTickCount64(); q->GetData(nullptr, 0, D3DGETDATA_FLUSH) == S_FALSE;)
            if (GetTickCount64() - t > 1) Sleep(1);
    };
    // The whole batch is created first: DXVK queues each shader's library to its compiler threads as it is made, so they
    // build the batch side by side on the CPU's cores. Each draw then finds its library built, or waits for it (or builds it,
    // when no worker got to it yet). A draw straight after each create had DXVK's submission thread build them one by one.
    const long long batch_size = 256, child_size = sizeof(void*) == 4 ? 16384 : total;
    struct Draw { IDirect3DVertexShader9* vs; IDirect3DPixelShader9* ps; };
    while (i < total && i - o.start < child_size) {
        if (stop && WaitForSingleObject(stop, 0) == WAIT_OBJECT_0) { stopped = true; break; }
        const long long end = std::min(total, i < o.careful_to ? i + 1 : i + batch_size);
        sh->batch = i;
        std::vector<IUnknown*> made;
        std::vector<Draw> draws;
        for (long long k = i; k < end; ++k) {
            sh->at = k;
            if (o.skip.count(k)) { ++skipped; continue; }
            auto b = blobs.find(items[k].sha);
            if (b == blobs.end() || b->second.size() < 8 || (b->second.size() & 3)) { ++failed; continue; }
            const DWORD* code = (const DWORD*)b->second.data();
            if (items[k].stage == 1) {
                IDirect3DVertexShader9* s = nullptr;
                if (FAILED(dev->CreateVertexShader(code, &s)) || !s) { ++failed; continue; }
                made.push_back(s);
                draws.push_back({s, sm3(b->second) ? ps30 : ps20});
            } else {
                IDirect3DPixelShader9* s = nullptr;
                if (FAILED(dev->CreatePixelShader(code, &s)) || !s) { ++failed; continue; }
                made.push_back(s);
                draws.push_back({sm3(b->second) ? vs30 : vs11, s});
            }
        }
        // sh->at stays on the batch's last item: a crash or hang from here on may be any of its shaders' (a worker's build or
        // the submission thread's), so the parent retries the whole batch one at a time
        for (const Draw& d : draws) {
            dev->SetVertexShader(d.vs);
            dev->SetPixelShader(d.ps);
            dev->BeginScene();
            dev->DrawPrimitiveUP(D3DPT_TRIANGLELIST, 1, tri, 4 * sizeof(float));
            dev->EndScene();
        }
        wait_idle();
        dev->SetVertexShader(nullptr), dev->SetPixelShader(nullptr);
        for (auto* s : made) s->Release();
        i = end;
        sh->failed = failed;
        sh->skipped = skipped;
        MemoryBarrier();
        sh->done = i;
        ULONGLONG now = GetTickCount64();
        if (now - printed >= 500 || i == total) {
            printed = now;
            emit("{\"event\":\"progress\",\"done\":%lld,\"total\":%lld,\"failed\":%lld,\"driverSkipped\":%lld,\"rate\":%.1f}", i, total, failed, skipped,
                 (i - o.start) * 1000.0 / std::max<ULONGLONG>(1, now - t0));
        }
    }
    const bool more = i < total && !stopped;   // the next child's: its done line is the last
    if (!more) emit("{\"event\":\"done\",\"done\":%lld,\"total\":%lld,\"failed\":%lld,\"driverSkipped\":%lld,\"seconds\":%.1f,\"stopped\":%s,\"crashed\":[]}", i, total, failed,
         skipped, (GetTickCount64() - t0) / 1000.0, stopped ? "true" : "false");
    sh->more = more;
    sh->final = 1;
    // DXVK stops its workers and the driver writes its cache as the device goes
    q->Release(), decl->Release(), vs11->Release(), vs30->Release(), ps20->Release(), ps30->Release();
    dev->Release(), d3d->Release();
    DestroyWindow(wnd);
    if (stop) CloseHandle(stop);
    UnmapViewOfFile((void*)sh), CloseHandle(mh);
    return 0;
}

// --- the parent ---

int parent(int argc, wchar_t** argv) {
    Opts o;
    if (argc < 3 || !parse(argc, argv, 3, o) || o.d3d9.empty()) {
        fputs("usage: scskiller_warm9 <workdir> <game exe file name> --d3d9 <DXVK d3d9.dll> [--dxvk-conf <file>] [--start N] [--skip i,j,...]\n"
              "                       [--stop-event <name>] [--adapter-luid <hex>] [--priority below|idle] [--out <file>] [--err <file>]\n", stderr);
        return fail(L"bad arguments");
    }
    std::wstring work = argv[1], exe = argv[2];
    if (work.back() != L'\\' && work.back() != L'/') work += L'\\';
    DWORD at = GetFileAttributesW(work.c_str());
    if (at == INVALID_FILE_ATTRIBUTES || !(at & FILE_ATTRIBUTE_DIRECTORY) || exe.find_first_of(L"\\/") != std::wstring::npos)
        return fail(L"workdir not found or exe is not a file name");
    std::wstring stage;
    for (int n = 1; n < 10000 && stage.empty(); ++n) {
        std::wstring d = work + L"stage-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(n) + L"\\";
        if (CreateDirectoryW(d.c_str(), nullptr)) stage = d;
        else if (GetLastError() != ERROR_ALREADY_EXISTS) break;
    }
    if (stage.empty()) return fail(L"can't create a staging folder in " + work);
    emit("{\"event\":\"stage\",\"stage\":%s}", json(stage.substr(0, stage.size() - 1)).c_str());

    wchar_t self[MAX_PATH];
    GetModuleFileNameW(nullptr, self, MAX_PATH);
    std::vector<std::wstring> staged;
    auto put = [&](const std::wstring& from, const std::wstring& name, bool link) {
        std::wstring to = stage + name;
        if (!(link && CreateHardLinkW(to.c_str(), from.c_str(), nullptr)) && !CopyFileW(from.c_str(), to.c_str(), TRUE)) return false;
        staged.push_back(to);
        return true;
    };
    struct Unstage {
        std::vector<std::wstring>* files;
        ~Unstage() {
            for (auto& f : *files) SetFileAttributesW(f.c_str(), FILE_ATTRIBUTE_NORMAL), DeleteFileW(f.c_str());
        }
    } unstage{&staged};
    if (!put(self, exe, false) || !put(o.d3d9, L"d3d9.dll", false) || !put(work + L"scskiller_gen.db", L"scskiller_gen.db", true) ||
        (!o.conf.empty() && !put(o.conf, L"dxvk.conf", false)))
        return fail(L"staging into " + stage + L" failed (error " + std::to_wstring(GetLastError()) + L")");

    HANDLE mh;
    const DWORD me = GetCurrentProcessId();
    Shared* sh = map_shared(me, true, &mh);
    if (!sh) return fail(L"shared state setup failed");
    wchar_t lim[16] = {};
    // a draw that builds nothing for this long: the driver hangs on the shader (the device's creation counts in the first)
    const ULONGLONG hang_ms = 1000ull * (GetEnvironmentVariableW(L"SCSKILLER_WARM_STUCK_S", lim, 16) ? std::max(10, _wtoi(lim)) : 120);
    long long start = o.start, careful_to = o.careful_to, failed_base = 0, skipped_base = 0;
    std::unordered_set<long long> skip = o.skip;
    bool first = true;
    for (int restarts = 0;; ++restarts) {
        sh->at = -1;
        sh->batch = start;
        sh->done = start;
        sh->failed = failed_base;
        sh->skipped = skipped_base;
        sh->final = 0;
        sh->more = 0;
        std::wstring args = L"--child " + std::to_wstring(me) + L" --start " + std::to_wstring(start) + L" --careful-to " + std::to_wstring(careful_to) +
                            L" --failed-base " + std::to_wstring(failed_base) + L" --skipped-base " + std::to_wstring(skipped_base) +
                            L" --quiet-start " + (first ? L"0" : L"1");
        if (!o.stop_event.empty()) args += L" --stop-event " + quoted(o.stop_event);
        if (!o.adapter.empty()) args += L" --adapter-luid " + quoted(o.adapter);
        if (!skip.empty()) {
            std::wstring s;
            for (long long k : skip) s += (s.empty() ? L"" : L",") + std::to_wstring(k);
            args += L" --skip " + s;
        }
        std::wstring cmd = quoted(stage + exe) + L" " + args;
        STARTUPINFOW si = {};
        si.cb = sizeof si;
        si.dwFlags = STARTF_USESTDHANDLES;
        si.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE), si.hStdError = GetStdHandle(STD_ERROR_HANDLE);
        si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
        for (HANDLE h : {si.hStdOutput, si.hStdError}) SetHandleInformation(h, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);
        PROCESS_INFORMATION pi = {};
        fflush(stdout);
        if (!CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, TRUE, o.idle ? IDLE_PRIORITY_CLASS : BELOW_NORMAL_PRIORITY_CLASS, nullptr, stage.c_str(), &si, &pi))
            return fail(L"launching the staged exe failed (error " + std::to_wstring(GetLastError()) + L")");
        first = false;
        LONG64 seen_at = -2, seen_done = -1;
        ULONGLONG moved = GetTickCount64();
        bool hung = false;
        while (WaitForSingleObject(pi.hProcess, 100) == WAIT_TIMEOUT) {
            if (sh->at != seen_at || sh->done != seen_done) seen_at = sh->at, seen_done = sh->done, moved = GetTickCount64();
            // a batch's builds take seconds: one that hasn't ended for this long has a build the driver never finishes
            if (!sh->final && GetTickCount64() - moved > hang_ms) {
                TerminateProcess(pi.hProcess, 3), hung = true;
                WaitForSingleObject(pi.hProcess, 5000);
                break;
            }
        }
        DWORD code = 1;
        GetExitCodeProcess(pi.hProcess, &code);
        CloseHandle(pi.hProcess), CloseHandle(pi.hThread);
        if (sh->final && sh->more) {
            start = sh->done, failed_base = sh->failed, skipped_base = sh->skipped;
            --restarts;   // not a crash
            continue;
        }
        if (sh->final) return code > 3 ? 0 : (int)code;   // a crash after its last line is in teardown: its line stands
        if (sh->at < 0) {
            wchar_t hex[16];
            swprintf(hex, 16, L"0x%08X", (unsigned)code);
            return fail(std::wstring(L"the warm process ended before its first shader (exit code ") + hex + L"), see the stage's scskiller_warm9 and *_d3d9.log files");
        }
        if (restarts >= 50) return fail(L"the warm process died 50 times: the driver keeps failing on this game's shaders");
        const long long culprit = sh->at, batch = sh->batch;
        // the counts of what it went past: a new child counts from its start on
        failed_base = sh->failed, skipped_base = sh->skipped;
        if (batch < careful_to && culprit == batch) {
            // one shader at a time and it died on this one: skipped from now on, counted as the driver's skip
            skip.insert(culprit);
            ++skipped_base;
            err_printf(L"item %lld %ls the driver: skipped\n", culprit, hung ? L"hung" : L"crashed");
            start = culprit + 1;
        } else {
            // somewhere in the batch: again from its start, one at a time up to where it died
            careful_to = std::max(careful_to, std::max(culprit, sh->batch + 1) + 1);
            start = batch;
            err_printf(L"the warm process %ls in items %lld-%lld: again one at a time\n", hung ? L"hung" : L"died", batch, culprit);
        }
    }
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc >= 3 && !wcscmp(argv[1], L"--child")) {
        Opts o;
        return parse(argc, argv, 3, o) ? child((DWORD)wcstoul(argv[2], nullptr, 10), o) : fail(L"bad child arguments");
    }
    bool out = false;
    int code = -1;
    for (int fd : {1, 2})
        for (int i = 3; code < 0 && i + 1 < argc; i += 2) {
            if (wcscmp(argv[i], fd == 1 ? L"--out" : L"--err")) continue;
            SECURITY_ATTRIBUTES sa = {sizeof sa, nullptr, TRUE};
            HANDLE h = CreateFileW(argv[i + 1], GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, &sa, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (h == INVALID_HANDLE_VALUE) {
                code = fail(std::wstring(L"can't create ") + argv[i + 1] + L" (error " + std::to_wstring(GetLastError()) + L")");
                break;
            }
            SetStdHandle(fd == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE, h);
            FILE* s = fd == 1 ? stdout : stderr;
            _dup2(_open_osfhandle((intptr_t)h, _O_WRONLY), _fileno(s));
            out = out || fd == 1;
        }
    if (code < 0) code = parent(argc, argv);
    if (out) emit("{\"event\":\"exit\",\"code\":%d}", code);
    return code;
}
