using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SCSKiller.Core.Carved;
using SCSKiller.Core.Games;
using SCSKiller.Core.Unity;

namespace SCSKiller.Core.Dx9;

/// <summary>DirectX 9 games, whatever their engine (<see cref="Dx9Engines"/> names it for the label): every Direct3D 9
/// program (<see cref="Dx9Bytecode"/>) stored in the install, raw (<see cref="Dx9Carver"/>) or inside a compressed
/// container (<see cref="Dx9Unpack"/>) or an Evolution Engine pack (<see cref="EvolutionCache"/>), and a Unity build's d3d9
/// shader segments (<see cref="UnityReader.D3D9Segments"/>).
/// The exe and the game's own DLLs are read too: DirectX 9 games often link fxc's headers.
/// A DirectX 9 game compiles on NVIDIA through DXVK (<see cref="DxvkD3D9"/>), whose Vulkan pipeline libraries the driver
/// caches by exe name: NVIDIA's own DirectX 9 driver keeps no shader cache (measured, Planner.Dx9AmdReason).
/// EngineInfo: Family "DirectX 9", Version the engine's name, GraphicsApi "D3D9", or "D3D9 (DXVK)" once a DXVK d3d9.dll
/// is beside the exe. A game whose files hold no program it can read is left to the other readers when DXVK runs it (its
/// Vulkan recording is the carver's "Vulkan (DXVK)"), else is unsupported with <see cref="NoShaders"/>.</summary>
public sealed class Dx9Reader : IEngineReader
{
    public const string Family = "DirectX 9", Platform = "D3D9";
    public const string Api = "D3D9", ApiDxvk = "D3D9 (DXVK)";
    public const string NoShaders = "no DirectX 9 shaders in its files: it builds them while it runs";

    /// <summary>A scan's quick look stops once it found this many programs, or read <see cref="DetectBudget"/>.</summary>
    const int DetectEnough = 16;
    const long DetectBudget = 512L << 20;
    /// <summary>Files are read in windows this large, each overlapping the last by the longest program.</summary>
    const int Window = 32 << 20;
    /// <summary>What one file's containers may decode to in all.</summary>
    const long DecodeBudget = 4L << 30;

    public sealed record Loc(string Path, string? Container, long Offset, int Size);

    /// <summary>Where each program was found, per game id, from the last Index (in memory only, as CarvedReader's).</summary>
    readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, Loc>> located = new();

    public static bool Is(EngineInfo? e) => e?.Family == Family;

    /// <summary>3: a Source game's shaders of many combinations, up to <see cref="Dx9Plan.MaxShaders"/>. 2: big Unreal Engine 3 chunks read in parts, and the containers that don't decode listed (ShaderIndex.Unread).</summary>
    public int ReaderVersion(EngineInfo engine) => 3;

    public EngineInfo? Detect(Game game)
    {
        if (!Directory.Exists(game.InstallDir) || ApiOf(game) is not { } api) return null;
        var found = 0;
        var read = Walk(game, detect: true, (_, _, _, _, _) => found++, () => found >= DetectEnough, default);
        // the quick look stopped at its budget: the rest may hold them all, in a pack bigger than the files read first (The
        // Darkness II's are past 512 MB of smaller files). Read once per build: Detect's result is kept until the install changes
        if (found == 0 && read >= DetectBudget) Walk(game, detect: false, (_, _, _, _, _) => found++, () => found > 0, default);
        // run by a DXVK and nothing to compile from its files: the Vulkan recording route (the carver's answer) is the game's;
        // a game that also runs DirectX 10 or 11 with none: the carver's answer too
        var newer = AlsoNewer(game);
        if (found == 0 && (api == ApiDxvk || newer != null)) return null;
        return new EngineInfo(Family, Dx9Engines.Name(game), null, api, false, found == 0 ? NoShaders : null) { Note = newer is { } n ? BothNote(n) : null };
    }

    /// <summary>The page's line for a game <see cref="AlsoNewer"/> takes, <paramref name="newer"/> its answer.</summary>
    public static string BothNote(string newer) => $"This game also runs on {newer}, which SCSKiller can't compile for a 32-bit game: this "
        + $"compile is for its DirectX 9 mode, so play it with {newer} turned off in its launcher or settings.";

    /// <summary>The later DirectX a 32-bit game also runs on: "DirectX 11" when its exe and its own DLLs beside it import
    /// d3d9.dll and d3d11.dll (Batman: Arkham City's launcher switch), "DirectX 10" with d3d10.dll or d3d10_1.dll instead
    /// (BioShock and BioShock 2, Unreal Engine 2.5). Their compile takes no 32-bit game (ScsKiller.ThirtyTwoBitReason), so
    /// its DirectX 9 mode is the one compiled. Null: a 64-bit game, or one that doesn't run DirectX 9 and a later one.</summary>
    public static string? AlsoNewer(Game game)
    {
        if (!GameFiles.Is32Bit(game.ExePath) || Path.GetDirectoryName(game.ExePath) is not { } dir) return null;
        var dlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> own;
        try { own = GameFiles.EnumerateFiles(dir, "*.dll").Where(p => !NotGameDlls.Any(n => Path.GetFileName(p).StartsWith(n, StringComparison.OrdinalIgnoreCase))).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { own = []; }
        foreach (var p in own.Prepend(game.ExePath))
            try
            {
                dlls.UnionWith(CarvedReader.PeImports(p, out var agility));
                if (agility) return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException) { }
        if (!dlls.Contains("d3d9.dll") || dlls.Contains("d3d12.dll")) return null;
        return dlls.Contains("d3d11.dll") ? "DirectX 11" : dlls.Contains("d3d10.dll") || dlls.Contains("d3d10_1.dll") ? "DirectX 10" : null;
    }

    /// <summary>"D3D9" for a game that runs on Direct3D 9 (CarvedReader.Api, or a Unity build's list), also a 32-bit one that
    /// runs DirectX 10 or 11 too (<see cref="AlsoNewer"/>), "D3D9 (DXVK)" when a DXVK d3d9.dll is beside its exe; null for any
    /// other API (D3D9On12 is DirectX 12's).</summary>
    public static string? ApiOf(Game game)
    {
        if (Dx9Games.SourceBin(game.ExePath) != null || Dx9Games.IsTerraria(game.ExePath)) return DxvkBeside(game.ExePath) ? ApiDxvk : Api;
        string api;
        try { api = UnityReader.OldDx9Data(game) != null ? Api : UnityReader.Find(game) != null ? new UnityReader().Detect(game)?.GraphicsApi ?? "" : CarvedReader.Api(game); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        var dxvk = DxvkBeside(game.ExePath);
        // a DirectX 10 game's API reads "D3D11 (runs on DirectX 10)" (CarvedReader.Dx10)
        var newer = (api is "D3D11" or "D3D10" or CarvedReader.Dx10) && AlsoNewer(game) != null;
        return api.StartsWith(Api, StringComparison.Ordinal) || api == "Vulkan (DXVK)" && dxvk || newer ? dxvk ? ApiDxvk : Api : null;
    }

    /// <summary>A DXVK d3d9.dll where <paramref name="exe"/> loads it from (<see cref="Dx9Games.DllDir"/>): the game's own, the
    /// player's or <see cref="DxvkD3D9"/>'s.</summary>
    public static bool DxvkBeside(string exe)
    {
        if (Path.GetDirectoryName(exe) is not { Length: > 0 }) return false;
        var dll = DxvkD3D9.Beside(exe);
        return File.Exists(dll) && ReShade.IsDxvk(dll);
    }

    delegate void Hit(string path, string? container, long offset, ReadOnlySpan<byte> bytes, Dx9Bytecode.Program program);

    /// <summary>Why a file whose containers ran past <see cref="DecodeBudget"/> is read in part.</summary>
    public const string OverBudget = "more than 4 GB to decode: the rest isn't read";

    /// <summary>Ends the name of the map with an archive's shaders of many combinations, which <see cref="Dx9Plan.Build"/> may leave out.</summary>
    internal const string Many = "|many";

    public ShaderIndex Index(Game game, EngineInfo engine, IProgress<string>? log, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var locs = new Dictionary<string, Loc>();
        var shaders = new Dictionary<string, ShaderInfo>();
        var perFile = new Dictionary<string, List<string>>();
        var containers = new HashSet<(string, string)>();
        var unread = new Dictionary<string, List<string>>();
        var read = Walk(game, detect: false, (path, container, off, bytes, p) =>
        {
            var sha = Convert.ToHexStringLower(SHA1.HashData(bytes));
            if (locs.Count >= Dx9Plan.MaxShaders && !locs.ContainsKey(sha)) return;
            var from = container?.StartsWith(Dx9Unpack.LzmaMany, StringComparison.Ordinal) == true ? path + Many : path;
            if (!perFile.TryGetValue(from, out var list)) perFile[from] = list = [];
            list.Add(sha);
            if (container != null) containers.Add((path, container));
            if (locs.TryAdd(sha, new Loc(path, container, off, bytes.Length))) shaders[sha] = Dx9Bytecode.Info(p, sha);
        }, () => locs.Count >= Dx9Plan.MaxShaders, ct, (path, why) =>
        {
            if (!unread.TryGetValue(path, out var list)) unread[path] = list = [];
            list.Add(why);
        });

        var maps = new List<ShaderMap>();
        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        foreach (var (path, list) in perFile.OrderBy(p => p.Key, GameFiles.PathOrder))
        {
            var many = path.EndsWith(Many, StringComparison.Ordinal);
            var rel = GameFiles.Rel(game.InstallDir, path);
            if (!many) content.AppendData(Encoding.UTF8.GetBytes(ContentStamps.Of(rel, path)));
            maps.Add(new ShaderMap(CarvedReader.Sha1Hex(rel), rel, Platform, list.Distinct().ToList()));
        }
        located[game.Id] = locs;
        var notRead = unread.OrderBy(u => u.Key, GameFiles.PathOrder).Select(u => new UnreadLibrary(GameFiles.Rel(game.InstallDir, u.Key), Platform, string.Join("; ", u.Value), null)).ToList();
        log?.Report($"{game.Name}: {engine.Version}, {perFile.Keys.Count(p => !p.EndsWith(Many, StringComparison.Ordinal))} files with DirectX 9 shaders ({containers.Count} compressed containers), {read / 1e6:F0} MB read: "
            + $"{shaders.Count} shaders (" + string.Join(", ", shaders.Values.GroupBy(s => s.ShaderModel).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}"))
            + $") ({sw.Elapsed.TotalSeconds:F1}s)" + (notRead.Count == 0 ? "; every container it found decoded"
                : $"; {notRead.Count} files read in part: " + string.Join(", ", notRead.Select(u => $"{u.Library} ({u.Why})"))));
        return new ShaderIndex(shaders.Count == 0 ? ShaderIndex.EmptyContentHash : Convert.ToHexStringLower(content.GetHashAndReset()), [Platform], shaders, maps,
            Unread: notRead.Count == 0 ? null : notRead);
    }

    /// <summary>Reads each program again where the index found it, raw or in its container; one whose bytes changed since (the
    /// game was patched) is skipped and fails at the warm.</summary>
    public void ReadShaders(Game game, EngineInfo engine, IReadOnlySet<string> sha1s, Action<string, byte[]> sink, CancellationToken ct)
    {
        if (!located.TryGetValue(game.Id, out var locs))
        {
            Index(game, engine, null, ct);
            locs = located[game.Id];
        }
        foreach (var group in sha1s.Where(locs.ContainsKey).Select(s => (Sha: s, At: locs[s])).GroupBy(x => (x.At.Path, x.At.Container)))
        {
            ct.ThrowIfCancellationRequested();
            var (path, container) = group.Key;
            try
            {
                if (container == null)
                {
                    using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    foreach (var (sha, at) in group.OrderBy(x => x.At.Offset))
                    {
                        var b = new byte[at.Size];
                        if (RandomAccess.Read(h, b, at.Offset) == b.Length) Sink(sha, b);
                    }
                    continue;
                }
                byte[]? bytes;
                if (ParseUnity(container) is var (node, start, size, seg)) bytes = UnityReader.D3D9Segment(path, node, start, size, seg);
                else
                {
                    using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    bytes = EvolutionCache.ParseId(container) is { } entry ? EvolutionCache.Read(h, entry) : Dx9Unpack.Decode(h, container);
                }
                if (bytes == null) continue;
                foreach (var (sha, at) in group)
                    if (at.Offset + at.Size <= bytes.Length) Sink(sha, bytes.AsSpan((int)at.Offset, at.Size).ToArray());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // gone or locked: those fail at the warm
        }

        void Sink(string sha, byte[] b)
        {
            if (Convert.ToHexStringLower(SHA1.HashData(b)) == sha) sink(sha, b);
        }
    }

    static string UnityId(string? node, long start, long size, int segment) => $"unity|{node}|{start}|{size}|{segment}";

    static (string? Node, long Start, long Size, int Segment)? ParseUnity(string id)
    {
        if (!id.StartsWith("unity|", StringComparison.Ordinal)) return null;
        var parts = id[6..].Split('|');
        if (parts.Length < 4 || !long.TryParse(parts[^3], out var start) || !long.TryParse(parts[^2], out var size) || !int.TryParse(parts[^1], out var seg)) return null;
        var node = string.Join('|', parts[..^3]);
        return (node.Length == 0 ? null : node, start, size, seg);
    }

    /// <summary>A Unity build's data folder: UnityReader's, or one an older player (mainData, before globalgamemanagers) has.</summary>
    static string? UnityData(Game game)
    {
        if (UnityReader.Find(game) is var (_, data)) return data;
        if (UnityReader.OldDx9Data(game) is { } old) return old;
        if (Path.GetDirectoryName(game.ExePath) is not { } dir) return null;
        var own = Path.Combine(dir, Path.GetFileNameWithoutExtension(game.ExePath) + "_Data");
        return Directory.Exists(own) && File.Exists(GameFiles.Find(own, "mainData")) ? own : null;
    }

    /// <summary>Reads the game's programs, calling <paramref name="hit"/> for each; returns the bytes read. Unity's d3d9 segments
    /// first, then the files <see cref="Files"/> orders, each whole with its containers. A scan's quick look
    /// (<paramref name="detect"/>) stops at <paramref name="enough"/> or past <see cref="DetectBudget"/>.</summary>
    static long Walk(Game game, bool detect, Hit hit, Func<bool> enough, CancellationToken ct, Action<string, string>? unread = null)
    {
        long read = 0;
        if (Dx9Games.SourceBin(game.ExePath) != null)   // its .vcs files alone: the rest is maps, models and workshop content
        {
            var any = false;
            using var handles = new Handles();
            read = SourceShaders.Blocks(Path.GetDirectoryName(game.ExePath)!, (archive, off, many) =>
            {
                var id = Dx9Unpack.Id(many ? Dx9Unpack.LzmaMany : Dx9Unpack.Lzma, off);
                if (Dx9Unpack.Decode(handles.Of(archive), id) is { } bytes) any |= Dx9Carver.Carve(bytes, (o, p) => hit(archive, id, o, bytes.AsSpan(o, p.Length), p)) > 0;
            }, enough, ct, unread);
            if (any) return read;   // none: an older .vcs format, read as any other game's files
        }
        if (UnityData(game) is { } data)
            try
            {
                foreach (var (path, node, start, size, seg, bytes) in UnityReader.D3D9Segments(data, ct))
                {
                    var id = UnityId(node, start, size, seg);
                    Dx9Carver.Carve(bytes, (o, p) => hit(path, id, o, bytes.AsSpan(o, p.Length), p));
                    read += bytes.Length;
                    if (enough() || detect && read >= DetectBudget) return read;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }   // its plain files are read below all the same
        var buf = new byte[Window];
        foreach (var f in Files(game))
        {
            if (enough() || detect && read >= DetectBudget) break;
            ct.ThrowIfCancellationRequested();
            try { read += Scan(f, buf, hit, detect ? DetectBudget - read : long.MaxValue, ct, unread); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // gone or locked: skipped
        }
        return read;
    }

    /// <summary>The archives read, each opened once.</summary>
    sealed class Handles : IDisposable
    {
        readonly Dictionary<string, Microsoft.Win32.SafeHandles.SafeFileHandle> open = [];
        public Microsoft.Win32.SafeHandles.SafeFileHandle Of(string path) =>
            open.TryGetValue(path, out var h) ? h : open[path] = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        public void Dispose() { foreach (var h in open.Values) h.Dispose(); }
    }

    /// <summary>One file: its raw programs and its containers', window by window; returns the bytes read. <paramref name="unread"/>
    /// hears why its containers that don't decode don't, and when they ran past <see cref="DecodeBudget"/>.</summary>
    static long Scan(string path, byte[] buf, Hit hit, long budget, CancellationToken ct, Action<string, string>? unread = null)
    {
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = RandomAccess.GetLength(h);
        if (EvolutionCache.TocOf(path) is { } toc) return ScanEvolution(path, h, length, toc, hit, budget, ct);
        if (path.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase))
        {
            if (Dx9Unpack.DecodeXnb(h, length, out var why) is { } xnb)
            {
                var id = Dx9Unpack.Id(Dx9Unpack.Xnb, 0);
                Dx9Carver.Carve(xnb, (o, p) => hit(path, id, o, xnb.AsSpan(o, p.Length), p));
                return length;
            }
            if (why != null) { unread?.Invoke(path, why); return length; }
        }
        var state = new Dx9Unpack.FileState(DecodeBudget);
        long read = 0, rawEnd = 0;
        for (long start = 0; start < length && read < budget;)
        {
            ct.ThrowIfCancellationRequested();
            var n = RandomAccess.Read(h, buf.AsSpan(0, (int)Math.Min(buf.Length, length - start)), start);
            if (n <= 0) break;
            read += n;
            var windowStart = start;
            Dx9Carver.Carve(buf.AsSpan(0, n), (o, p) =>
            {
                var at = windowStart + o;
                if (at < rawEnd) return;   // found in the last window's overlap
                rawEnd = at + p.Length;
                hit(path, null, at, buf.AsSpan(o, p.Length), p);
            });
            Dx9Unpack.Scan(h, length, buf.AsSpan(0, n), windowStart, state,
                (id, bytes) => Dx9Carver.Carve(bytes, (o, p) => hit(path, id, o, bytes.AsSpan(o, p.Length), p)), ct);
            if (start + n >= length) break;
            start += n - Dx9Bytecode.MaxBytes;
        }
        if (unread != null && read >= length)   // the whole file read: a scan's quick look stops early
        {
            foreach (var (why, count) in state.Unread.OrderBy(u => u.Key, StringComparer.Ordinal)) unread(path, $"{count} {why}");
            if (state.OverBudget) unread(path, OverBudget);
        }
        return read;
    }

    /// <summary>An Evolution Engine pack, entry by entry through its table of contents: a raw entry's programs at their offset
    /// in the pack, a compressed one's in its decoded bytes (<see cref="EvolutionCache.Id"/>). Media entries, by name, and the
    /// texture packs aren't read (The Darkness II's hold no program: 2.6 GB); returns the bytes read.</summary>
    static long ScanEvolution(string path, Microsoft.Win32.SafeHandles.SafeFileHandle h, long length, string toc, Hit hit, long budget, CancellationToken ct)
    {
        if (Path.GetFileNameWithoutExtension(path).Contains("Texture", StringComparison.OrdinalIgnoreCase)) return 0;
        long read = 0, decoded = 0;
        foreach (var e in EvolutionCache.Entries(toc, length))
        {
            if (read >= budget || decoded >= DecodeBudget) break;
            ct.ThrowIfCancellationRequested();
            if (Dx9Unpack.Media.Contains(Path.GetExtension(e.Name)) || NotShaders.Contains(Path.GetExtension(e.Name))) continue;
            var bytes = EvolutionCache.Read(h, e);
            read += e.Stored;
            if (bytes == null) continue;
            if (e.Raw)
            {
                Dx9Carver.Carve(bytes, (o, p) => hit(path, null, e.Offset + o, bytes.AsSpan(o, p.Length), p));
                continue;
            }
            decoded += bytes.Length;
            var id = EvolutionCache.Id(e);
            Dx9Carver.Carve(bytes, (o, p) => hit(path, id, o, bytes.AsSpan(o, p.Length), p));
        }
        return read;
    }

    /// <summary>Files that never hold a shader program, by extension.</summary>
    static readonly HashSet<string> NotShaders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdb", ".bk2", ".bik", ".usm", ".mp4", ".webm", ".wem", ".bnk", ".ogg", ".wav", ".mp3", ".fsb", ".xwm", ".awc", ".mkv", ".avi", ".wmv",
        ".flac", ".opus", ".png", ".jpg", ".jpeg", ".dds", ".tga", ".bmp", ".ttf", ".otf", ".tfc", ".wma", ".xwb", ".mov", ".ogv", ".txt",
        ".log", ".ini", ".cfg", ".xml", ".html", ".htm", ".json", ".url", ".ico", ".chm", ".pdf", ".rtf",
    };

    /// <summary>DLLs that aren't the game's renderer (runtimes, middleware, wrappers such as DXVK or ENB): their programs
    /// aren't the game's. By file name prefix.</summary>
    static readonly string[] NotGameDlls = ["d3dx9", "d3dx10", "d3dx11", "d3dcompiler", "d3d8", "d3d9", "d3d10", "d3d11", "d3d12", "dxgi", "xinput", "x3daudio",
        "xaudio", "xapofx", "physx", "nvcuda", "cudart", "binkw", "bink2", "fmod", "openal", "steam_api", "steamclient", "galaxy", "msvc", "vcruntime",
        "mfc", "ucrtbase", "api-ms-", "libcef", "chrome_elf", "libegl", "libglesv2", "dbghelp", "nvapi", "atiadl", "awesomium", "icu", "mono",
        "reshade", "enb", "dinput", "opengl32", "vulkan-1", "sdl", "dsound", "winmm", "version", "discord", "gameoverlay", "eossdk", "eos"];

    /// <summary>Redistributable installers' folders: their DLLs are system runtimes.</summary>
    static readonly string[] RedistFolders = ["_CommonRedist", "Redist", "Redistributables", "DirectX", "DXSETUP", "vcredist", "__Installer", "Installers"];

    /// <summary>The files to read: the shader files <see cref="Dx9Engines.Named"/> names and Source's archives holding .vcs
    /// entries first, then the exe and the game's DLLs, then the rest, smallest first (shader packs are rarely a game's
    /// biggest files).</summary>
    static IEnumerable<string> Files(Game game)
    {
        var root = game.InstallDir;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0, MaxRecursionDepth = 8 };
        List<FileInfo> all;
        try
        {
            all = GameFiles.EnumerateFiles(new DirectoryInfo(root), "*", opts).Where(f => f.Length >= 64 && !NotShaders.Contains(f.Extension)
                && !GameFiles.InWinePrefix(root, game.ExePath, f.FullName) && !InRedist(root, f.FullName)
                && !(f.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) && NotGameDlls.Any(n => f.Name.StartsWith(n, StringComparison.OrdinalIgnoreCase)))).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        var source = Dx9Engines.SourceArchives(root).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool First(FileInfo f) => Dx9Engines.Named(root, f.FullName) || source.Contains(f.FullName);
        static bool Binary(FileInfo f) => f.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);
        return all.Where(First).OrderBy(f => f.FullName, GameFiles.PathOrder)
            .Concat(all.Where(f => !First(f) && Binary(f)).OrderBy(f => f.FullName, GameFiles.PathOrder))
            .Concat(all.Where(f => !First(f) && !Binary(f)).OrderBy(f => f.Length).ThenBy(f => f.FullName, GameFiles.PathOrder))
            .Select(f => f.FullName).Concat(Dx9Games.IsTerraria(game.ExePath) && Dx9Games.XnaFramework() is { } xna ? [xna] : []);
    }

    static bool InRedist(string root, string path) =>
        Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[..^1]
            .Any(d => RedistFolders.Any(r => d.Equals(r, StringComparison.OrdinalIgnoreCase)));
}
