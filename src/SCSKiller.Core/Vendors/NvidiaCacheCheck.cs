using System.Buffers.Binary;
using System.Text;

namespace SCSKiller.Core.Vendors;

/// <summary>What a game used of its last compile and what it compiled itself, told by its .nvph files' entries.
/// <paramref name="Compiled"/>: there when the compile ended; <paramref name="Used"/> of them asked for since, of which
/// <paramref name="Early"/> were there before that compile began; <paramref name="Added"/> made since, of which
/// <paramref name="Same"/> with the very code of a compiled one, under another key. Ray tracing (<paramref name="Rays"/>...): the
/// same for its state objects, null = not known. <paramref name="OtherApi"/>: the compile is for DirectX 12 and only
/// DirectX 11 shaders were asked for.</summary>
public sealed record PlayedCheck(int Compiled, int Used, int Early, int Added, int Same, int? Rays, int RaysUsed, int RaysAdded, bool OtherApi)
{
    bool None => Compiled == 0 && (Rays ?? 0) == 0;
    public bool Played => Used + Added + RaysUsed + RaysAdded > 0;

    public string Headline => None ? "None of the compile is in the driver's cache."
        : OtherApi ? "The game ran in DirectX 11, but it's compiled for DirectX 12."
        : !Played ? "The game hasn't used the compile yet."
        : $"The game used {Used:N0} compiled shaders and compiled {Added:N0} itself.";

    public IReadOnlyList<string> Details
    {
        get
        {
            var o = new List<string>();
            if (None) return ["Compile the game again, then play it for a few minutes."];
            if (OtherApi) return ["Start it in DirectX 12, or pick DirectX 11 on this page and compile it again."];
            if (!Played) return ["Play it for a few minutes, close it and check again."];
            if (Used + Added > 0) o.Add($"{Math.Floor(1000.0 * Used / (Used + Added)) / 10:0.#}% of the shaders it asked for were ready, of {Compiled:N0} in the cache.");
            if (Early > 0) o.Add($"{Early:N0} of those it used were in the cache before the last compile began.");
            if (Same > 0) o.Add($"{Same:N0} of those it compiled match a compiled shader's code, but the game asked for them in another way.");
            if (Rays != null && Rays + RaysAdded > 0) o.Add($"Ray tracing: it used {RaysUsed:N0} of {Rays:N0} compiled and compiled {RaysAdded:N0} itself.");
            return o;
        }
    }
}

/// <summary>Reads the entries of a game's .nvph files (drivers before 621 keep D3D12 pipelines there, every driver D3D11
/// shaders). After a 1488-byte header: "phwr", the body's length (u64 at 8), its time (u32 Unix seconds at 24), then at 32 the
/// body: the key (16 bytes at 32), the type (u32 at 48), the content from 64. An entry of the type <see cref="Code"/> keeps
/// the time it was made. One of <see cref="Asked"/> gets a new time each time a program asks for the shader, in its place in the
/// file, under the code's key plus 16; D3D11 has only these. <see cref="Ray"/> entries get a new time too.</summary>
public static class NvidiaCacheCheck
{
    const uint Asked = 0x11, Code = 0x41, Ray = 0x21;
    const int Header = 1488, NameAt = 0x11, Head = 96, MaxBody = 64 << 20;

    readonly record struct Entry(UInt128 Key, uint Type, long When, long At, int Length);

    /// <summary><paramref name="exe"/>: the name the compile ran under; <paramref name="keys"/>: the game's cache keys, which find a
    /// packaged game's files too. <paramref name="took"/>: how long the compile ran. <paramref name="held"/>: the bytes each file held
    /// when it ended, by name; null = not known. <paramref name="d3d11"/>: only D3D11 shaders were compiled;
    /// <paramref name="alsoD3D11"/>: D3D12 ones and these.
    /// InvalidOperationException when a file can't be read.</summary>
    public static PlayedCheck Read(string dir, string exe, HashSet<string> keys, DateTimeOffset ended, TimeSpan took, Func<string, long?> held, bool d3d11, bool alsoD3D11)
    {
        var files = new List<(string Path, List<Entry> Entries)>();
        if (Directory.Exists(dir))
            foreach (var path in Directory.EnumerateFiles(dir, "*.nvph"))
                if (Entries(path, exe, keys) is { } entries) files.Add((path, entries));

        if (files.Count > 0 && files.All(f => f.Entries.Count == 0) && files.Any(f => NvidiaAppCache.UsedBytes(f.Path) > 2 * Header))
            throw new InvalidOperationException("SCSKiller can't read this driver's cache files yet.");

        var done = ended.ToUnixTimeSeconds();
        var began = done - (long)took.TotalSeconds;
        var code = new Dictionary<UInt128, Entry>();
        var (ours, added) = (new List<(string Path, Entry E)>(), new List<(string Path, Entry E)>());
        var asked = new List<UInt128>();
        int? rays = 0;
        int raysUsed = 0, raysAdded = 0;
        foreach (var (path, entries) in files)
        {
            var end = held(Path.GetFileName(path));
            foreach (var e in entries)
                switch (e.Type)
                {
                    case Code:
                        code.TryAdd(e.Key, e);
                        (e.When <= done ? ours : added).Add((path, e));
                        break;
                    case Asked when e.When > done:
                        asked.Add(e.Key);
                        break;
                    case Ray when end == null:
                        rays = null;
                        break;
                    case Ray when e.At < end:
                        rays++;
                        if (e.When > done) raysUsed++;
                        break;
                    case Ray:
                        raysAdded++;
                        break;
                }
        }
        if (rays == null) (raysUsed, raysAdded) = (0, 0);

        // the asked entries of a D3D12 shader's code; the driver writes a second one per shader, whose key finds none
        var used = asked.Where(k => code.TryGetValue(Less16(k), out var c) && c.When <= done).Select(k => code[Less16(k)]).ToList();
        var playedD3D11 = used.Count == 0 && added.Count == 0 && asked.Count >= 20;
        if (d3d11 || code.Count == 0 || playedD3D11 && alsoD3D11)
        {
            var (mine, hits, news) = D3D11(files, began - 3, done, held);
            return new(mine, hits, 0, news, 0, null, 0, 0, false);
        }
        // its code was there before the compile began, some seconds for the driver's start aside: an earlier compile's or launch's
        var early = took > TimeSpan.Zero ? used.Count(c => c.When < began - 30) : 0;
        return new(ours.Count, used.Count, early, added.Count, SameCode(ours, added), rays, raysUsed, raysAdded, playedD3D11);
    }

    static UInt128 Less16(UInt128 key) => new((ulong)(key >> 64) - 16, (ulong)key);

    /// <summary>D3D11's entries have no time of their own making: the compile's are those from its first in the file to where
    /// the file ended then (<paramref name="held"/>; not known: its last), whatever their time, and what follows is the game's.</summary>
    static (int Compiled, int Used, int Added) D3D11(List<(string Path, List<Entry> Entries)> files, long began, long done, Func<string, long?> held)
    {
        var (mine, used, added) = (0, 0, 0);
        foreach (var (path, all) in files)
        {
            var first = all.FindIndex(e => e.When >= began && e.When <= done);
            var last = all.FindLastIndex(e => e.When >= began && e.When <= done);
            // the game may have used the last ones, or all of them
            if (held(Path.GetFileName(path)) is { } end) last = Math.Max(last, all.FindLastIndex(e => e.At < end));
            if (first < 0) first = last + 1;
            // the game may have used the first ones too, which gave them its time
            while (first > 0 && all[first - 1].When > done) first--;
            for (var i = 0; i < all.Count; i++)
            {
                if (all[i].Type != Asked) continue;
                if (i >= first && i <= last)
                {
                    mine++;
                    if (all[i].When > done) used++;
                }
                else if (i > last && all[i].When > done) added++;
            }
        }
        return (mine, used, added);
    }

    /// <summary>How many of <paramref name="added"/> hold the same content as one of <paramref name="ours"/>. Only lengths both
    /// have are read.</summary>
    static int SameCode(List<(string Path, Entry E)> ours, List<(string Path, Entry E)> added)
    {
        var lengths = added.Select(a => a.E.Length).ToHashSet();
        var codes = Hashes(ours.Where(o => lengths.Contains(o.E.Length))).ToHashSet();
        return codes.Count == 0 ? 0 : Hashes(added).Count(codes.Contains);

        static IEnumerable<UInt128> Hashes(IEnumerable<(string Path, Entry E)> of)
        {
            var body = new byte[1 << 16];
            foreach (var file in of.GroupBy(x => x.Path))
            {
                using var h = Open(file.Key);
                foreach (var (_, e) in file)
                {
                    var n = e.Length - 64;
                    if (body.Length < n) body = new byte[n];
                    if (Fill(h, body.AsSpan(0, n), e.At + Head) == n) yield return BinaryPrimitives.ReadUInt128LittleEndian(System.Security.Cryptography.SHA256.HashData(body.AsSpan(0, n)));
                }
            }
        }
    }

    /// <summary>The file's entries in its order; null: not this game's, or another layout with none.</summary>
    static List<Entry>? Entries(string path, string exe, HashSet<string> keys)
    {
        var known = NvidiaAppCache.Key(Path.GetFileName(path)) is { } key && keys.Contains(key);
        Microsoft.Win32.SafeHandles.SafeFileHandle file;
        try { file = Open(path); }
        // held by a process: the game's own is one more reason to wait, another program's says nothing
        catch (InvalidOperationException) when (!known) { return null; }
        catch (FileNotFoundException) { return null; }
        using (file)
        {
            var window = new byte[1 << 20];
            var (from, have) = (0L, Fill(file, window, 0));
            if (have < Header || !window.AsSpan(0, 4).SequenceEqual("nvph"u8)) return null;
            var name = window.AsSpan(NameAt, 300);
            if (name.IndexOf((byte)0) is > 0 and var end) name = name[..end];
            if (!known && !Encoding.UTF8.GetString(name).Equals(exe, StringComparison.OrdinalIgnoreCase)) return null;

            var o = new List<Entry>();
            var size = RandomAccess.GetLength(file);
            for (long at = Header; at + Head <= size;)
            {
                if (at < from || at + Head > from + have)
                    (from, have) = (at, Fill(file, window, at));
                if (have < Head) break;
                var e = window.AsSpan((int)(at - from), Head);
                var length = BinaryPrimitives.ReadUInt64LittleEndian(e[8..]);
                if (!e[..4].SequenceEqual("phwr"u8) || length is < 64 or > MaxBody || (long)length > size - at - 32) break;
                o.Add(new(new(BinaryPrimitives.ReadUInt64LittleEndian(e[64..]), BinaryPrimitives.ReadUInt64LittleEndian(e[72..])),
                    BinaryPrimitives.ReadUInt32LittleEndian(e[80..]), BinaryPrimitives.ReadUInt32LittleEndian(e[24..]), at, (int)length));
                at += 32 + (long)length;
            }
            return o;
        }
    }

    static Microsoft.Win32.SafeHandles.SafeFileHandle Open(string path)
    {
        try { return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception e) when (e is IOException and not FileNotFoundException or UnauthorizedAccessException)
        { throw new InvalidOperationException("The driver's cache is in use. Close the game, wait a few seconds and check again."); }
    }

    static int Fill(Microsoft.Win32.SafeHandles.SafeFileHandle file, Span<byte> into, long at)
    {
        var have = 0;
        while (have < into.Length && RandomAccess.Read(file, into[have..], at + have) is > 0 and var n) have += n;
        return have;
    }
}
