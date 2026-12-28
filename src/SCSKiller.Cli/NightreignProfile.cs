using SCSKiller.Core.FromSoft;
using SCSKiller.Core.Games;
using Tomlyn;
using Tomlyn.Model;

namespace SCSKiller.Cli;

/// <summary>Only the package path is needed. Never run the profile or load native extensions.</summary>
public static class NightreignProfile
{
    public static NightreignOverlay Open(string path)
    {
        if (Directory.Exists(path)) return new(path);
        if (!path.EndsWith(".me3", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new ArgumentException("Choose a Nightreign mod folder or .me3 profile.");
        TomlTable? profile;
        try { profile = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path)); }
        catch (TomlException e) { throw new ArgumentException("Invalid TOML in the Nightreign ME3 profile.", e); }
        if (profile == null || !profile.TryGetValue("profileVersion", out var v) || v is not "v1"
            || !profile.TryGetValue("supports", out var games) || games is not TomlTableArray supports
            || !supports.Any(t => t.TryGetValue("game", out var game) && game is "nightreign")
            || !profile.TryGetValue("packages", out var entries) || entries is not TomlTableArray { Count: 1 } packages
            || packages[0].Count != 1 || !packages[0].TryGetValue("path", out var p) || p is not string rel || string.IsNullOrWhiteSpace(rel))
            throw new ArgumentException("Expected a Nightreign v1 profile with one unconditional package path. Select its mod folder directly instead.");
        // A Windows path can appear in the same profile on Linux.
        if (Path.IsPathRooted(rel) || rel.StartsWith('\\') || rel is [_, ':', ..])
            throw new ArgumentException("The ME3 package path must be relative to the profile.");
        var parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var dir = Path.GetFullPath(GameFiles.Under(parent, rel));
        if (Path.GetRelativePath(parent, dir).Split(Path.DirectorySeparatorChar)[0] == "..")
            throw new ArgumentException("Select a package outside the profile folder directly.");
        return new(dir);
    }
}
