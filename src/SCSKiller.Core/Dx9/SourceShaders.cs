using System.Buffers.Binary;
using SCSKiller.Core.Games;

namespace SCSKiller.Core.Dx9;

/// <summary>A Source game's shaders: its .vcs files (version 6), in its archives or loose, each with every combination of one shader's
/// options in LZMA blocks. A shader with thousands of static combinations holds a million programs between a dozen files,
/// of which a game uses some dozens, and NVIDIA's Vulkan cache addresses 4 GB: those files are left for the game to compile
/// as it plays (<see cref="ManyCombos"/>), every other is read whole.</summary>
static class SourceShaders
{
    public const int ManyCombos = 1000;

    static readonly EnumerationOptions Deep = new() { RecurseSubdirectories = true, MaxRecursionDepth = 5, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

    /// <summary>The archives in the order a game mounts them: its own, then Half-Life 2's and the platform's, which every Source
    /// game falls back on.</summary>
    static List<string> Archives(string exeDir) => GameFiles.EnumerateFiles(exeDir, "*_dir.vpk", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true })
        .OrderBy(p => Path.GetFileName(p) is var n && n.StartsWith("platform", StringComparison.OrdinalIgnoreCase) ? 2 : n.StartsWith("hl2", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
        .ThenBy(p => p, GameFiles.PathOrder).ToList();

    /// <summary>Loose ones in &lt;mod&gt;\shaders, which win over the archives'.</summary>
    static IEnumerable<string> Loose(string exeDir) => GameFiles.EnumerateDirectories(exeDir).Select(m => GameFiles.Find(m, "shaders")).Where(Directory.Exists)
        .SelectMany(s => GameFiles.EnumerateFiles(s, "*.vcs", Deep)).Order(GameFiles.PathOrder);

    sealed record Vcs(string Name, string Archive, long Offset, int Length);

    /// <summary>The .vcs files the game uses on DirectX 9 on Windows: the first archive's of each name, without the OpenGL and
    /// Linux ones, the debug ones, and a ps_2_0 one that has a newer form for the same shader.</summary>
    static List<Vcs> Files(string exeDir)
    {
        var all = new Dictionary<string, Vcs>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Loose(exeDir))
            if (new FileInfo(f).Length is > 28 and < 256 << 20 and var length) all.TryAdd(Path.GetFileNameWithoutExtension(f), new Vcs(Path.GetFileNameWithoutExtension(f), f, 0, (int)length));
        foreach (var dir in Archives(exeDir))
        {
            using var pak = new ValvePak.Package();
            pak.Read(dir);
            foreach (var e in pak.Entries?.GetValueOrDefault("vcs") ?? [])
                if (e.ArchiveIndex != 0x7FFF && e.SmallData.Length == 0 && e.Length > 28)
                    all.TryAdd(e.FileName, new Vcs(e.FileName, $"{dir[..^"dir.vpk".Length]}{e.ArchiveIndex:D3}.vpk", e.Offset, (int)e.Length));
        }
        bool Has(string n, string part) => n.Contains(part, StringComparison.OrdinalIgnoreCase);
        return all.Values.Where(v => !Has(v.Name, "_togl") && !Has(v.Name, "_linux") && !Has(v.Name, "debug")
                && !(v.Name.EndsWith("_ps20", StringComparison.OrdinalIgnoreCase) && (all.ContainsKey(v.Name + "b") || all.ContainsKey(v.Name[..^2] + "30"))))
            .OrderBy(v => v.Archive, GameFiles.PathOrder).ThenBy(v => v.Offset).ToList();
    }

    /// <summary>Calls <paramref name="block"/> with each LZMA block's archive and offset in it, until <paramref name="enough"/>;
    /// <paramref name="unread"/> hears of the files left out for their combinations. Returns the bytes read.</summary>
    public static long Blocks(string exeDir, Action<string, long> block, Func<bool> enough, CancellationToken ct, Action<string, string>? unread)
    {
        long read = 0;
        var many = new Dictionary<string, int>();
        foreach (var v in Files(exeDir))
        {
            if (enough()) return read;
            ct.ThrowIfCancellationRequested();
            var b = new byte[v.Length];
            using (var h = File.OpenHandle(v.Archive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (RandomAccess.Read(h, b, v.Offset) != b.Length) continue;
            uint U(long at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan((int)at));
            if (U(0) != 6) continue;   // version 4 and older: shader model 1
            read += b.Length;
            var combos = U(20);
            if (combos == 0 || combos >= (b.Length - 28) / 8) continue;
            if (combos > ManyCombos) { many[v.Archive] = many.GetValueOrDefault(v.Archive) + 1; continue; }
            for (var k = 0; k < combos; k++)
            {
                if (U(28 + 8 * k) == uint.MaxValue) continue;   // the table's end
                for (long at = U(32 + 8 * k); at + 4 <= b.Length;)
                {
                    var head = U(at);
                    var size = head & 0x3FFFFFFF;
                    at += 4;
                    if (head == uint.MaxValue || head >> 30 != 1 || size > b.Length - at) break;
                    block(v.Archive, v.Offset + at);
                    at += size;
                }
            }
        }
        foreach (var (archive, n) in many) unread?.Invoke(archive, $"{n} shaders with more than {ManyCombos:N0} combinations each, compiled as the game uses them");
        return read;
    }
}
