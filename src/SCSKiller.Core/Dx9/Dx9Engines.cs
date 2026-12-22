using SCSKiller.Core.Games;

namespace SCSKiller.Core.Dx9;

/// <summary>The engine of a DirectX 9 game, by a file only it ships, and the files where it keeps its shaders. The name is
/// only a label (the index's version, the logs, the game page): every engine is read the same way, by
/// <see cref="Dx9Carver"/> over the files and the containers <see cref="Dx9Unpack"/> decodes. The files named here are
/// read first, so a scan's quick look finds the shaders without reading the whole install.</summary>
public static class Dx9Engines
{
    public const string Generic = "DirectX 9";

    static readonly EnumerationOptions Shallow = new() { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, AttributesToSkip = 0 };
    static readonly EnumerationOptions Top = new() { IgnoreInaccessible = true, AttributesToSkip = 0 };

    static bool Any(string dir, string pattern, EnumerationOptions? o = null)
    {
        try { return Directory.Exists(dir) && GameFiles.EnumerateFiles(dir, pattern, o ?? Shallow).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static bool AnyDir(string dir, string pattern)
    {
        try { return Directory.Exists(dir) && GameFiles.EnumerateDirectories(dir, pattern).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The engine's name, <see cref="Generic"/> when no file tells. Checked in order: the first that matches.</summary>
    public static string Name(Game game)
    {
        var root = game.InstallDir;
        var exeDir = Path.GetDirectoryName(game.ExePath) ?? root;
        bool Has(string pattern) => Any(root, pattern);
        bool Beside(string pattern) => Any(exeDir, pattern, Top);
        if (Unity.UnityReader.Find(game) != null || Unity.UnityReader.OldDx9Data(game) != null || AnyDir(exeDir, "*_Data") && Beside("*.exe") && Any(exeDir, "mainData")) return "Unity";
        if (Has("*.upk") || Cooked(root)) return "Unreal Engine 3";
        // Irrational's Vengeance (BioShock, BioShock 2): baked packages under ContentBaked\pc
        if (AnyDir(root, "ContentBaked") && (Has("*.blk") || Has("*.bsm"))) return "Unreal Engine 2.5";
        if (Has("*.ukx") || Has("*.utx") && Has("*.u")) return "Unreal Engine 2";
        if (Has("*_dir.vpk") || Has("*.vcs") || Has("shaderapidx9.dll")) return "Source";
        if (Has("*.sdp") || Has("shaderpackage*")) return "Gamebryo";
        if (Has("*.bsa") || Has("NiDX9Renderer*.dll")) return "Gamebryo";
        if (Has("*.arc") && ArcMagic(root)) return "MT Framework";
        if (Has("CryRenderD3D9.dll") || Has("CrySystem.dll")) return "CryEngine 2";
        if (Beside("Microsoft.Xna.Framework*.dll") || Has("*.xnb")) return "XNA";
        if (Beside("data.win")) return "GameMaker";
        if (Beside("OgreMain*.dll")) return "Ogre";
        if (Has("*.ttarch") || Has("*.ttarch2")) return "Telltale Tool";
        if (Has("*.Arch00") || Has("*.arch01")) return "LithTech Jupiter EX";
        if (Has("*.rez")) return "LithTech";
        if (Has("*.forge")) return "Anvil";
        if (Has("*.fbrb")) return "Frostbite 1";
        if (Has("*.rpf")) return "RAGE";
        if (Has("*.iwd") || Has("*.ff") && Has("*.iwi")) return "IW engine";
        if (Has("*.gro")) return "Serious Engine";
        if (Has("all_*.bundle")) return "Diesel";
        if (Has("*.rpack")) return "Chrome Engine";
        if (AnyDir(root, "Cache.Windows") && Any(Path.Combine(root, "Cache.Windows"), "*.toc", Top)) return "Evolution Engine";   // Digital Extremes: The Darkness II
        if (Beside("acsetup.cfg") || Has("*.ags")) return "Adventure Game Studio";
        if (Beside("mmfs2.dll")) return "Clickteam Fusion";
        if (AnyDir(root, "Adobe AIR") || Has("*.swf") && AnyDir(root, "META-INF")) return "Adobe AIR";
        if (AnyDir(root, "renpy")) return "Ren'Py";
        if (Has("*.vshaders") || Has("*.vtex")) return "Vision";
        return Generic;
    }

    /// <summary>Unreal Engine 3's cooked content: a CookedPC* folder (CookedPC, CookedPCConsole) at the root or, as most have
    /// it, in the game's folder below it (Deadpool's DPGame\CookedPCConsole, whose packages are .xxx); or its loose
    /// Engine\Config\BaseEngine.ini, which Unreal Engine 4 and later pack.</summary>
    static bool Cooked(string root)
    {
        if (AnyDir(root, "CookedPC*") || File.Exists(GameFiles.Find(root, @"Engine\Config\BaseEngine.ini"))) return true;
        try { return Directory.Exists(root) && GameFiles.EnumerateDirectories(root).Any(d => AnyDir(d, "CookedPC*")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>MT Framework's .arc archives start with "ARC\0".</summary>
    static bool ArcMagic(string root)
    {
        Span<byte> b = stackalloc byte[4];
        try
        {
            foreach (var p in GameFiles.EnumerateFiles(root, "*.arc", Shallow).Take(3))
            {
                using var f = File.OpenRead(p);
                if (f.Read(b) == 4 && b.SequenceEqual("ARC\0"u8)) return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>Extensions of files that are shaders or shader packages whatever their engine: compiled effects (.fxo, .fxc,
    /// .cso), Source's .vcs, Gamebryo's .sdp, separate programs (.vso, .pso, .vsh, .psh), XNA's .xnb and Unreal Engine 3's
    /// shader caches (by name, <see cref="Named"/>).</summary>
    static readonly HashSet<string> ShaderExts = new(StringComparer.OrdinalIgnoreCase) { ".fxo", ".fxc", ".cso", ".vcs", ".sdp", ".vso", ".pso", ".vsh", ".psh", ".xnb", ".fxb", ".sha", ".shd" };

    /// <summary>A file read first: a shader extension, or "shader" in its path (RefShaderCache-PC-D3D-SM3.upk, Shaders.pak,
    /// shaderpackage001.sdp, a Shaders folder).</summary>
    public static bool Named(string installDir, string path) =>
        ShaderExts.Contains(Path.GetExtension(path)) || Path.GetRelativePath(installDir, path).Contains("shader", StringComparison.OrdinalIgnoreCase);

    /// <summary>Source's archive files that hold .vcs entries (each a raw copy of the .vcs, its LZMA blocks inside), by the
    /// package directories of the install; read first, as their names don't say. Unreadable directories are skipped.</summary>
    public static IEnumerable<string> SourceArchives(string installDir)
    {
        List<string> dirs;
        try { dirs = GameFiles.EnumerateFiles(installDir, "*_dir.vpk", Shallow).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var dir in dirs)
        {
            var indexes = new SortedSet<int>();
            try
            {
                using var pak = new ValvePak.Package();
                pak.Read(dir);
                foreach (var e in pak.Entries?.GetValueOrDefault("vcs") ?? []) indexes.Add(e.ArchiveIndex);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException or FormatException) { continue; }
            var prefix = dir[..^"_dir.vpk".Length];
            foreach (var i in indexes) yield return i == 0x7FFF ? dir : $"{prefix}_{i:000}.vpk";
        }
    }
}
