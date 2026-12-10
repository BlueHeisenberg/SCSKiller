using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SCSKiller.Core.App;
using SCSKiller.Core.Carved;
using SCSKiller.Core.Games;
using SCSKiller.Core.Genshin;
using SCSKiller.Core.StarRail;
using SCSKiller.Core.Zenless;
using SCSKiller.Core.Unreal;
using static SCSKiller.Core.Unity.UnityFiles;

namespace SCSKiller.Core.Hoyo;

/// <summary>The Unity reader, plus the asset blocks of HoYoverse's Unity 2019.4 games, which it doesn't open.
///   - Honkai: Star Rail: StarRail_Data\StreamingAssets\Asb\Windows\*.block (and Persistent\Asb\Windows, its hotfixes), ENCR bundles (<see cref="Encr"/>), Shader objects
///     in HoYoverse's per-platform layout (<see cref="StarRailShader"/>);
///   - Zenless Zone Zero: ZenlessZoneZero_Data\StreamingAssets\Blocks\*.blk (and Persistent\Blocks, its hotfixes), mhy1 bundles (<see cref="Mhy1"/>), Shader objects
///     in Unity's own layout with HoYoverse's DirectX 12 platform beside D3D11's (<see cref="ZenlessShader"/>: D3D11 only).
/// Both are Unity 2019.4 players the Unity reader already detects (anti-cheat, its API) and reads the loose files of. For
/// every other Unity game this is the Unity reader unchanged.
/// The block scan is incremental, as the Genshin reader's: which objects of which bundle are shaders is kept per file
/// (path, size, write time) in &lt;data&gt;\&lt;game&gt;\, so after a game update only the new or changed files are scanned.</summary>
public sealed class HoyoUnityReader(IEngineReader unity, string? dataDir = null) : IEngineReader
{
    const int IndexVersion = 1;

    readonly string root = UseKeys(dataDir);

    /// <summary>A HoYoverse Unity game whose asset blocks this reads.</summary>
    /// <param name="Name">for the log and the index folder</param>
    /// <param name="Blocks">the installed blocks' folder first (it must exist), then the hotfix folders the game downloads into
    /// Persistent: a hotfix copy replaces an installed block at run time, so every folder is read and the shaders merged</param>
    public sealed record Spec(string Name, string Exe, string Data, string[] Blocks, string Pattern,
        Func<SafeFileHandleReader, long, IHoyoBundle?> Open, Func<SafeFileHandleReader, IEnumerable<IHoyoBundle>> Bundles,
        Func<byte[], List<byte[]>> ShaderPrograms);

    public static readonly Spec[] Games =
    [
        new("Star Rail", "StarRail.exe", "StarRail_Data", [@"StreamingAssets\Asb\Windows", @"Persistent\Asb\Windows"], "*.block",
            (f, p) => Encr.Open(f, p), f => Encr.Bundles(f), StarRailShader.Programs),
        new("Zenless Zone Zero", "ZenlessZoneZero.exe", "ZenlessZoneZero_Data", [@"StreamingAssets\Blocks", @"Persistent\Blocks"], "*.blk",
            (f, p) => Mhy1.Open(f, p), f => Mhy1.Bundles(f), o => ZenlessShader.Programs(o)),
    ];

    public sealed record Loc(string Path, long Bundle, string Node, long Start, long Size, int ClassId);
    public sealed record BlockEntry(long Size, long WriteTicks, List<ObjRef> Objects);
    public sealed record ObjRef(long Bundle, string Node, long Start, long Size, int ClassId);
    public sealed record BlockIndex(int Version, Dictionary<string, BlockEntry> Files);

    readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, Loc>> located = new();

    /// <summary>The game's spec and data folder when it's one of <see cref="Games"/> and holds its asset blocks; null otherwise.</summary>
    public static (Spec Spec, string Data)? Of(Game game)
    {
        var exe = Path.GetFileName(game.ExePath);
        if (Games.FirstOrDefault(g => string.Equals(g.Exe, exe, StringComparison.OrdinalIgnoreCase)) is not { } spec) return null;
        var data = Path.Combine(Path.GetDirectoryName(game.ExePath) ?? "", spec.Data);
        return Directory.Exists(BlocksDirs(spec, data)[0]) ? (spec, data) : null;
    }

    static string[] BlocksDirs(Spec spec, string data) => spec.Blocks.Select(b => Path.Combine([data, .. b.Split('\\')])).ToArray();

    /// <summary>The data folder, where the block indexes go; the Mr0k and mhy1 keys come from the user's key file there
    /// (<see cref="HoyoKeys"/>).</summary>
    static string UseKeys(string? dir) { HoyoKeys.Use(dir); return dir ?? AppStore.DefaultDir; }

    /// <summary>The key section a game's asset files need, and whether the key file has it.</summary>
    static (string Section, bool Present) KeysOf(Spec spec) =>
        spec.Name == "Zenless Zone Zero" ? ("mhy1", HoyoKeys.Mhy1 != null) : ("mr0k", HoyoKeys.Mr0kKeys != null);

    /// <summary>The Unity reader's; for a HoYoverse game without its keys, KeyMissing: only its loose files' shaders compile
    /// and the game page offers "Set HoYoverse keys".</summary>
    public EngineInfo? Detect(Game game)
    {
        var e = unity.Detect(game);
        if (e == null || Of(game) is not var (spec, _)) return e;
        HoyoKeys.Reload();
        return KeysOf(spec).Present ? e : e with { KeyMissing = true };
    }
    public string DetectStamp(Game game, EngineInfo? engine) => unity.DetectStamp(game, engine) + (Of(game) != null ? $"|keys:{HoyoKeys.Stamp}" : "");

    /// <summary>Whether the keys open one of the game's asset files: null when they do (or it isn't a HoYoverse game, or has
    /// none to try), else why not.</summary>
    public static string? Probe(Game game)
    {
        if (Of(game) is not var (spec, data)) return null;
        var path = BlocksDirs(spec, data).Where(Directory.Exists)
            .SelectMany(d => GameFiles.EnumerateFiles(d, spec.Pattern, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            .Order(GameFiles.PathOrder).FirstOrDefault();
        if (path == null) return null;
        try
        {
            try { Codecs.Load(zlib: false); } catch (Exception e) when (e is IOException or InvalidDataException) { }
            using var file = new SafeFileHandleReader(path);
            var bundle = spec.Bundles(file).FirstOrDefault() ?? throw new InvalidDataException("no bundle");
            if (bundle.Nodes.Count > 0) bundle.Read(file, bundle.Nodes[0].Offset, (int)Math.Min(16, bundle.Nodes[0].Size));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        { return $"they don't open {Path.GetFileName(path)} ({e.Message})"; }
    }
    /// <summary>The Unity reader's, plus the key file's stamp for a HoYoverse game: adding, changing or removing the file
    /// indexes it again.</summary>
    public string IndexStamp(Game game) => unity.IndexStamp(game) + (Of(game) != null ? $"|keys:{HoyoKeys.Stamp}" : "");
    public string IndexStamp(Game game, EngineInfo? engine) => unity.IndexStamp(game, engine) + (Of(game) != null ? $"|keys:{HoyoKeys.Stamp}" : "");

    /// <summary>Above the Unity reader's: the HoYoverse games' plans gain the blocks' shaders (other Unity games re-plan once, same result).</summary>
    public int ReaderVersion(EngineInfo engine) => unity.ReaderVersion(engine) + 4;

    public ShaderIndex Index(Game game, EngineInfo engine, IProgress<string>? log, CancellationToken ct) => Index(game, engine, log, null, ct);

    public ShaderIndex Index(Game game, EngineInfo engine, IProgress<string>? log, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var baseIndex = unity.Index(game, engine, log, progress, ct);
        if (Of(game) is not var (spec, data)) return baseIndex;

        var sw = Stopwatch.StartNew();
        var shaders = new Dictionary<string, ShaderInfo>(baseIndex.Shaders);
        var maps = baseIndex.Maps.ToList();
        var mapHashes = maps.Select(m => m.Hash).ToHashSet();
        var locs = new Dictionary<string, Loc>();
        int shaderObjs = 0, computeObjs = 0, empty = 0, bad = 0, failed = 0;

        var blockFiles = BlocksDirs(spec, data).Where(Directory.Exists)
            .SelectMany(d => GameFiles.EnumerateFiles(d, spec.Pattern, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            .Order(GameFiles.PathOrder).ToList();
        // without the game's keys its asset files can't be opened: skip them (their index stays as it was), loose files only
        HoyoKeys.Reload();
        var (section, keys) = KeysOf(spec);
        if (!keys) log?.Report(HoyoKeys.Missing(spec.Name, section));
        var (index, scanned, scanFailed) = keys ? UpdateIndex(spec, game, data, blockFiles, log, progress, ct) : (new BlockIndex(IndexVersion, []), 0, 0);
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
                    var b = spec.Open(file, bundle.Key);
                    if (b == null) continue;
                    foreach (var o in bundle.OrderBy(o => o.Start))
                    {
                        if (b.Nodes.FirstOrDefault(n => n.Path == o.Node) is not { } node) continue;
                        if (o.ClassId == ShaderClass) shaderObjs++; else computeObjs++;
                        var loc = new Loc(path, bundle.Key, o.Node, o.Start, o.Size, o.ClassId);
                        var shas = new List<string>();
                        foreach (var c in Programs(spec, b.Read(file, node.Offset + o.Start, (int)o.Size), o.ClassId))
                        {
                            var sha = Convert.ToHexStringLower(SHA1.HashData(c));
                            if (!shaders.ContainsKey(sha) && locs.TryAdd(sha, loc))
                                try
                                {
                                    if (Dxbc.Kind(c) >= 0 && ShaderContainer.Parse(c, sha, new(0, 0, 0, 0)) is { } info) shaders[sha] = info with { Counts = CarvedReader.Counts(info.Bindings) };
                                }
                                catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException) { bad++; }
                            if (shaders.ContainsKey(sha)) shas.Add(sha);
                        }
                        shas = shas.Distinct().ToList();
                        if (shas.Count == 0) { empty++; continue; }
                        var h = CarvedReader.Sha1Hex(string.Join(',', shas.Order(StringComparer.Ordinal)));
                        if (mapHashes.Add(h)) maps.Add(new ShaderMap(h, $"{rel}@{bundle.Key:X}|{o.Node}", "PCD3D_SM5", shas));
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { failed++; log?.Report($"{spec.Name}: {rel}: {e.Message}"); }
        }
        located[game.Id] = locs;

        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        content.AppendData(Encoding.UTF8.GetBytes(baseIndex.ContentHash));
        foreach (var path in locs.Values.Select(l => l.Path).Distinct().Order(GameFiles.PathOrder))
            content.AppendData(Encoding.UTF8.GetBytes(ContentStamps.Of(GameFiles.Rel(data, path), path)));
        var added = shaders.Count - baseIndex.Shaders.Count;
        log?.Report($"{spec.Name}: {blockFiles.Count} block files ({scanned} scanned now, {blockFiles.Count - scanned - scanFailed} known"
            + $"{(scanFailed + failed > 0 ? $", {scanFailed + failed} unreadable" : "")}), {withShaders} with shaders: {shaderObjs} Shader objects"
            + $"{(empty > 0 ? $" ({empty} without DXBC)" : "")}, {computeObjs} ComputeShaders -> {added} more shaders, {shaders.Count} in all"
            + $"{(bad > 0 ? $", {bad} unparseable" : "")} ({sw.Elapsed.TotalSeconds:F1}s)");
        var platforms = maps.Select(m => m.Platform).Distinct().Order(StringComparer.Ordinal).ToList();
        return baseIndex with { ContentHash = Convert.ToHexStringLower(content.GetHashAndReset()), Platforms = platforms, Shaders = shaders, Maps = maps };
    }

    public void ReadShaders(Game game, EngineInfo engine, IReadOnlySet<string> sha1s, Action<string, byte[]> sink, CancellationToken ct)
    {
        if (Of(game) is not var (spec, _))
        {
            unity.ReadShaders(game, engine, sha1s, sink, ct);
            return;
        }
        if (!located.TryGetValue(game.Id, out var locs))
        {
            Index(game, engine, null, ct);
            locs = located[game.Id];
        }
        var rest = sha1s.Where(s => !locs.ContainsKey(s)).ToHashSet();
        if (rest.Count > 0) unity.ReadShaders(game, engine, rest, sink, ct);

        var sent = new HashSet<string>();
        try { Codecs.Load(zlib: false); } catch (Exception e) when (e is IOException or InvalidDataException) { }
        foreach (var file in sha1s.Where(locs.ContainsKey).Select(s => locs[s]).Distinct().GroupBy(l => l.Path))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var blk = new SafeFileHandleReader(file.Key);
                foreach (var bundle in file.GroupBy(l => l.Bundle))
                {
                    var b = spec.Open(blk, bundle.Key);
                    if (b == null) continue;
                    foreach (var l in bundle.OrderBy(l => l.Start))
                        if (b.Nodes.FirstOrDefault(n => n.Path == l.Node) is { } node)
                            foreach (var c in Programs(spec, b.Read(blk, node.Offset + l.Start, (int)l.Size), l.ClassId))
                                if (Convert.ToHexStringLower(SHA1.HashData(c)) is var sha && sha1s.Contains(sha) && sent.Add(sha)) sink(sha, c);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }   // its shaders fail at replay
        }
    }

    /// <summary>The block index brought up to date (as the Genshin reader's .blk index): unchanged files kept, new or changed
    /// ones scanned, gone ones dropped; a file that fails gets no entry, so the next Index tries it again.</summary>
    (BlockIndex Index, int Scanned, int Failed) UpdateIndex(Spec spec, Game game, string data, List<string> blockFiles, IProgress<string>? log,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var cacheDir = Path.Combine(root, spec.Name.Replace(" ", "").ToLowerInvariant());
        var cacheFile = Path.Combine(cacheDir, $"block-index-{CarvedReader.Sha1Hex(game.Id + "|" + data.ToLowerInvariant())[..12]}.json");
        var old = Load(cacheFile);
        var files = new ConcurrentDictionary<string, BlockEntry>(StringComparer.OrdinalIgnoreCase);
        var todo = new List<(string Path, string Rel, long Size, long Ticks)>();
        foreach (var path in blockFiles)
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
            Codecs.Load(zlib: false);
            log?.Report($"{spec.Name}: scanning {todo.Count} of {blockFiles.Count} block files ({todo.Sum(t => t.Size) / (1 << 20):N0} MB) for shaders");
        }
        int done = 0, failed = 0;
        Parallel.ForEach(todo, ReaderLoops.Options(ct), t =>
        {
            try { files[t.Rel] = new BlockEntry(t.Size, t.Ticks, Scan(spec, t.Path, ct)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
            {
                Interlocked.Increment(ref failed);
                log?.Report($"{spec.Name}: {t.Rel}: {e.Message}");
            }
            progress?.Report((Interlocked.Increment(ref done), todo.Count));
        });
        var index = new BlockIndex(IndexVersion, new Dictionary<string, BlockEntry>(files, StringComparer.OrdinalIgnoreCase));
        if (changed)
            try
            {
                Directory.CreateDirectory(cacheDir);
                AppStore.WriteAtomic(cacheFile, JsonSerializer.SerializeToUtf8Bytes(index));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Report($"{spec.Name}: couldn't save the block index: {e.Message}"); }
        return (index, todo.Count - failed, failed);
    }

    static BlockIndex Load(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<BlockIndex>(File.ReadAllBytes(file)) is { Version: IndexVersion, Files: not null } i)
                return i with { Files = new Dictionary<string, BlockEntry>(i.Files, StringComparer.OrdinalIgnoreCase) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new BlockIndex(IndexVersion, []);
    }

    /// <summary>The Shader and ComputeShader objects of one block file: every bundle's serialized files, object tables only.</summary>
    static List<ObjRef> Scan(Spec spec, string path, CancellationToken ct)
    {
        var found = new List<ObjRef>();
        using var file = new SafeFileHandleReader(path);
        foreach (var bundle in spec.Bundles(file))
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

    /// <summary>The DXBC containers of a Shader object (the game's decoder; Unity's LZ4 blob when it finds none) or of a
    /// ComputeShader object (raw). Only containers whose checksum holds: carving raw DXBC out of a Shader object would also
    /// pick up LZ4-compressed programs that merely start with "DXBC", which the driver refuses.</summary>
    static IEnumerable<byte[]> Programs(Spec spec, byte[] obj, int classId)
    {
        if (classId == ComputeShaderClass) return Dxbc.Containers(obj).Select(c => c.Container).Where(StarRailShader.Valid).ToList();
        var programs = spec.ShaderPrograms(obj);
        if (programs.Count > 0) return programs;
        try { return ShaderBlob(obj)?.SelectMany(b => Dxbc.Containers(b).Select(c => c.Container)).Where(StarRailShader.Valid).ToList() ?? []; }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException or IOException) { return []; }
    }
}
