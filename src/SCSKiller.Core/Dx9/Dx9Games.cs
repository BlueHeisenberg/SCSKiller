using System.Text;
using SCSKiller.Core.Games;

namespace SCSKiller.Core.Dx9;

/// <summary>DirectX 9 games that don't load d3d9.dll from beside their exe, so DXVK's goes elsewhere or needs help:
///   - Source: shaderapidx9.dll, in bin or, for a 64-bit game, bin\win64 (Garry's Mod) or bin\x64, imports it, and the game
///     loads its DLLs with the search starting in their own folder. DXVK's goes there; its dxvk.conf stays beside the exe,
///     where DXVK looks. Black Mesa isn't one of these: it ships its own DXVK, for which its launcher has a mode.
///   - Terraria: XNA 4 lives in Windows' own folder and asks for "d3d9.dll" by name, which Windows never looks for beside the
///     game, but it gives a DLL already loaded under that name. A small .NET class (SCSKillerXna.dll), named by the game's
///     .exe.config as its AppDomainManager, loads DXVK's before the game's first line.</summary>
public static class Dx9Games
{
    public const string XnaDll = "SCSKillerXna.dll";
    public const string XnaConfigReason = "another program's .exe.config is beside its exe: SCSKiller doesn't replace it to load DXVK";

    /// <summary>What <see cref="XnaDll"/>'s .exe.config holds: its bytes tell SCSKiller's from the game's or a mod's.</summary>
    const string XnaConfig = """
        <?xml version="1.0" encoding="utf-8"?>
        <!-- SCSKiller: loads DXVK before XNA -->
        <configuration>
          <runtime>
            <appDomainManagerAssembly value="SCSKillerXna, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null" />
            <appDomainManagerType value="SCSKillerXna" />
          </runtime>
        </configuration>

        """;

    static string Dir(string exe) => Path.GetDirectoryName(Path.GetFullPath(exe))!;
    static bool Named(string exe, string name) => Path.GetFileName(exe).Equals(name, StringComparison.OrdinalIgnoreCase);

    static readonly string[] SourceBins = [@"bin\win64", @"bin\x64", "bin"];

    /// <summary>The folder a Source game's renderer of the exe's bitness is in; null for a game that isn't one.</summary>
    public static string? SourceBin(string exe)
    {
        if (Named(exe, "bms.exe")) return null;
        foreach (var bin in SourceBins)
            if (GameFiles.Find(Dir(exe), bin + @"\shaderapidx9.dll") is var dll && File.Exists(dll) && GameFiles.Is32Bit(dll) == GameFiles.Is32Bit(exe)) return Path.GetDirectoryName(dll);
        return null;
    }

    /// <summary>Terraria on XNA: its .xnb content, and neither FNA nor MonoGame (which draw another way) beside the exe.</summary>
    public static bool IsTerraria(string exe) => Named(exe, "Terraria.exe") && Dir(exe) is var d && Directory.Exists(GameFiles.Find(d, "Content"))
        && !File.Exists(GameFiles.Find(d, "FNA.dll")) && !File.Exists(GameFiles.Find(d, "MonoGame.Framework.dll"));

    /// <summary>The folder the game loads d3d9.dll from.</summary>
    public static string DllDir(string exe) => SourceBin(exe) ?? Dir(exe);

    /// <summary>Where the exe of a d3d9.dll placed in <see cref="DllDir"/> may be: its folder, and the one above a bin on the way.</summary>
    internal static IEnumerable<string> ExeDirs(string dllDir)
    {
        yield return dllDir;
        for (var d = new DirectoryInfo(dllDir); d?.Parent != null && d.FullName.Length + 6 >= dllDir.Length; d = d.Parent)
            if (d.Name.Equals("bin", StringComparison.OrdinalIgnoreCase)) yield return d.Parent.FullName;
    }

    /// <summary>XNA's own assembly, whose shaders draw what a game gives none for. Null: not there.</summary>
    internal static string? XnaFramework()
    {
        var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "assembly", "GAC_32", "Microsoft.Xna.Framework.Graphics",
            "v4.0_4.0.0.0__842cf8be1de50553", "Microsoft.Xna.Framework.Graphics.dll");
        return File.Exists(p) ? p : null;
    }

    static string? BundledXna() => Warming.NativeTools.Find(Path.Combine("dxvk", "xna", XnaDll));

    static bool OurXnaConfig(string path)
    {
        try { return new FileInfo(path) is { Exists: true, Length: < 4096 } && File.ReadAllText(path).ReplaceLineEndings("\n") == XnaConfig.ReplaceLineEndings("\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Why DXVK can't be loaded into the game; null when it can, and for a game that needs no help.</summary>
    internal static string? Blocker(string exe) => !IsTerraria(exe) ? null
        : BundledXna() == null ? $"{XnaDll} isn't next to the app (native\\dxvk\\xna): reinstall SCSKiller"
        : File.Exists(exe + ".config") && !OurXnaConfig(exe + ".config") ? XnaConfigReason : null;

    /// <summary>Terraria's loader beside the exe: the class first, as a config naming one that isn't there stops the game.</summary>
    internal static void InstallLoader(string exe)
    {
        if (!IsTerraria(exe)) return;
        if (Blocker(exe) is { } why) throw new InvalidOperationException(why);
        try
        {
            File.Copy(BundledXna()!, Path.Combine(Dir(exe), XnaDll), overwrite: true);
            if (!OurXnaConfig(exe + ".config"))
                using (var f = new FileStream(exe + ".config", FileMode.CreateNew)) f.Write(Encoding.UTF8.GetBytes(XnaConfig.ReplaceLineEndings("\r\n")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(Path.Combine(Dir(exe), XnaDll)) && OurXnaConfig(exe + ".config")) return;   // held by the running game: in place already
            throw new InvalidOperationException($"what loads DXVK couldn't be put beside its exe ({e.Message})", e);
        }
    }

    /// <summary>Takes out of the exe's folder what SCSKiller put there besides DXVK: the loader's config, then its class, and
    /// its dxvk.conf.</summary>
    internal static void RemoveCompanions(string exeDir)
    {
        if (!Directory.Exists(exeDir)) return;
        foreach (var c in GameFiles.EnumerateFiles(exeDir, "*.exe.config").Where(OurXnaConfig).ToList()) File.Delete(c);
        if (GameFiles.Find(exeDir, XnaDll) is var xna && File.Exists(xna)) File.Delete(xna);
        if (Path.Combine(exeDir, Conf) is var conf && OurConf(conf)) File.Delete(conf);
    }

    public const string Conf = "dxvk.conf";
    const string ConfMark = "# SCSKiller: DXVK's overlay";

    /// <summary>A dxvk.conf SCSKiller wrote; any other is the game's or the user's, never touched.</summary>
    public static bool OurConf(string path)
    {
        try { return File.Exists(path) && File.ReadLines(path).FirstOrDefault()?.StartsWith(ConfMark, StringComparison.Ordinal) == true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The game has a dxvk.conf of its own: its overlay is that file's.</summary>
    public static bool ForeignConf(string exe) => GameFiles.Find(Dir(exe), Conf) is var c && File.Exists(c) && !OurConf(c);

    /// <summary>DXVK's overlay (the graphics card, FPS, and a note while it compiles) on or off, through a dxvk.conf beside the
    /// exe; read when the game starts. A dxvk.conf that isn't SCSKiller's stays as it is.</summary>
    public static void SetOverlay(string exe, bool on)
    {
        if (ForeignConf(exe)) return;
        var path = Path.Combine(Dir(exe), Conf);
        if (on) File.WriteAllText(path, $"{ConfMark}. Turn it off on the game's page.\r\ndxvk.hud = devinfo,fps,compiler\r\n");
        else if (File.Exists(path)) File.Delete(path);
    }
}
