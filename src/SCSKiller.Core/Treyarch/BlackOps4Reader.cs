using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SCSKiller.Core.Carved;
using SCSKiller.Core.Games;
using SCSKiller.Core.Planning;
using SCSKiller.Core.Tank;
using SCSKiller.Core.Unreal;

namespace SCSKiller.Core.Treyarch;

/// <summary>Indexes D3D11 shader containers in BO4's Battle.net FastFiles, applying deltas to their exact base files.</summary>
public sealed class BlackOps4Reader : IEngineReader
{
    public const string Family = "Treyarch";
    internal const string Product = "viper";
    internal const string Executable = "BlackOps4.exe";
    const string GameId = "battlenet:" + Product, Platform = "PCD3D_SM5";
    const string ArchiveDirectory = @"Data\data";

    sealed record Asset(string Path, long Offset, long Length, string Library, FastFile.Header Header, string HeaderHash);
    sealed record ShaderSource(Asset Base, Asset? Delta);
    sealed record Locations(string Install, string Stamp, IReadOnlyDictionary<string, ShaderSource> Shaders);
    readonly ConcurrentDictionary<string, Locations> located = new();

    static FileInfo[] Indexes(Game game) => game.Id == GameId ? CascContainer.Indexes(game.InstallDir, ArchiveDirectory) : [];
    static string Stamp(FileInfo[] indexes)
    {
        if (indexes.Length == 0) return "";
        var segments = indexes[0].Directory!.EnumerateFiles("data.*")
            .Where(file => file.Name.Length >= 8 && file.Name[5..].All(char.IsAsciiDigit))
            .OrderBy(file => file.Name, StringComparer.Ordinal);
        return CascContainer.Stamp(indexes.Concat(segments));
    }

    public int ReaderVersion(EngineInfo engine) => 2;
    public string IndexStamp(Game game) => Stamp(Indexes(game));
    public string DetectStamp(Game game, EngineInfo? engine) => IndexStamp(game);

    public EngineInfo? Detect(Game game) =>
        game.Id == GameId && File.Exists(Path.Combine(game.InstallDir, Executable)) && Indexes(game).Length > 0
            ? new(Family, "Black Ops 4", null, "D3D11", false, null)
            : null;

    static (bool Recognized, FastFile.Header? Header, int Count) ReadHeader(SafeFileHandle archive, StaticContainer.Blob blob,
        byte[] prefix, CancellationToken ct)
    {
        int count = StaticContainer.Peek(archive, blob, prefix);
        if ((count == 0 && blob.Chunks[0].Decoded > 0)
            || !FastFile.Magic.StartsWith(prefix.AsSpan(0, Math.Min(count, FastFile.Magic.Length)))) return default;

        // Peek reads only the first BLTE chunk. A FastFile header may span several chunks.
        if (count < prefix.Length && blob.Chunks.Length > 1)
        {
            try
            {
                using var source = StaticContainer.OpenDecoded(archive, blob, ct);
                count = source.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
            }
            catch (InvalidDataException) { return (count >= FastFile.Magic.Length, null, count); }
        }

        var bytes = prefix.AsSpan(0, count);
        return (bytes.StartsWith(FastFile.Magic), FastFile.Describe(bytes), count);
    }

    public ShaderIndex Index(Game game, EngineInfo engine, IProgress<string>? log, CancellationToken ct) =>
        Index(game, engine, log, null, ct);

    public ShaderIndex Index(Game game, EngineInfo engine, IProgress<string>? log,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var (index, locations) = Scan(game, log, progress, ct);
        located[game.Id] = locations;
        return index;
    }

    (ShaderIndex Index, Locations Locations) Scan(Game game, IProgress<string>? log,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var indexes = Indexes(game);
        var stamp = Stamp(indexes);
        var archives = CascContainer.Read(indexes, ct);
        var shaders = new Dictionary<string, ShaderInfo>();
        var locations = new Dictionary<string, ShaderSource>();
        var maps = new List<ShaderMap>();
        var unread = new List<UnreadLibrary>();
        var bases = new List<Asset>();
        var deltas = new List<(Asset File, string BaseHash)>();
        var prefix = new byte[FastFileDelta.HeaderSize];

        foreach (var (path, entries) in archives.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            using var archive = StaticContainer.Open(path);
            int seen = 0;
            foreach (var blob in CascContainer.Blobs(archive, RandomAccess.GetLength(archive), entries, ct))
            {
                ct.ThrowIfCancellationRequested();
                seen++;
                var (isFastFile, file, count) = ReadHeader(archive, blob, prefix, ct);
                if (!isFastFile) continue;
                var library = $"{Path.GetFileName(path)}@{blob.Offset:X}";
                if (file is { Name: { Length: > 0 } name } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
                    library += $"/{name}";
                if (file is not { } header)
                    unread.Add(new(library, Platform, "unrecognized FastFile header", null));
                else if (header.IsDelta)
                {
                    if (FastFileDelta.BaseHeaderHash(prefix.AsSpan(0, count)) is { } basis)
                        deltas.Add((new(path, blob.Offset, blob.Length, library, header, FastFileDelta.HeaderHash(prefix)), basis));
                    else
                        unread.Add(new(library, Platform, "unsupported binary delta header", null));
                }
                else if (header.Unsupported is { } reason)
                    unread.Add(new(library, Platform, reason, null));
                else
                    bases.Add(new(path, blob.Offset, blob.Length, library, header, FastFileDelta.HeaderHash(prefix)));
            }
            if (entries.Count > seen)
                unread.Add(new(Path.GetFileName(path), Platform, $"{entries.Count - seen:N0} unrecognized BLTE entries", null));
        }

        var byHash = bases.ToLookup(file => file.HeaderHash);
        var patches = new Dictionary<Asset, Asset>();
        foreach (var pair in deltas.GroupBy(delta => delta.BaseHash))
        {
            var candidates = byHash[pair.Key];
            if (candidates.Count() == 1 && pair.Count() == 1)
                patches.Add(candidates.Single(), pair.Single().File);
            else
            {
                var reason = candidates.Any() ? "ambiguous binary delta or base" : "binary delta base not found";
                foreach (var delta in pair) unread.Add(new(delta.File.Library, Platform, reason, null));
            }
        }

        int done = 0, fastFilesRead = 0, patchesRead = 0, badShaders = 0;
        progress?.Report((0, bases.Count));
        foreach (var basis in bases)
        {
            ct.ThrowIfCancellationRequested();
            var delta = patches.GetValueOrDefault(basis);
            if (TryIndex(new(basis, delta)) && delta != null)
                patchesRead++;
            else if (delta != null)
                TryIndex(new(basis, null));
            progress?.Report((++done, bases.Count));
        }

        var content = indexes.Select(file => ContentStamps.Of(file.Name, file.FullName))
            .Concat(archives.Keys.Order(StringComparer.Ordinal).Select(path => ContentStamps.Of(Path.GetFileName(path), path)));
        var hashOfInstall = CarvedReader.Sha1Hex(string.Concat(content));
        if (IndexStamp(game) != stamp) throw new IOException("Battle.net updated Black Ops 4 during the shader scan. Retry after the update.");
        if (shaders.Count == 0) throw new InvalidDataException(
            $"No DirectX 11 shaders found in {fastFilesRead} Black Ops 4 FastFiles. {unread.Count} FastFiles could not be read.");
        log?.Report($"{game.Name}: {shaders.Count:N0} DirectX 11 shaders in {maps.Count:N0} of {fastFilesRead:N0} decoded FastFiles ({patchesRead:N0} patched)"
            + (unread.Count > 0 ? $"; {unread.Count:N0} unread ({string.Join(", ", unread.GroupBy(file => file.Why).Select(group => $"{group.Count():N0} {group.Key}"))})" : "")
            + (badShaders > 0 ? $"; {badShaders:N0} unparseable shader containers" : ""));
        var index = new ShaderIndex(hashOfInstall, [Platform], shaders, maps, Unread: unread);
        return (index, new(game.InstallDir, stamp, locations));

        bool TryIndex(ShaderSource source)
        {
            var inFile = new Dictionary<string, ShaderInfo>();
            try
            {
                foreach (var container in Containers(source, ct))
                {
                    if (!Dxbc.Part(container, "DXIL"u8).IsEmpty) continue;
                    var hash = Convert.ToHexStringLower(SHA1.HashData(container));
                    if (inFile.ContainsKey(hash)) continue;
                    if (shaders.TryGetValue(hash, out var known)) { inFile.Add(hash, known); continue; }
                    try
                    {
                        if (ShaderContainer.Parse(container, hash, new(0, 0, 0, 0)) is { } shader && Planner.IsD3D11(shader))
                            inFile.Add(hash, shader with { Counts = CarvedReader.Counts(shader.Bindings), RootSignature = null });
                    }
                    catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException) { badShaders++; }
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                unread.Add(new((source.Delta ?? source.Base).Library, Platform, e.Message, null));
                return false;
            }
            fastFilesRead++;
            if (inFile.Count == 0) return true;
            foreach (var (hash, shader) in inFile)
                if (shaders.TryAdd(hash, shader)) locations.Add(hash, source);
            var library = source.Base.Library;
            maps.Add(new(CarvedReader.Sha1Hex(library), library, Platform, inFile.Keys.Order(StringComparer.Ordinal).ToArray()));
            return true;
        }
    }

    static Stream OpenAsset(SafeFileHandle archive, Asset asset, CancellationToken ct)
    {
        if (asset.Offset > RandomAccess.GetLength(archive) - asset.Length
            || StaticContainer.BlobAt(archive, asset.Offset, asset.Offset + asset.Length) is not { } blob
            || blob.Length != asset.Length)
            throw new IOException("A Black Ops 4 shader asset changed after inventory.");
        var prefix = new byte[FastFile.HeaderSize];
        if (ReadHeader(archive, blob, prefix, ct).Header != asset.Header || FastFileDelta.HeaderHash(prefix) != asset.HeaderHash)
            throw new IOException("A Black Ops 4 FastFile header changed after inventory.");
        return StaticContainer.OpenDecoded(archive, blob, ct);
    }

    static IEnumerable<byte[]> Containers(ShaderSource source, CancellationToken ct)
    {
        using var basisArchive = StaticContainer.Open(source.Base.Path);
        using var basisSource = OpenAsset(basisArchive, source.Base, ct);
        using var basis = FastFile.Open(basisSource, source.Base.Header, ct);
        if (source.Delta is not { } delta)
        {
            foreach (var container in Dxbc.Containers(basis, ct)) yield return container;
            yield break;
        }
        using var patchArchive = StaticContainer.Open(delta.Path);
        using var patchSource = OpenAsset(patchArchive, delta, ct);
        using var patch = new FastFileDelta(basis, patchSource, delta.Header, source.Base.HeaderHash, ct);
        using var target = new BlockReadStream(delta.Header.Size, patch.ReadWindow, ct);
        foreach (var container in Dxbc.Containers(target, ct)) yield return container;
        patch.ValidateEnd();
    }

    public void ReadShaders(Game game, EngineInfo engine, IReadOnlySet<string> sha1s, Action<string, byte[]> sink, CancellationToken ct)
    {
        if (sha1s.Count == 0) return;
        if (!located.TryGetValue(game.Id, out var locations) || locations.Install != game.InstallDir || locations.Stamp != IndexStamp(game))
        {
            (_, locations) = Scan(game, null, null, ct);
            located[game.Id] = locations;
        }

        var wanted = sha1s.Where(locations.Shaders.ContainsKey).GroupBy(hash => locations.Shaders[hash]);
        foreach (var asset in wanted.OrderBy(group => group.Key.Base.Path, StringComparer.Ordinal).ThenBy(group => group.Key.Base.Offset))
        {
            ct.ThrowIfCancellationRequested();
            using var gate = ReadGate.Enter(ct);
            var remaining = asset.ToHashSet();
            foreach (var container in Containers(asset.Key, ct))
            {
                var hash = Convert.ToHexStringLower(SHA1.HashData(container));
                if (!remaining.Remove(hash)) continue;
                sink(hash, container);
                if (remaining.Count == 0) break;
            }
            if (remaining.Count > 0) throw new IOException("Some Black Ops 4 shaders changed after indexing.");
        }
        if (locations.Stamp != IndexStamp(game)) throw new IOException("Battle.net updated Black Ops 4 during shader readback. Retry after the update.");
    }
}
