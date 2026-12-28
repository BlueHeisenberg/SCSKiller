using System.Security.Cryptography;
using System.Text;
using SCSKiller.Core.Games;

namespace SCSKiller.Core.FromSoft;

/// <summary>A single loose package, selected for this run.</summary>
public sealed class NightreignOverlay
{
    public const string GameId = "steam:2622380";
    readonly string root;
    internal string Id { get; }

    public NightreignOverlay(string dir)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        Id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root)));
        _ = Files();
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
