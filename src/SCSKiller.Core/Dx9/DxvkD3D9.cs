using System.Security.Cryptography;
using SCSKiller.Core.Games;
using SCSKiller.Core.Warming;

namespace SCSKiller.Core.Dx9;

/// <summary>DXVK's d3d9.dll (DXVK 3.2.1, zlib licence), shipped in native\dxvk\x32 and native\dxvk\x64 from the release
/// proxy/CMakeLists.txt downloads, both pinned here by SHA-256. Beside a DirectX 9 game's exe it runs the game on Vulkan:
/// NVIDIA's DirectX 9 driver keeps no shader cache (measured), its Vulkan driver keeps one keyed on the exe's file name, which
/// scskiller_warm9 (staged under the game's exe name, on the same DLL) fills (<see cref="Dx9Plan"/>).
/// SCSKiller only ever puts it beside an exe whose folder has no d3d9.dll, and takes it out only while its bytes are still the
/// release's: a d3d9.dll the game ships, a mod's, or a DXVK the user put there is never touched. Its own place is recorded
/// (GameRecord.Dxvk9Dll) so an uninstall finds it without a scan. Never in a folder with anti-cheat, and in a VAC game's only when its page's switch is on: the caller checks
/// (ScsKiller.RefuseAntiCheat) before <see cref="Install"/>.</summary>
public static class DxvkD3D9
{
    public const string Version = "3.2.1", Dll = "d3d9.dll";

    /// <summary>SHA-256 of the release's x32\d3d9.dll and x64\d3d9.dll (dxvk-3.2.1.tar.gz, itself pinned in proxy/CMakeLists.txt).</summary>
    public const string Sha256X86 = "a55b3977be2d0772acdecab9c8dd77737ca796482cc9153ebd98e4a915bcfa99",
        Sha256X64 = "4dfa75535232d7197e20d03a04e4929883d0c8090338cd3d6a9d611d9bedb3db";

    /// <summary>What is in a game's exe folder under d3d9.dll: nothing, SCSKiller's DXVK, another DXVK (the game's or the
    /// user's own), or something else (a mod, the DirectX 9 recorder, the game's own wrapper).</summary>
    public enum Kind { None, Ours, OtherDxvk, Foreign }

    public const string ForeignReason = "another d3d9.dll is beside its exe (a mod's or the game's own): SCSKiller doesn't replace it with DXVK";
    public const string MissingReason = "DXVK's d3d9.dll isn't next to the app (native\\dxvk): reinstall SCSKiller";

    /// <summary>The d3d9.dll path beside <paramref name="exe"/>, or where the game loads it from (<see cref="Dx9Games.DllDir"/>),
    /// as Windows finds it: case-insensitive on Linux too.</summary>
    public static string Beside(string exe) => GameFiles.Find(Dx9Games.DllDir(exe), Dll);

    public static Kind Of(string exe)
    {
        string dll;
        try { dll = Beside(exe); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return Kind.Foreign; }
        if (!File.Exists(dll)) return Kind.None;
        if (IsOurs(dll)) return Kind.Ours;
        return ReShade.IsDxvk(dll) ? Kind.OtherDxvk : Kind.Foreign;
    }

    /// <summary>The file is one of the two release DLLs, byte for byte.</summary>
    public static bool IsOurs(string dll) => Sha256(dll) is { } h && (h == Sha256X86 || h == Sha256X64);

    static string? Sha256(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return f.Length > 64 << 20 ? null : Convert.ToHexStringLower(SHA256.HashData(f));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The shipped DLL of a game's bitness, while its bytes are the release's; null when it is missing or changed.</summary>
    public static string? Bundled(bool x86) =>
        NativeTools.Find(Path.Combine("dxvk", x86 ? "x32" : "x64", Dll)) is { } p && Sha256(p) == (x86 ? Sha256X86 : Sha256X64) ? p : null;

    /// <summary>The DXVK d3d9.dll the game runs on, which the warm stages with it: the one beside its exe when it is a DXVK
    /// (SCSKiller's or another), else the shipped one of its bitness (the game gets it at <see cref="Install"/>); null: neither.</summary>
    public static string? ForWarm(Game game) =>
        Of(game.ExePath) is Kind.Ours or Kind.OtherDxvk ? Beside(game.ExePath) : Of(game.ExePath) == Kind.None ? Bundled(GameFiles.Is32Bit(game.ExePath)) : null;

    /// <summary>The game's dxvk.conf beside its exe, which DXVK reads from the folder it starts in: the warm stages it so it
    /// builds what the game builds; null when there is none, or it is SCSKiller's, which only turns the overlay on.</summary>
    public static string? Config(Game game)
    {
        try { return Path.GetDirectoryName(Path.GetFullPath(game.ExePath)) is { } dir && GameFiles.Find(dir, Dx9Games.Conf) is var c && File.Exists(c) && !Dx9Games.OurConf(c) ? c : null; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    /// <summary>Why the game can't compile through DXVK here; null when it can.</summary>
    public static string? Blocker(Game game) => Of(game.ExePath) switch
    {
        Kind.Foreign => ForeignReason,
        Kind.None when Bundled(GameFiles.Is32Bit(game.ExePath)) == null => MissingReason,
        _ => Dx9Games.Blocker(game.ExePath),
    };

    /// <summary>Puts the shipped DLL of the game's bitness beside its exe when its folder has no d3d9.dll; returns the d3d9.dll
    /// the game now runs on (ours, or a DXVK already there), or throws InvalidOperationException with why it can't.
    /// Written to a temporary name first and moved into place without overwriting, so a d3d9.dll that appears meanwhile
    /// (the game's update) stays.</summary>
    public static string Install(Game game, Action<string>? log = null)
    {
        var kind = Of(game.ExePath);
        try { Dx9Games.InstallLoader(game.ExePath); }
        catch (InvalidOperationException e) { throw new InvalidOperationException($"{game.Name}: {e.Message}", e); }
        if (kind is Kind.Ours or Kind.OtherDxvk) return Beside(game.ExePath);
        if (kind == Kind.Foreign) throw new InvalidOperationException($"{game.Name}: {ForeignReason}");
        var x86 = GameFiles.Is32Bit(game.ExePath);
        var from = Bundled(x86) ?? throw new InvalidOperationException($"{game.Name}: {MissingReason}");
        var to = Path.Combine(Dx9Games.DllDir(game.ExePath), Dll);
        var tmp = $"{to}.{Guid.NewGuid():N}.scskiller-new";
        try
        {
            File.Copy(from, tmp);
            if (Sha256(tmp) != (x86 ? Sha256X86 : Sha256X64)) throw new IOException($"the copy of {from} doesn't match DXVK {Version}'s");
            File.Move(tmp, to, overwrite: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); }
            catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException) { }   // a leftover temp name, never the game's
            if (Of(game.ExePath) is Kind.Ours or Kind.OtherDxvk) return Beside(game.ExePath);   // another of our runs placed it
            throw new InvalidOperationException($"{game.Name}: DXVK couldn't be put beside its exe ({e.Message})", e);
        }
        log?.Invoke($"{game.Name}: runs on DXVK {Version} ({(x86 ? "x32" : "x64")}\\d3d9.dll in {Path.GetDirectoryName(to)}) from now on, so its DirectX 9 shaders compile into the driver's Vulkan cache");
        return to;
    }

    /// <summary>Takes SCSKiller's DLL out of <paramref name="dll"/>'s place when its bytes are still the release's, and what went
    /// with it (<see cref="Dx9Games.RemoveCompanions"/>). True when
    /// nothing of SCSKiller's is left there (taken out, gone, or never ours); false with <paramref name="why"/> when it is held.</summary>
    public static bool Remove(string dll, out string? why)
    {
        why = null;
        try
        {
            if (File.Exists(dll) && IsOurs(dll)) File.Delete(dll);
            foreach (var dir in Dx9Games.ExeDirs(Path.GetDirectoryName(dll)!)) Dx9Games.RemoveCompanions(dir);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            why = e.Message;   // the game runs: tried again at the next removal
            return false;
        }
    }
}
