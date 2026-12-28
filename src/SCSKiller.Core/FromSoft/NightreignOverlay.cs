using System.Security.Cryptography;
using System.Text;
using SCSKiller.Core.Games;
using Tomlyn;
using Tomlyn.Model;

namespace SCSKiller.Core.FromSoft;

/// <summary>A single loose package, selected for this run. Never execute a profile or load its native extensions.</summary>
public sealed class NightreignOverlay
{
    public const string GameId = "steam:2622380";
    readonly string root;
    internal string Id { get; }

    NightreignOverlay(string dir)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        Id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root)));
        _ = Files();
    }

    public static NightreignOverlay Open(string path)
    {
        if (Directory.Exists(path)) return new(path);
        if (!path.EndsWith(".me3", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new ArgumentException("Choose a Nightreign mod folder or .me3 profile.");
        var profile = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path));
        if (profile == null || !profile.TryGetValue("profileVersion", out var v) || v is not "v1"
            || !profile.TryGetValue("supports", out var games) || games is not TomlTableArray supports
            || !supports.Any(t => t.TryGetValue("game", out var game) && game is "nightreign")
            || !profile.TryGetValue("packages", out var entries) || entries is not TomlTableArray { Count: 1 } packages
            || packages[0].Count != 1 || !packages[0].TryGetValue("path", out var p) || p is not string rel || string.IsNullOrWhiteSpace(rel))
            throw new ArgumentException("Expected a Nightreign v1 profile with one unconditional package path. Select its mod folder directly instead.");
        var parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var dir = Path.GetFullPath(GameFiles.Under(parent, rel));
        if (Path.IsPathRooted(rel) || Path.GetRelativePath(parent, dir).Split(Path.DirectorySeparatorChar)[0] == "..")
            throw new ArgumentException("Select a package outside the profile folder directly.");
        return new(dir);
    }

    internal Dictionary<string, FileInfo> Files()
    {
        var files = new Dictionary<string, FileInfo>();
        foreach (var name in FromSoftReader.ShaderFiles)
        {
            var f = new FileInfo(GameFiles.Find(root, name[1..].Replace('/', '\\')));
            try { _ = f.Length; }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            files.Add(name, f);
        }
        if (files.Count == 0) throw new InvalidDataException("No recognized Nightreign bundles in the mod's shader folder.");
        return files;
    }

    internal string Stamp() => "|nightreign:" + Id + string.Concat(Files().Select(x =>
        $"|{x.Key}:{x.Value.Length}:{x.Value.LastWriteTimeUtc.Ticks}:{App.KeyFiles.Identity(x.Value.FullName)}"));
}
