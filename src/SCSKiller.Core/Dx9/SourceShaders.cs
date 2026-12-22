using System.Buffers.Binary;
using SCSKiller.Core.Games;

namespace SCSKiller.Core.Dx9;

/// <summary>A Source game's shaders: its .vcs files (version 6), in its archives or loose, each with every combination of one shader's
/// options in LZMA blocks. A few with thousands of static combinations hold a million programs between them, of which a game uses
/// some dozens, more than NVIDIA's Vulkan cache addresses: every other file is read whole first, then theirs a combination
/// of each at a time, until the plan is full (<see cref="Dx9Plan.MaxShaders"/>).</summary>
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

    /// <summary>Calls <paramref name="block"/> with each LZMA block's archive, offset in it and whether its shader is one of many combinations, until <paramref name="enough"/>;
    /// <paramref name="unread"/> hears of the files that didn't fit whole. Returns the bytes read.</summary>
    public static long Blocks(string exeDir, Action<string, long, bool> block, Func<bool> enough, CancellationToken ct, Action<string, string>? unread)
    {
        long read = 0;
        var many = new List<(Vcs File, byte[] Bytes, int Combos)>();
        foreach (var v in Files(exeDir))
        {
            if (enough()) return read;
            ct.ThrowIfCancellationRequested();
            var b = new byte[v.Length];
            using (var h = File.OpenHandle(v.Archive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (RandomAccess.Read(h, b, v.Offset) != b.Length) continue;
            if (U(b, 0) != 6) continue;   // version 4 and older: shader model 1
            read += b.Length;
            var combos = U(b, 20);
            if (combos == 0 || combos >= (b.Length - 28) / 8) continue;
            if (combos > ManyCombos) { many.Add((v, b, (int)combos)); continue; }
            for (var k = 0; k < combos; k++) Combo(v, b, k, false);
        }
        for (var k = 0; many.Any(m => k < m.Combos); k++)
            foreach (var m in many.Where(m => k < m.Combos))
            {
                ct.ThrowIfCancellationRequested();
                if (enough())
                {
                    foreach (var g in many.Where(x => k < x.Combos).GroupBy(x => x.File.Archive))
                        unread?.Invoke(g.Key, $"{g.Count()} shaders of many combinations read up to what the driver's cache holds, the rest compiled as the game uses them");
                    return read;
                }
                Combo(m.File, m.Bytes, k, true);
            }
        return read;

        static uint U(byte[] b, long at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan((int)at));

        // one static combination's blocks: every dynamic one of it, which the game makes together
        void Combo(Vcs v, byte[] b, int k, bool isMany)
        {
            if (U(b, 28 + 8 * k) == uint.MaxValue) return;   // the table's end
            for (long at = U(b, 32 + 8 * k); at + 4 <= b.Length;)
            {
                var head = U(b, at);
                var size = head & 0x3FFFFFFF;
                at += 4;
                if (head == uint.MaxValue || head >> 30 != 1 || size > b.Length - at) break;
                block(v.Archive, v.Offset + at, isMany);
                at += size;
            }
        }
    }
}
