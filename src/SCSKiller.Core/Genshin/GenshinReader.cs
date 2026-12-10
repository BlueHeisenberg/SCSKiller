using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SCSKiller.Core.App;
using SCSKiller.Core.Carved;
using SCSKiller.Core.Games;
using SCSKiller.Core.Unreal;
using static SCSKiller.Core.Unity.UnityFiles;

namespace SCSKiller.Core.Genshin;

/// <summary>Genshin Impact (HoYoverse's fork of Unity 2017.4, DirectX 11 only on PC).
/// What differs from <see cref="Unity.UnityReader"/>:
///   - UnityPlayer is linked into GenshinImpact.exe / YuanShen.exe: there is no UnityPlayer.dll to find the player by;
///   - a Shader object (48) keeps its DXBC containers raw, not in Unity's per-platform LZ4 blob, so they're carved straight
///     out of the object as a ComputeShader's (72) are (the LZ4 blob is still tried when an object holds no raw DXBC);
///   - besides the loose serialized files (globalgamemanagers.assets, resources.assets, ...), the game's own shaders live in
///     StreamingAssets\AssetBundles\blocks\NN\*.blk, encrypted Blb3 bundles (<see cref="Blb3"/>), and the hotfix copies the game
///     downloads into Persistent\AssetBundles\blocks.
/// The .blk scan is incremental: which objects of which bundle are shaders is kept per .blk (path, size, write time) in
/// &lt;data&gt;\genshin\, so after a game update only the new or changed .blk files are scanned; the others' shaders are read
/// straight from the objects remembered.
/// The API is always D3D11: the PC build has no DirectX 12 or Vulkan renderer (vulkan_gpu_list_config.txt is the mobile
/// build's). On NVIDIA and Intel the D3D11 driver cache is keyed by exe name and per shader (Planner.D3D11Cache), so the
/// staged warm fills it with no recording: the recorder never goes near the game, whose anti-cheat verdict stands.</summary>
public sealed class GenshinReader(string? dataDir = null) : IEngineReader
{
    public const string Family = "Genshin";

    /// <summary>Goes up when the .blk index's layout or what it records changes: older index files are ignored.</summary>
    const int IndexVersion = 1;

    /// <summary>The global and the Chinese client's exe names.</summary>
    static readonly string[] Exes = ["GenshinImpact.exe", "YuanShen.exe"];

    /// <summary>The .blk index's folder. The Blb3 keys come from the user's key file in the same data folder
    /// (<see cref="Hoyo.HoyoKeys"/>).</summary>
    readonly string cacheDir = UseKeys(dataDir, Path.Combine(dataDir ?? AppStore.DefaultDir, "genshin"));
    static string UseKeys(string? dir, string cache) { Hoyo.HoyoKeys.Use(dir); return cache; }

    /// <summary>A shader object: in a loose file (<paramref name="Bundle"/> -1), or in node <paramref name="Node"/> of the Blb3
    /// bundle at <paramref name="Bundle"/> of a .blk. <paramref name="Start"/> is relative to the serialized file.</summary>
    public sealed record Loc(string Path, long Bundle, string? Node, long Start, long Size, int ClassId);

    /// <summary>One .blk's entry in the index: its stamp and its shader objects (none: no shaders).</summary>
    public sealed record BlkEntry(long Size, long WriteTicks, List<ObjRef> Objects);
    public sealed record ObjRef(long Bundle, string Node, long Start, long Size, int ClassId);
    public sealed record BlkIndex(int Version, Dictionary<string, BlkEntry> Files);

    /// <summary>Where each container was found, per game id, from the last Index (in memory only, as UnityReader's).</summary>
    readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, Loc>> located = new();

    /// <summary>The exe's &lt;name&gt;_Data folder when the exe is one of Genshin's and the folder holds globalgamemanagers.</summary>
    public static string? DataDir(Game game)
    {
        var exe = Path.GetFileName(game.ExePath);
        if (!Exes.Contains(exe, StringComparer.OrdinalIgnoreCase)) return null;
        var data = Path.Combine(Path.GetDirectoryName(game.ExePath) ?? "", Path.GetFileNameWithoutExtension(exe) + "_Data");
        return File.Exists(GameFiles.Find(data, "globalgamemanagers")) ? data : null;
    }

    /// <summary>The installed blocks, then the hotfix blocks the game downloads into Persistent (same layout; a hotfix copy of a
    /// block replaces the installed one at run time, so both are read and their shaders merged).</summary>
    static string[] BlocksDirs(string data) =>
        [Path.Combine(data, "StreamingAssets", "AssetBundles", "blocks"), Path.Combine(data, "Persistent", "AssetBundles", "blocks")];

    public int ReaderVersion(EngineInfo engine) => 3;

    public EngineInfo? Detect(Game game)
    {
        if (DataDir(game) is not { } data) return null;
        string? unity;
        using (var ggm = OpenLoose(GameFiles.Find(data, "globalgamemanagers")))
            unity = ggm?.File.UnityVersion;
        var version = unity ?? "?";   // the Unity version only, as for other Unity games
        // without the Blb3 keys only the loose files' shaders compile: the game page offers "Set HoYoverse keys"
        return new EngineInfo(Family, version, null, "D3D11", false, null, KeyMissing: !Hoyo.HoyoKeys.Has(Hoyo.HoyoKeys.Blb3Section));
    }

    /// <summary>Whether the keys open one of the game's .blk files: null when they do (or there's none to try), else why not.</summary>
    public static string? Probe(Game game)
    {
        if (DataDir(game) is not { } data) return null;
        var blk = BlocksDirs(data).Where(Directory.Exists)
            .SelectMany(d => GameFiles.EnumerateFiles(d, "*.blk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0, MaxRecursionDepth = 2 }))
            .Order(GameFiles.PathOrder).FirstOrDefault();
        if (blk == null) return null;
        try
        {
            try { Codecs.Load(zlib: false); } catch (Exception e) when (e is IOException or InvalidDataException) { }
            using var file = new SafeFileHandleReader(blk);
            var bundle = Blb3.Bundles(file).FirstOrDefault() ?? throw new InvalidDataException("no bundle");
            if (bundle.Nodes.Count > 0) bundle.Read(file, bundle.Nodes[0].Offset, (int)Math.Min(16, bundle.Nodes[0].Size));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        { return $"they don't open {Path.GetFileName(blk)} ({e.Message})"; }
    }

    /// <summary>The key file's stamp: adding, changing or removing it indexes the game again.</summary>
    public string IndexStamp(Game game) => DataDir(game) != null ? $"keys:{Hoyo.HoyoKeys.Stamp}" : "";
    public string IndexStamp(Game game, EngineInfo? engine) => engine != null && engine.Family != Family ? "" : IndexStamp(game);

    /// <summary>config.ini (HoYoPlay rewrites it on each update), by size and write time: a game update redoes Detect (the
    /// Unity version shown).</summary>
    public string DetectStamp(Game game, EngineInfo? engine)
    {
        if (engine != null && engine.Family != Family) return "";
        var ini = new FileInfo(Path.Combine(Path.GetDirectoryName(game.ExePath) ?? "", "config.ini"));
        // "unity|": the version shown became the Unity version alone, so a stamp from before redoes Detect once
        return "unity|" + (ini.Exists ? $"{ini.Length}|{ini.LastWriteTimeUtc.Ticks}" : "") + $"|keys:{Hoyo.HoyoKeys.Stamp}";   // the keys: KeyMissing
    }

    public ShaderIndex Index(Game game, EngineInfo engine, IProgress<string>? log, CancellationToken ct) => Index(game, engine, log, null, ct);

    public ShaderIndex Index(Game game, EngineInfo engine, IProgress<string>? log, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var data = DataDir(game) ?? throw new DirectoryNotFoundException($"{game.InstallDir}: no GenshinImpact_Data folder");
        var locs = new Dictionary<string, Loc>();
        var shaders = new Dictionary<string, ShaderInfo>();
        var maps = new List<ShaderMap>();
        var mapHashes = new HashSet<string>();
        int shaderObjs = 0, computeObjs = 0, empty = 0, bad = 0;

        // one object's containers into the index: a map per object, as UnityReader's
        void Add(Loc loc, string rel, byte[] obj)
        {
            if (loc.ClassId == ShaderClass) shaderObjs++; else computeObjs++;
            var shas = new List<string>();
            foreach (var c in Programs(obj))
            {
                var sha = Convert.ToHexStringLower(SHA1.HashData(c));
                if (locs.TryAdd(sha, loc))
                    try
                    {
                        if (Dxbc.Kind(c) >= 0 && ShaderContainer.Parse(c, sha, new(0, 0, 0, 0)) is { } info) shaders[sha] = info with { Counts = CarvedReader.Counts(info.Bindings) };
                    }
                    catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException) { bad++; }
                if (shaders.ContainsKey(sha)) shas.Add(sha);
            }
            shas = shas.Distinct().ToList();
            if (shas.Count == 0) { empty++; return; }
            var h = CarvedReader.Sha1Hex(string.Join(',', shas.Order(StringComparer.Ordinal)));
            if (mapHashes.Add(h)) maps.Add(new ShaderMap(h, rel, "PCD3D_SM5", shas));
        }

        // 1. the loose serialized files of the data folder
        var looseFiles = 0;
        foreach (var path in LooseFiles(data))
        {
            ct.ThrowIfCancellationRequested();
            using var src = OpenLoose(path);
            if (src == null) continue;
            looseFiles++;
            var rel = GameFiles.Rel(data, path);
            foreach (var o in src.File.Objects.Where(o => o.ClassId is ShaderClass or ComputeShaderClass))
                Add(new Loc(path, -1, null, o.Start, o.Size, o.ClassId), rel, src.Read(o.Start, (int)o.Size));
        }
        var looseShaders = shaders.Count;

        // 2. the .blk blocks: find the shader objects (only in new or changed files), then read them
        var blkFiles = BlocksDirs(data).Where(Directory.Exists)
            .SelectMany(d => GameFiles.EnumerateFiles(d, "*.blk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0, MaxRecursionDepth = 2 }))
            .Order(GameFiles.PathOrder).ToList();
        // without the Blb3 keys the blocks can't be opened: skip them (their index stays as it was), loose files only
        Hoyo.HoyoKeys.Reload();
        var keys = Hoyo.HoyoKeys.Blb3 != null;
        if (!keys) log?.Report(Hoyo.HoyoKeys.Missing("Genshin", "blb3"));
        var (index, scanned, failed) = keys ? UpdateBlkIndex(game, data, blkFiles, log, progress, ct) : (new BlkIndex(IndexVersion, []), 0, 0);
        var withShaders = 0;
        foreach (var (rel, entry) in index.Files.Where(f => f.Value.Objects.Count > 0).OrderBy(f => f.Key, GameFiles.PathOrder))
        {
            ct.ThrowIfCancellationRequested();
            withShaders++;
            var path = Path.Combine(data, rel);
            try
            {
                using var file = new SafeFileHandleReader(path);
                foreach (var bundle in entry.Objects.GroupBy(o => o.Bundle))
                {
                    var b = Blb3.Open(file, bundle.Key);
                    if (b == null) continue;
                    foreach (var o in bundle.OrderBy(o => o.Start))
                    {
                        if (b.Nodes.FirstOrDefault(n => n.Path == o.Node) is not { } node) continue;
                        Add(new Loc(path, bundle.Key, o.Node, o.Start, o.Size, o.ClassId), $"{rel}@{bundle.Key:X}", b.Read(file, node.Offset + o.Start, (int)o.Size));
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { failed++; log?.Report($"Genshin: {rel}: {e.Message}"); }
        }
        located[game.Id] = locs;

        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        foreach (var path in locs.Values.Select(l => l.Path).Distinct().Order(GameFiles.PathOrder))
            content.AppendData(Encoding.UTF8.GetBytes(ContentStamps.Of(GameFiles.Rel(data, path), path)));
        log?.Report($"Genshin: {looseFiles} loose files -> {looseShaders} shaders; {blkFiles.Count} .blk files ({scanned} scanned now, {blkFiles.Count - scanned - failed} known"
            + $"{(failed > 0 ? $", {failed} unreadable" : "")}), {withShaders} with shaders -> {shaders.Count - looseShaders} more; "
            + $"{shaderObjs} Shader objects{(empty > 0 ? $" ({empty} without DXBC)" : "")}, {computeObjs} ComputeShaders -> {shaders.Count} shaders ("
            + string.Join(", ", shaders.Values.GroupBy(s => s.Stage).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"))
            + $"){(bad > 0 ? $", {bad} unparseable" : "")}, {maps.Count} maps ({sw.Elapsed.TotalSeconds:F1}s)");
        return new ShaderIndex(Convert.ToHexStringLower(content.GetHashAndReset()), ["PCD3D_SM5"], shaders, maps);
    }

    /// <summary>The .blk index brought up to date: a file whose size and write time match its entry is kept, the others (new,
    /// changed) are scanned for shader objects, entries of files gone are dropped. Saved when anything changed. A file that
    /// fails to read gets no entry, so the next Index tries it again.</summary>
    (BlkIndex Index, int Scanned, int Failed) UpdateBlkIndex(Game game, string data, List<string> blkFiles, IProgress<string>? log,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var cacheFile = Path.Combine(cacheDir, $"blk-index-{CarvedReader.Sha1Hex(game.Id + "|" + data.ToLowerInvariant())[..12]}.json");
        var old = LoadIndex(cacheFile);
        var files = new ConcurrentDictionary<string, BlkEntry>(StringComparer.OrdinalIgnoreCase);
        var todo = new List<(string Path, string Rel, long Size, long Ticks)>();
        foreach (var path in blkFiles)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) continue;
            var rel = GameFiles.Rel(data, path);
            if (old.Files.TryGetValue(rel, out var e) && e.Size == fi.Length && e.WriteTicks == fi.LastWriteTimeUtc.Ticks) files[rel] = e;
            else todo.Add((path, rel, fi.Length, fi.LastWriteTimeUtc.Ticks));
        }
        var changed = todo.Count > 0 || files.Count != old.Files.Count;
        if (todo.Count > 0)
        {
            Codecs.Load(zlib: false);   // most blocks are Oodle
            log?.Report($"Genshin: scanning {todo.Count} of {blkFiles.Count} .blk files ({todo.Sum(t => t.Size) / (1 << 20):N0} MB) for shaders");
        }
        int done = 0, failed = 0;
        Parallel.ForEach(todo, ReaderLoops.Options(ct), t =>
        {
            try { files[t.Rel] = new BlkEntry(t.Size, t.Ticks, ScanBlk(t.Path, ct)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
            {
                Interlocked.Increment(ref failed);
                log?.Report($"Genshin: {t.Rel}: {e.Message}");
            }
            progress?.Report((Interlocked.Increment(ref done), todo.Count));
        });
        var index = new BlkIndex(IndexVersion, new Dictionary<string, BlkEntry>(files, StringComparer.OrdinalIgnoreCase));
        if (changed)
            try
            {
                Directory.CreateDirectory(cacheDir);
                AppStore.WriteAtomic(cacheFile, JsonSerializer.SerializeToUtf8Bytes(index));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Report($"Genshin: couldn't save the .blk index: {e.Message}"); }
        return (index, todo.Count - failed, failed);
    }

    static BlkIndex LoadIndex(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<BlkIndex>(File.ReadAllBytes(file)) is { Version: IndexVersion, Files: not null } i)
                return i with { Files = new Dictionary<string, BlkEntry>(i.Files, StringComparer.OrdinalIgnoreCase) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new BlkIndex(IndexVersion, []);
    }

    /// <summary>The Shader and ComputeShader objects of one .blk: every bundle's serialized files, their object tables only
    /// (just the blocks those span are decoded).</summary>
    static List<ObjRef> ScanBlk(string path, CancellationToken ct)
    {
        var found = new List<ObjRef>();
        using var file = new SafeFileHandleReader(path);
        foreach (var bundle in Blb3.Bundles(file))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var node in bundle.Nodes)
            {
                if (node.Size < 48 || node.Path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) || node.Path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)) continue;
                byte[] Read(long off, int count) => off >= node.Size ? [] : bundle.Read(file, node.Offset + off, (int)Math.Min(count, node.Size - off));
                SerializedFile? sf;
                try { sf = ReadSerialized(Read, node.Size); }
                catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException) { continue; }
                if (sf == null) continue;
                foreach (var o in sf.Objects.Where(o => o.ClassId is ShaderClass or ComputeShaderClass))
                    found.Add(new ObjRef(bundle.Start, node.Path, o.Start, o.Size, o.ClassId));
            }
        }
        return found;
    }

    public void ReadShaders(Game game, EngineInfo engine, IReadOnlySet<string> sha1s, Action<string, byte[]> sink, CancellationToken ct)
    {
        if (!located.TryGetValue(game.Id, out var locs))
        {
            Index(game, engine, null, ct);
            locs = located[game.Id];
        }
        var sent = new HashSet<string>();
        void Sink(byte[] obj)
        {
            foreach (var c in Programs(obj))
                if (Convert.ToHexStringLower(SHA1.HashData(c)) is var sha && sha1s.Contains(sha) && sent.Add(sha)) sink(sha, c);
        }
        foreach (var file in sha1s.Where(locs.ContainsKey).Select(s => locs[s]).Distinct().GroupBy(l => l.Path))
        {
            ct.ThrowIfCancellationRequested();
            if (file.All(l => l.Bundle < 0))
            {
                using var src = OpenLoose(file.Key);
                if (src == null) continue;
                foreach (var l in file.OrderBy(l => l.Start)) Sink(src.Read(l.Start, (int)l.Size));
                continue;
            }
            try
            {
                Codecs.Load(zlib: false);
                using var blk = new SafeFileHandleReader(file.Key);
                foreach (var bundle in file.GroupBy(l => l.Bundle))
                {
                    var b = Blb3.Open(blk, bundle.Key);
                    if (b == null) continue;
                    foreach (var l in bundle.OrderBy(l => l.Start))
                        if (b.Nodes.FirstOrDefault(n => n.Path == l.Node) is { } node) Sink(b.Read(blk, node.Offset + l.Start, (int)l.Size));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }   // its shaders fail at replay
        }
    }

    /// <summary>The DXBC containers of a Shader or ComputeShader object: raw (Genshin's), else in Unity's LZ4 blob.</summary>
    static IEnumerable<byte[]> Programs(byte[] obj)
    {
        var raw = Dxbc.Containers(obj).Select(c => c.Container).ToList();
        if (raw.Count > 0) return raw;
        try { return ShaderBlob(obj)?.SelectMany(b => Dxbc.Containers(b).Select(c => c.Container)).ToList() ?? []; }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException) { return []; }
    }

    /// <summary>The loose serialized files of the data folder (top level only: StreamingAssets holds the .blk blocks).</summary>
    static IEnumerable<string> LooseFiles(string data) =>
        GameFiles.EnumerateFiles(data, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 })
            .Where(p => !p.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) && !p.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)
                && !p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !p.EndsWith(".config", StringComparison.OrdinalIgnoreCase)
                && !p.EndsWith(".info", StringComparison.OrdinalIgnoreCase))
            .Order(GameFiles.PathOrder);

    sealed record Source(SerializedFile File, ReadAt Read, IDisposable Owner) : IDisposable
    {
        public void Dispose() => Owner.Dispose();
    }

    static Source? OpenLoose(string path)
    {
        try
        {
            var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var len = RandomAccess.GetLength(h);
            byte[] Read(long off, int count)
            {
                var b = new byte[Math.Max(0, Math.Min(count, len - off))];
                return RandomAccess.Read(h, b, off) == b.Length ? b : b[..0];
            }
            if (ReadSerialized(Read, len) is { } sf) return new Source(sf, Read, h);
            h.Dispose();
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return null; }
    }
}
