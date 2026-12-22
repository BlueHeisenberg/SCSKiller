using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SCSKiller.Core.Games;

/// <summary>Installed Steam games from libraryfolders.vdf + appmanifest_*.acf. Tools and applications installed like
/// games (SteamVR, Lossless Scaling, redistributables, runtimes) are left out by Steam's own app type, from
/// appcache/appinfo.vdf, except a Tool whose exe is an Unreal game build (a game's benchmark); if that file is missing or
/// unreadable everything installed is kept.</summary>
public sealed partial class SteamSource(string? steamRoot = null) : IGameSource, ILeavesOut
{
    public Store Store => Store.Steam;

    public Func<string, bool> LeftOut { get; set; } = _ => false;

    (string Stamp, HashSet<uint> Asked, Dictionary<uint, string> Types)? _types;   // appinfo.vdf is only re-read when it changes

    readonly System.Collections.Concurrent.ConcurrentDictionary<uint, byte> _noExeLogged = new(), _typeLogged = new();   // once per app and process, not every scan

    /// <summary>Games listed before, by id: a game's exe is reused while its build and install folder are the same and the
    /// exe is there, instead of looking through its folders again.</summary>
    public IReadOnlyDictionary<string, Game>? Known { get; set; }

    /// <summary>A library or game folder that couldn't be read (a broken junction): skipped, the rest still listed.</summary>
    public IProgress<string>? Log { get; set; }

    public IReadOnlyList<Game> Discover()
    {
        var root = steamRoot ?? Root();
        var installed = new List<(uint Id, Game Game)>();
        var noExe = new List<(uint Id, string Name, string Install)>();
        // Steam's info of every installed app, read once and only when a game's exe is looked for
        Dictionary<uint, Dictionary<string, object>>? infos = null;
        Dictionary<string, object>? Info(uint id)
        {
            if (infos == null)
            {
                var ids = new HashSet<uint> { id };
                foreach (var lib in Libraries(root).Where(l => !LeftOut(l) && !SteamManifests.Silent(l)))
                    try { ids.UnionWith(Manifests(Path.Combine(lib, "steamapps")).Select(SteamManifests.Named)); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                infos = Apps(AppInfoPath(root), ids, null, null, out _, new()) ?? [];
            }
            return infos.GetValueOrDefault(id);
        }
        foreach (var lib in Libraries(root).Where(l => !LeftOut(l)))
            try
            {
                if (SteamManifests.Silent(lib))
                {
                    Unreached[lib] = 0;
                    Log?.Report($"Steam: library {lib} skipped: it doesn't answer");
                    continue;
                }
                var apps = Path.Combine(lib, "steamapps");
                string[] manifests;
                try { manifests = [.. Manifests(apps)]; }
                catch (DirectoryNotFoundException) { manifests = []; }
                Unreached.TryRemove(lib, out _);
                foreach (var acf in manifests)
                    try
                    {
                        var text = File.ReadAllText(acf);
                        string? V(string key) => Values(text, key).FirstOrDefault();
                        if (!uint.TryParse(V("appid"), out var id) || V("installdir") is not { } dir) continue;
                        if (!int.TryParse(V("StateFlags"), out var flags) || (flags & 4) == 0) continue;   // 4 = fully installed
                        var install = Path.Combine(apps, "common", dir);
                        if (LeftOut(install)) continue;
                        var build = V("buildid");
                        if (SteamManifests.Silent(install))   // a link to a drive that doesn't answer: as the last discovery had it
                        {
                            Log?.Report($"Steam: {install} isn't read: where it leads doesn't answer");
                            installed.AddRange((Known?.Values ?? []).Where(k => AppId(k.Id) == id && k.InstallDir.Equals(install, StringComparison.OrdinalIgnoreCase)).Select(k => (id, k)));
                            continue;
                        }
                        if (Collections.Expand(new Game($"steam:{id}", V("name") ?? dir, Store.Steam, install, "", build), LeftOut) is { Count: > 0 } games)
                        {
                            installed.AddRange(games.Where(g => !LeftOut(g.InstallDir)).Select(g => (id, g)));
                            continue;
                        }
                        var exe = Known?.GetValueOrDefault($"steam:{id}") is { Version: { } was } k && was == build && k.InstallDir.Equals(install, StringComparison.OrdinalIgnoreCase)
                            && File.Exists(k.ExePath) && !GameFiles.NotTheGameExe(install, k.ExePath) ? k.ExePath
                            : GameFiles.FindExe(install, steamLaunch: LaunchExe(Info(id), Values(text, "BetaKey").LastOrDefault()));   // MountedConfig's, after UserConfig's
                        if (exe == null)
                        {
                            noExe.Add((id, V("name") ?? dir, install));
                            continue;
                        }
                        installed.Add((id, new Game($"steam:{id}", V("name") ?? dir, Store.Steam, install, exe, build)));
                    }
                    // one unreadable game never drops the store, and keeps its records: CleanUninstalled needs its manifest and exe gone
                    catch (Exception e) when (e is not OperationCanceledException) { Log?.Report($"Steam: {acf} skipped: {e.GetType().Name}: {e.Message}"); }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (Offline(e) || Refused(e)) Unreached[lib] = 0;
                else Unreached.TryRemove(lib, out _);
                Log?.Report($"Steam: library {lib} skipped: {e.Message}");
            }
        var types = TypesOf(Path.Combine(root, "appcache", "appinfo.vdf"), installed.Select(a => a.Id).Concat(noExe.Select(a => a.Id)).ToHashSet());
        foreach (var (id, name, install) in noExe)   // a redistributable or soundtrack has no exe by design
            if ((types?.TryGetValue(id, out var t) != true || IsGameType(t!)) && _noExeLogged.TryAdd(id, 0))
                Log?.Report($"Steam: {name} ({id}) left out: no game exe found in {install}");
        var played = new List<Game>();
        foreach (var (id, game) in installed)
            if (types?.TryGetValue(id, out var t) != true || IsGameType(t!) || t!.Equals("tool", StringComparison.OrdinalIgnoreCase) && GameFiles.IsGameShipping(game.ExePath))
                played.Add(game);
            else if (_typeLogged.TryAdd(id, 0)) Log?.Report($"Steam: {game.Name} ({id}) left out: Steam lists it as type {t}");
        return played;
    }

    /// <summary>The Steam app id in a game id: "steam:&lt;app&gt;", or "steam:&lt;app&gt;:&lt;game&gt;" for a game of a
    /// collection (<see cref="Collections"/>); null for any other id.</summary>
    public static uint? AppId(string gameId) =>
        gameId.StartsWith("steam:", StringComparison.Ordinal) && gameId.AsSpan(6) is var rest
        && uint.TryParse(rest[..(rest.IndexOf(':') is var i and >= 0 ? i : rest.Length)], System.Globalization.NumberStyles.None, null, out var id) ? id : null;

    /// <summary>Steam's app types that are played: "Game" and "Demo" (not Tool, Application, Config, DLC, Music, Video...).</summary>
    public static bool IsGameType(string type) => type.Equals("game", StringComparison.OrdinalIgnoreCase) || type.Equals("demo", StringComparison.OrdinalIgnoreCase);

    Dictionary<uint, string>? TypesOf(string appinfo, HashSet<uint> ids)
    {
        var stamp = AppInfoStamp(appinfo);
        lock (_gate)
        {
            if (_types is { } c && c.Stamp == stamp && ids.IsSubsetOf(c.Asked)) return c.Types;
            var partly = new UnreadShards();
            var types = AppTypes(appinfo, ids, partly, out var whole);
            _types = types == null || !(whole || partly.Why != null && partly.Lasting) ? null : (stamp, ids, types);
            return types;
        }
    }

    readonly object _gate = new();

    /// <summary>common/type of the given app ids from appinfo.vdf; see <see cref="Apps"/>.</summary>
    public static Dictionary<uint, string>? AppTypes(string path, IReadOnlySet<uint> ids) => AppTypes(path, ids, null, out _);

    static Dictionary<uint, string>? AppTypes(string path, IReadOnlySet<uint> ids, UnreadShards? partly, out bool whole)
    {
        if (Apps(path, ids, null, null, out whole, partly) is not { } apps) return null;
        var types = new Dictionary<uint, string>();
        foreach (var (id, app) in apps)
            if (app.GetValueOrDefault("common") is Dictionary<string, object> common && common.GetValueOrDefault("type") is string type) types[id] = type;
        return types;
    }

    /// <summary>Steam's library folders (libraryfolders.vdf; Steam's own folder when it lists none), full paths.</summary>
    public static IReadOnlyList<string> Libraries(string root)
    {
        var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
        var libraries = File.Exists(vdf) ? Values(File.ReadAllText(vdf), "path").Select(p => LibraryPath(root, p)).OfType<string>().ToList() : [];
        // Steam's folder without steamapps (a game's bundled platform\steam) is no library, as the proxy's vac_now takes it
        if (libraries.Count == 0 && !Absent(Path.Combine(root, "steamapps"))) libraries.Add(root);
        return libraries.Select(Path.GetFullPath).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
    }

    /// <summary>The libraries whose games the last scan couldn't list: <see cref="Offline"/> or <see cref="Refused"/>.</summary>
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Unreached = new();

    /// <summary>The libraries a scan reads, none of them opened.</summary>
    internal IEnumerable<string> Listed() => Libraries(steamRoot ?? Root()).Where(l => !LeftOut(l));

    /// <summary>A link that leads to nothing, or one that can't be followed now.</summary>
    internal static bool LeadsNowhere(string path) => !Absent(path) && GameFiles.FinalPath(path) == null;

    internal static bool Absent(string path)
    {
        try { File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException || NotReady(e)) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return false;
    }

    /// <summary>A drive or share that doesn't answer, by the error alone: nothing runs from there. Only for a library
    /// libraryfolders.vdf lists and for where a link leads, never for Steam's own folder (the proxy's offline, in admit.h and
    /// admit_posix.h, has the same lists).</summary>
    internal static bool Offline(Exception e) => e is IOException && (OperatingSystem.IsWindows()
        ? (e.HResult & 0xFFFF0000) == 0x80070000 && (e.HResult & 0xFFFF) is 21 or 51 or 53 or 55 or 64 or 67 or 121 or 1167 or 1201 or 1203 or 1222 or 1231 or 1232
            || e.HResult == unchecked((int)0x80310000)
        : e.HResult is 6 or 19 or 107 or 110 or 112 or 113 or 116);

    /// <summary>Windows' ERROR_LOGON_FAILURE: the server answers and refuses the sign-in.</summary>
    internal static bool Refused(Exception e) => OperatingSystem.IsWindows() && e.HResult == unchecked((int)0x8007052E);

    /// <summary>Windows' ERROR_NOT_READY: a drive without its medium, which counts as not there (the proxy's absent).</summary>
    internal static bool NotReady(Exception e) => OperatingSystem.IsWindows() && e.HResult == unchecked((int)0x80070015);

    /// <summary>A library path of libraryfolders.vdf as this OS opens it: the Flatpak Steam's, under the home folder it sees,
    /// in its sandbox folder. Null when it names no folder here.</summary>
    private static partial string? LibraryPath(string root, string path);

    /// <summary>A drive's root, or on Linux where one is mounted: as a library only its steamapps is Steam's, other games lie
    /// beside it (the proxy's whole_drive).</summary>
    static bool WholeDrive(string library) => Path.TrimEndingDirectorySeparator(library) is var lib
        && (OperatingSystem.IsWindows() ? lib.Length <= 3 && Path.GetPathRoot(lib) == lib : GameFiles.VolumeOf(lib) == lib);

    /// <summary>The Steam app whose install folder holds <paramref name="path"/> (a game's install folder or exe). A path in
    /// a steamapps\common folder is in that library whether or not libraryfolders.vdf lists it (as the proxy decides it): the
    /// appmanifest beside it that names its folder gives the app. Elsewhere in a library Steam lists: no app. Null id with
    /// inLibrary: Steam's, but no manifest names its folder.</summary>
    public static (uint? Id, bool InLibrary) AppAt(string root, string path)
    {
        var full = Path.GetFullPath(path);
        bool Holds(string dir) => full.StartsWith(dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        var at = full.IndexOf(CommonPart, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return (null, Libraries(root).Any(lib => Holds(lib) && (!WholeDrive(lib) || Holds(Path.Combine(lib, "steamapps")))));
        var apps = full[..(at + AppsPart.Length)];
        var folder = full[(at + CommonPart.Length)..].Split(Path.DirectorySeparatorChar)[0];
        foreach (var acf in Directory.Exists(apps) ? Manifests(apps) : [])
        {
            var text = Text(acf);
            if (Values(text, "installdir").FirstOrDefault() is { } dir && dir.Equals(folder, StringComparison.OrdinalIgnoreCase)
                && uint.TryParse(Values(text, "appid").FirstOrDefault(), out var id)) return (id, true);
        }
        return (null, true);
    }

    /// <summary>The app that owns the steamapps/common folder <paramref name="path"/> is in, as the proxy's folder_owner picks
    /// it when several apps' manifests name the folder: the only one with bytes there (SizeOnDisk), fully installed
    /// (StateFlags 4). <paramref name="app"/> when its own manifest has bytes there, when one app or none names the folder,
    /// or when the owner can't be told.</summary>
    internal static uint? FolderOwner(string path, uint? app)
    {
        var full = Path.GetFullPath(path);
        var at = full.IndexOf(CommonPart, StringComparison.OrdinalIgnoreCase);
        if (at < 0 || app == null) return app;
        var apps = full[..(at + AppsPart.Length)];
        var folder = full[(at + CommonPart.Length)..].Split(Path.DirectorySeparatorChar)[0];
        // folder names as the proxy matches them: a Linux library's "Game" and "game" are two folders
        var named = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Names(string text) => Values(text, "installdir").FirstOrDefault() is { } dir && dir.Equals(folder, named);
        // an app with bytes there is never another's: no other can be the only one with bytes
        if (Path.Combine(apps, $"appmanifest_{app}.acf") is var own && File.Exists(own) && File.ReadAllText(own) is var mine && Names(mine) && Claim(mine) > 0) return app;
        var claims = new Dictionary<uint, int>();
        foreach (var acf in Directory.Exists(apps) ? Manifests(apps) : [])
        {
            var text = Text(acf);
            if (Names(text) && uint.TryParse(Values(text, "appid").FirstOrDefault(), out var id))
                claims[id] = Math.Max(claims.GetValueOrDefault(id), Claim(text));
        }
        return claims.Count > 1 && claims.Where(c => c.Value > 0).ToList() is [{ Value: 2 } owner] ? owner.Key : app;
    }

    // "" when it can't be read: what it may name is SteamManifests' to decide
    static string Text(string acf)
    {
        try { return File.ReadAllText(acf); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    // the proxy's folder_claim: 2 with bytes there and fully installed, 1 with bytes otherwise, 0 without
    static int Claim(string acf) =>
        Values(acf, "SizeOnDisk").ToList() is [{ Length: > 0 } size] && size.All(char.IsAsciiDigit) && size.Any(c => c != '0')
            ? (Values(acf, "StateFlags").ToList() is [{ Length: <= 10 } f] && ulong.TryParse(f, NumberStyles.None, CultureInfo.InvariantCulture, out var flags) && (flags & 4) != 0 ? 2 : 1)
            : 0;

    // Windows lists an NTFS folder by name, the order a library's games are found in: elsewhere they're sorted so
    static IEnumerable<string> Manifests(string apps) => OperatingSystem.IsWindows() ? Directory.EnumerateFiles(apps, "appmanifest_*.acf")
        : Directory.EnumerateFiles(apps, "appmanifest_*.acf").Order(GameFiles.PathOrder);

    /// <summary>"\steamapps" and "\steamapps\common\" with this system's separator.</summary>
    internal static readonly string AppsPart = Path.DirectorySeparatorChar + "steamapps", CommonPart = $"{AppsPart}{Path.DirectorySeparatorChar}common{Path.DirectorySeparatorChar}";

    /// <summary>The Proton prefix Steam runs the game in (<see cref="ProtonPrefix"/>), the app by the game's "steam:" id, else
    /// by the manifest that names its folder (<see cref="AppAt"/>). Null when there is none: the game isn't in a
    /// steamapps/common folder, no app is known, or Steam never made its prefix (it never ran under Proton). Only read.</summary>
    /// <param name="steamRoot">Steam's folder, for config/config.vdf (default: Steam's own)</param>
    public static ProtonPrefix? PrefixOf(Game game, string? steamRoot = null)
    {
        try
        {
            var root = steamRoot ?? Root();
            if (CompatData(game, root) is not { } compat) return null;
            var (app, data) = compat;
            var pfx = Path.Combine(data, "pfx");
            return Directory.Exists(pfx) ? new ProtonPrefix(app, pfx, CompatTool(root, app), LastProton(data)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    // the app and its compatdata folder (CompatDataOf)
    internal static (uint App, string Data)? CompatData(Game game, string? steamRoot)
    {
        var root = steamRoot ?? Root();
        var full = Path.GetFullPath(game.InstallDir);
        var at = full.IndexOf(CommonPart, StringComparison.OrdinalIgnoreCase);
        if (at < 0 || (AppId(game.Id) ?? AppAt(root, full).Id) is not { } app) return null;
        return (app, CompatDataOf(full[..(at + AppsPart.Length)], app, root));
    }

    /// <summary>The compatdata folder of <paramref name="app"/>, installed in the steamapps folder <paramref name="apps"/>:
    /// that library's when it holds a prefix (pfx/system.reg), else the first of Steam's folder and its other libraries
    /// that does, as Steam may make it there; <paramref name="apps"/>'s when none does.</summary>
    internal static string CompatDataOf(string apps, uint app, string steamRoot)
    {
        var name = app.ToString(CultureInfo.InvariantCulture);
        var own = Path.Combine(apps, "compatdata", name);
        static bool Made(string data) => File.Exists(Path.Combine(data, "pfx", "system.reg"));
        if (Made(own)) return own;
        foreach (var lib in Libraries(steamRoot).Prepend(Path.GetFullPath(steamRoot)).Distinct(StringComparer.Ordinal))
            if (Path.Combine(lib, "steamapps", "compatdata", name) is var data && SteamManifests.Answers(lib) && Made(data)) return data;
        return own;
    }

    /// <summary>config/config.vdf's CompatToolMapping: the app's tool, else the one Steam Play runs every other title with
    /// (the "0" entry) unless <paramref name="orDefault"/> is false; null without either, or when the file can't be read.</summary>
    internal static string? CompatTool(string root, uint app, bool orDefault = true)
    {
        Dictionary<string, object>? mapping;
        try
        {
            var config = Path.Combine(root, "config", "config.vdf");
            mapping = File.Exists(config) && Small(config) is { } text ? Child(KeyValues(text), "InstallConfigStore", "Software", "Valve", "Steam", "CompatToolMapping") : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        string? Name(string id) => Child(mapping, id)?.GetValueOrDefault("name") is string { Length: > 0 } name ? name : null;   // "": no tool set
        return Name(app.ToString()) ?? (orDefault ? Name("0") : null);
    }

    /// <summary>compatdata/&lt;app&gt;/config_info's first line: the Proton that last ran the prefix.</summary>
    static string? LastProton(string data)
    {
        var info = Path.Combine(data, "config_info");
        try { return File.Exists(info) && Small(info)?.Split('\n')[0].Trim() is { Length: > 0 } version ? version : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The text of a regular file of at most 16 MB; null for a bigger one, a FIFO or a device.</summary>
    internal static string? Small(string path)
    {
        using var f = GameFiles.OpenRegular(path);
        if (f == null) return null;
        var length = f.Length;
        if (length > 16 << 20) return null;
        var bytes = new byte[length];
        var n = f.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        using var text = new StreamReader(new MemoryStream(bytes, 0, n));   // a BOM read as File.ReadAllText reads it
        return text.ReadToEnd();
    }

    /// <summary>The account id of Steam's most recent user (config/loginusers.vdf's MostRecent, else its latest sign-in): the
    /// name of its userdata folder, a SteamID64's low 32 bits. Null when Steam's files don't say.</summary>
    internal static uint? RecentAccount(string root)
    {
        var logins = Path.Combine(root, "config", "loginusers.vdf");
        if (!File.Exists(logins) || Small(logins) is not { } text || Child(KeyValues(text), "users") is not { } users) return null;
        // Steam doesn't always write MostRecent: the latest sign-in then
        static string? Value(object user, string key) => (user as Dictionary<string, object>)?.GetValueOrDefault(key) as string;
        var recent = users.Where(u => u.Value is Dictionary<string, object> && ulong.TryParse(u.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .OrderByDescending(u => Value(u.Value, "MostRecent") == "1")
            .ThenByDescending(u => long.TryParse(Value(u.Value, "Timestamp"), NumberStyles.None, CultureInfo.InvariantCulture, out var t) ? t : 0)
            .Select(u => ulong.Parse(u.Key, CultureInfo.InvariantCulture)).FirstOrDefault();
        return recent == 0 ? null : (uint)(recent & 0xFFFFFFFF);
    }

    static Dictionary<string, object>? Child(Dictionary<string, object>? o, params string[] path)
    {
        foreach (var key in path) o = o?.GetValueOrDefault(key) as Dictionary<string, object>;
        return o;
    }

    /// <summary>A text KeyValues file (VDF) as nested objects of strings, keys case-insensitive, the first of a repeated key
    /// kept, quoted text unescaped as <see cref="Values"/> does; conditions ([$WIN32]) and // comments skipped, a key without
    /// a value dropped. Nothing past an object nested deeper than 64 is read.</summary>
    internal static Dictionary<string, object> KeyValues(string vdf)
    {
        var at = 0;
        (string Text, bool Brace)? Next()
        {
            while (at < vdf.Length)
                if (char.IsWhiteSpace(vdf[at])) at++;
                else if (vdf[at] == '/' && at + 1 < vdf.Length && vdf[at + 1] == '/') at = vdf.IndexOf('\n', at) is var n and >= 0 ? n : vdf.Length;
                else if (vdf[at] == '[') at = vdf.IndexOf(']', at) is var e and >= 0 ? e + 1 : vdf.Length;
                else break;
            if (at >= vdf.Length) return null;
            if (vdf[at] is '{' or '}') return (vdf[at++].ToString(), true);
            var text = new StringBuilder();
            if (vdf[at] == '"')
            {
                for (at++; at < vdf.Length && vdf[at] != '"'; at++) text.Append(vdf[at] == '\\' && at + 1 < vdf.Length ? vdf[++at] : vdf[at]);
                at++;
            }
            else
                while (at < vdf.Length && !char.IsWhiteSpace(vdf[at]) && vdf[at] is not ('{' or '}' or '"')) text.Append(vdf[at++]);
            return (text.ToString(), false);
        }
        Dictionary<string, object> Object(int depth)
        {
            var o = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            while (Next() is ({ } key, false) && Next() is ({ } value, var brace) && !(brace && value == "}"))
                if (!brace) o.TryAdd(key, value);
                else if (depth < 64) o.TryAdd(key, Object(depth + 1));
                else at = vdf.Length;
            return o;
        }
        return Object(0);
    }

    /// <summary>Steam's folder: the one the user's Steam runs from, else its default install folder.</summary>
    public static partial string Root();

    /// <summary>This PC has a Steam whose folder, or the steamapps in it, isn't there now (its drive is gone): the list of its
    /// libraries can't be read. <paramref name="steamRoot"/>: that folder, null for <see cref="Root()"/>.</summary>
    internal static bool RootGone(string? steamRoot) => steamRoot != null ? Absent(Path.Combine(steamRoot, "steamapps")) : RootGone();

    private static partial bool RootGone();

    /// <summary><see cref="Root()"/>, with which value gave it (<paramref name="from"/>, null where the OS has no such choice).</summary>
    public static partial string Root(out string? from);

    /// <summary>Steam's appinfo.vdf for the Steam folder <paramref name="root"/>. Under Wine (Proton) Steam's data is the one
    /// of the Steam that started the game (STEAM_COMPAT_CLIENT_INSTALL_PATH, through Wine's drives), even when a Steam in the
    /// prefix has its own copy, which can be stale. Never the game's library: it can be an abandoned Steam's folder. The
    /// variable empty (umu leaves it so): the root's, which Proton's stand-in Steam doesn't have. "" when the variable has no
    /// Windows path: nothing reads, so every Steam game is VAC.</summary>
    public static string AppInfoPath(string root) =>
        AppInfoPath(root, Vendors.Wine.Running, Environment.GetEnvironmentVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH"), Vendors.Wine.DosPath);

    internal static string AppInfoPath(string root, bool wine, string? client, Func<string, string?> dos) =>
        !wine || string.IsNullOrEmpty(client) ? Path.Combine(root, "appcache", "appinfo.vdf")
        : dos(client) is { Length: > 0 } steam ? Path.Combine(steam, "appcache", "appinfo.vdf") : "";

    /// <summary>The executable, as Steam writes it, of the Windows launch entry (appinfo config/launch) a 64-bit Steam starts for
    /// <paramref name="branch"/> (an appmanifest's BetaKey; none: public): the branch's own entries first, then type "default".
    /// Null without one.</summary>
    internal static string? LaunchExe(Dictionary<string, object>? app, string? branch)
    {
        if (app?.GetValueOrDefault("config") is not Dictionary<string, object> config || config.GetValueOrDefault("launch") is not Dictionary<string, object> launch) return null;
        static string? Of(Dictionary<string, object> e, string key) => (e.GetValueOrDefault("config") as Dictionary<string, object>)?.GetValueOrDefault(key) as string;
        branch = string.IsNullOrEmpty(branch) ? "public" : branch;
        return launch.Values.OfType<Dictionary<string, object>>()
            .Where(e => (Of(e, "oslist") is not { } os || os.Contains("windows", StringComparison.OrdinalIgnoreCase)) && Of(e, "osarch") != "32"
                && (Of(e, "betakey") is not { } key || key.Equals(branch, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => Of(e, "betakey") != null).ThenByDescending(e => "default".Equals(e.GetValueOrDefault("type") as string, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.GetValueOrDefault("executable") as string).FirstOrDefault(e => !string.IsNullOrEmpty(e));
    }

    /// <summary>The appinfo object (common, config...) of the given app ids (null: all) from appinfo.vdf (binary KeyValues, v28 or v29),
    /// streamed: other apps are skipped by their size, or from the shards beside it (<see cref="ShardDir"/>) unless it is
    /// <see cref="LegacyNewer"/>. Null when neither is there or understood, or when the shards' folder is there and they don't
    /// all read; an app that is absent, after damage in the list, or whose entry doesn't parse is just missing from the result.</summary>
    public static Dictionary<uint, Dictionary<string, object>>? Apps(string path, IReadOnlySet<uint>? ids) => Apps(path, ids, null, null, out _);

    // an appinfo.vdf entry's least size (its 60-byte head and the KeyValues' end) and the caps, as the proxy's vac_of
    const uint MinEntry = 61, MaxEntry = 16 << 20, MaxKeys = 1 << 24, MaxKeyTable = 64 << 20;

    /// <param name="states">filled with each listed app's info state (the entry's first field: 2 = Steam has its info, 1 = none
    /// or an entry that can't be used)</param>
    /// <param name="failed">called with the reason when the result is null or appinfo.vdf's list is damaged</param>
    /// <param name="whole">the list was read to its end: an app neither in the result nor in <paramref name="states"/> isn't
    /// listed. False: it may be.</param>
    /// <param name="partly">given: shards that can't be read leave out only their own apps, and it tells of them</param>
    internal static Dictionary<uint, Dictionary<string, object>>? Apps(string path, IReadOnlySet<uint>? ids, Dictionary<uint, uint>? states, Action<string>? failed, out bool whole, UnreadShards? partly = null)
    {
        whole = false;
        // the source Steam wrote last decides; an appinfo.vdf written later than every shard is read alone, unreadable or not
        if (path.Length > 0 && !Absent(ShardDir(path)) && !LegacyNewer(path))
        {
            string? why = null;
            if (Shards(ShardDir(path), ids, states, e => why = e, partly) is { } sharded && (partly?.Why == null || ShardsAsLate(path, partly)))
            {
                whole = partly?.Why == null;
                return sharded;
            }
            why ??= partly?.Why;
            states?.Clear();
            // an appinfo.vdf not written after the shards may predate their apps' VAC
            failed?.Invoke(why ?? "unreadable");
            return null;
        }
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            var r = new BinaryReader(f);
            var length = f.Length;
            var stamp = $"{Path.GetFullPath(path)}|{length}|{File.GetLastWriteTimeUtc(f.SafeFileHandle).Ticks}";
            (string Stamp, Dictionary<uint, (long Offset, uint Size)> Index, string[]? Keys) list;
            lock (indexGate) list = indexed is { } known && known.Stamp == stamp ? known : default;
            var complete = list.Index != null;
            if (list.Index == null)
            {
                var magic = r.ReadUInt32();
                r.ReadUInt32();   // universe
                if (magic is not (0x07564428 or 0x07564429))
                {
                    failed?.Invoke($"unknown format 0x{magic:x8}");
                    return null;
                }
                string[]? keys = null;
                var end = length;
                if (magic == 0x07564429)   // v29: keys are indexes into a string table at the end
                {
                    end = r.ReadInt64();
                    if (end < 16 || end >= length) throw new InvalidDataException("damaged header");
                    f.Position = end;
                    var count = r.ReadUInt32();
                    if (length - end > MaxKeyTable || count > MaxKeys || count > length - end - 4) throw new InvalidDataException("damaged key table");
                    keys = new string[count];
                    for (int i = 0; i < keys.Length; i++) keys[i] = CString(r);
                    if (f.Position != length) throw new InvalidDataException("damaged key table");   // zeros wiped into it shift the names
                    f.Position = 16;
                }
                var index = new Dictionary<uint, (long, uint)>();
                while (end - f.Position >= 4)
                {
                    var id = r.ReadUInt32();
                    if (id == 0)
                    {
                        complete = f.Position == end;
                        break;
                    }
                    if (end - f.Position < 4 || r.ReadUInt32() is var size && (size < MinEntry || size > end - f.Position)) break;
                    index[id] = index.ContainsKey(id) ? (0, 0) : (f.Position, size);   // listed twice: no entry can be used
                    f.Position += size;
                }
                list = (stamp, index, keys);
                if (complete) lock (indexGate) indexed = list;
            }
            var apps = new Dictionary<uint, Dictionary<string, object>>();
            foreach (var id in ids ?? (IEnumerable<uint>)list.Index.Keys)
            {
                if (!list.Index.TryGetValue(id, out var at)) continue;
                if (states != null) states[id] = 1;
                if (at.Size is < MinEntry or > MaxEntry) continue;
                try
                {
                    f.Position = at.Offset;
                    var bytes = r.ReadBytes((int)at.Size);
                    if (bytes.Length != at.Size) throw new IOException("changed while read");
                    var entry = new BinaryReader(new MemoryStream(bytes, writable: false));
                    var state = entry.ReadUInt32();
                    entry.BaseStream.Position = 4 + 4 + 8 + 20 + 4 + 20;   // infoState, lastUpdated, picsToken, sha1, changeNumber, binary sha1
                    var kv = Object(entry, list.Keys);
                    apps[id] = kv.GetValueOrDefault("appinfo") as Dictionary<string, object> ?? kv;
                    if (states != null) states[id] = state;
                }
                catch (Exception e) when (Unreadable(e))
                {
                    if (e is IOException and not EndOfStreamException) complete = false;   // the file's failure, not the entry's: read again
                }
            }
            whole = complete;
            if (!whole) failed?.Invoke("damaged index");
            return apps;
        }
        catch (Exception e) when (Unreadable(e))
        {
            failed?.Invoke(e.Message);
            return null;
        }
    }

    // EndOfStreamException is an IOException; the last two are a damaged size no check stopped
    static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException
        or OverflowException or OutOfMemoryException;

    // the file last read whole: where each app's entry is, so that another app is read alone while the file stays the same
    static (string Stamp, Dictionary<uint, (long Offset, uint Size)> Index, string[]? Keys)? indexed;
    static readonly Lock indexGate = new();

    /// <summary>The folder of the 256 shards a Steam client writes in place of <paramref name="appinfo"/> (appinfo.vdf), which it
    /// deletes on converting: appinfo_00.vdf to appinfo_ff.vdf. The shards are there when appinfo_00.vdf is.</summary>
    public static string ShardDir(string appinfo) => Path.Combine(Path.GetDirectoryName(appinfo) ?? "", "appinfo");

    internal static string ShardPath(string dir, int i) => Path.Combine(dir, $"appinfo_{i:x2}.vdf");

    /// <summary>appinfo.vdf was written in a later second than every one of the 256 shards beside it, as the proxy compares them
    /// (whole seconds, <see cref="WriteSeconds"/>). A tie, or a shard without a time, goes to the shards: Steam converts
    /// appinfo.vdf into them, never the other way. appinfo.vdf there without a time is read alone, as the proxy reads it.</summary>
    internal static bool LegacyNewer(string appinfo)
    {
        if (WriteSeconds(appinfo, out var absent) is not { } legacy) return !absent;
        var newest = long.MinValue;
        for (int i = 0; i < 256; i++)
        {
            if (WriteSeconds(ShardPath(ShardDir(appinfo), i), out _) is not { } t) return false;
            newest = Math.Max(newest, t);
        }
        return legacy > newest;
    }

    /// <summary>The shard Steam keeps an app in: MurmurHash3's 32-bit finalizer, as the proxy's shard_of. Measured, not
    /// documented: it only ever narrows what an unread shard could hold.</summary>
    internal static int ShardOf(uint id)
    {
        var h = id;
        h ^= h >> 16; h *= 0x85ebca6b; h ^= h >> 13; h *= 0xc2b2ae35;
        return (int)((h ^ h >> 16) & 0xff);
    }

    /// <summary>The shards of a set that couldn't be read, and the first one's reason (null: the set is whole).</summary>
    internal sealed class UnreadShards
    {
        public string? Why;
        public HashSet<int> Shards = [];
        /// <summary>None but shards that don't exist: Steam writes no file for a shard without apps, so a small library on a
        /// new or cleared Steam stays this way.</summary>
        public bool Lasting = true;
    }

    // appinfo.vdf isn't there, or no later than the latest shard read: an older Steam put back writes that file and leaves the
    // shards behind (the proxy's shards_as_late)
    static bool ShardsAsLate(string appinfo, UnreadShards unread)
    {
        if (WriteSeconds(appinfo, out var absent) is not { } legacy) return absent;
        var newest = long.MinValue;
        for (int i = 0; i < 256; i++)
        {
            if (unread.Shards.Contains(i)) continue;
            if (WriteSeconds(ShardPath(ShardDir(appinfo), i), out _) is not { } t) return false;
            newest = Math.Max(newest, t);
        }
        return newest >= legacy;
    }

    // a file's last write time through a handle opened to read it, as the proxy takes it: a link gives its target's (FileInfo
    // gives the link's own); null when it can't be opened or read, absent when it isn't there
    static long? WriteSeconds(string path, out bool absent)
    {
        absent = false;
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Seconds(File.GetLastWriteTimeUtc(h));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { absent = true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }

    static long Seconds(DateTime utc) => (long)Math.Floor((decimal)(utc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond);

    /// <summary>Changes whenever Steam's app info at <paramref name="appinfo"/> (appinfo.vdf or its shards) changes; "" when
    /// neither is there.</summary>
    public static string AppInfoStamp(string appinfo)
    {
        if (appinfo.Length == 0) return "";
        var legacy = new FileInfo(appinfo);
        var dir = ShardDir(appinfo);
        // a file that can't be checked never matches an earlier stamp, so no cached read stands for it
        string Unknown() => $"?{System.Diagnostics.Stopwatch.GetTimestamp()}";
        var shards = new StringBuilder();
        if (Directory.Exists(dir))
            for (int i = 0; i < 256; i++)
                shards.Append(new FileInfo(ShardPath(dir, i)) is { Exists: true } f ? $"{i}:{f.Length}:{f.LastWriteTimeUtc.Ticks}," : Absent(ShardPath(dir, i)) ? $"{i}:-," : $"{i}:{Unknown()},");
        else if (!Absent(dir)) shards.Append(Unknown());
        var file = legacy.Exists ? $"{legacy.Length}:{legacy.LastWriteTimeUtc.Ticks}" : Absent(appinfo) ? "" : Unknown();
        return shards.Length == 0 && file.Length == 0 ? "" : $"{shards}|{file}";
    }

    // the shard set last read with nothing but absent shards missing: the shard that lists each app, the apps listed more than
    // once, and what was absent
    static (string Stamp, Dictionary<uint, int> Shard, HashSet<uint> Twice, UnreadShards Unread)? shardIndex;

    /// <summary><see cref="Apps(string, IReadOnlySet{uint}?, Dictionary{uint, uint}?, Action{string}?)"/> from the shards in
    /// <paramref name="dir"/>: null unless all 256 read whole, or with <paramref name="partly"/> unless one does and every app
    /// read is in its own shard (<see cref="ShardOf"/>). A shard: a 44-byte header (u32 magic 0x0756442A, universe,
    /// shard index, shard count 256, apps, index bytes, keys, key bytes, data bytes, 8 more bytes), the index (per app u32 id,
    /// payload offset into the data, payload size, 50 bytes whose byte 20 is 0 when Steam has the app's info, u32 n and n
    /// u32s, 13 bytes, a NUL-terminated string), the key table (NUL-terminated names) and the data (per app a SHA-1, then
    /// binary KeyValues whose keys index the shard's key table). An app
    /// listed twice, or with an entry over 16 MiB, is listed without usable info, as the proxy's damaged entry.</summary>
    static Dictionary<uint, Dictionary<string, object>>? Shards(string dir, IReadOnlySet<uint>? ids, Dictionary<uint, uint>? states, Action<string> failed, UnreadShards? partly)
    {
        try
        {
            var stamp = dir + "|" + AppInfoStamp(Path.Combine(Path.GetDirectoryName(dir) ?? "", "appinfo.vdf"));
            (string Stamp, Dictionary<uint, int> Shard, HashSet<uint> Twice, UnreadShards Unread) known;
            lock (indexGate) known = shardIndex is { } k && k.Stamp == stamp && (k.Unread.Why == null || partly != null) ? k : default;
            var read = new Dictionary<int, (List<(uint Id, int Offset, int Size, uint State)> Entries, string[] Keys, byte[] Bytes)>();
            if (known.Shard != null)
                // a reused index still needs every shard readable, as the proxy reads them all
                try { for (int i = 0; i < 256; i++) if (!known.Unread!.Shards.Contains(i)) File.OpenHandle(ShardPath(dir, i), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose(); }
                catch (Exception e) when (partly != null && e is IOException or UnauthorizedAccessException) { known = default; }
            if (known.Shard == null)
            {
                var unread = new UnreadShards();
                var shard = new Dictionary<uint, int>();
                var twice = new HashSet<uint>();
                for (int i = 0; i < 256; i++)
                {
                    try { read[i] = Shard(dir, i); }
                    catch (Exception e) when (partly != null && e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
                    {
                        var absent = e is FileNotFoundException;
                        if (unread.Why == null || unread.Lasting && !absent) unread.Why = e.Message;
                        unread.Lasting &= absent;
                        unread.Shards.Add(i);
                        continue;
                    }
                    foreach (var e in read[i].Entries)
                        if (!shard.TryAdd(e.Id, i)) twice.Add(e.Id);
                }
                // an app moved between shards while they were read would be missed
                if (dir + "|" + AppInfoStamp(Path.Combine(Path.GetDirectoryName(dir) ?? "", "appinfo.vdf")) != stamp) throw new IOException($"{dir}: changed while read");
                known = (stamp, shard, twice, unread);
                // an app in another shard than its own: an unread one could hold any app
                if (unread.Why != null && (read.Count == 0 || read.Any(r => r.Value.Entries.Any(e => ShardOf(e.Id) != r.Key)))) throw new IOException(unread.Why);
                if (unread.Lasting) lock (indexGate) shardIndex = known;
            }
            if (partly != null) (partly.Why, partly.Shards, partly.Lasting) = (known.Unread!.Why, known.Unread.Shards, known.Unread.Lasting);
            var result = new Dictionary<uint, Dictionary<string, object>>();
            foreach (var group in (ids ?? (IEnumerable<uint>)known.Shard.Keys).Where(known.Shard.ContainsKey).Distinct().GroupBy(id => known.Shard[id]))
            {
                // the shard read again whole: an index is never paired with another write's data
                var (entries, keys, bytes) = read.TryGetValue(group.Key, out var had) ? had : Shard(dir, group.Key);
                foreach (var id in group)
                {
                    var at = entries.FindIndex(x => x.Id == id);
                    if (at < 0)
                    {
                        if (states != null) states[id] = 1;   // gone from its shard since the index: listed without usable info
                        continue;
                    }
                    var e = entries[at];
                    if (states != null) states[id] = e.State;
                    if (known.Twice!.Contains(id) || entries.FindLastIndex(x => x.Id == id) != at || e.Size + 20 > 16 << 20) continue;
                    try
                    {
                        var kv = Object(new BinaryReader(new MemoryStream(bytes, e.Offset, e.Size, writable: false)), keys);
                        result[id] = kv.GetValueOrDefault("appinfo") as Dictionary<string, object> ?? kv;
                    }
                    catch (Exception x) when (x is InvalidDataException or EndOfStreamException or IndexOutOfRangeException) { }
                }
            }
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            failed(e.Message);
            return null;   // FileNotFoundException and EndOfStreamException are IOExceptions
        }
    }

    /// <summary>Shard <paramref name="i"/> in <paramref name="dir"/>, read whole once and checked (see <see cref="Shards"/>):
    /// each app's payload (offset into the bytes, past the SHA-1) and info state, the key table, the bytes.</summary>
    static (List<(uint Id, int Offset, int Size, uint State)> Entries, string[] Keys, byte[] Bytes) Shard(string dir, int i)
    {
        var path = ShardPath(dir, i);
        byte[] b;
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
        {
            if (f.Length < 44 || f.Length > (192L << 20) + 44) throw new InvalidDataException($"{path}: damaged header");
            b = new byte[f.Length];
            f.ReadExactly(b);
            // read twice: a shard Steam rewrites in place meanwhile can't mix two writes
            var again = new byte[b.Length];
            f.Position = 0;
            f.ReadExactly(again);
            if (f.Length != b.Length || !again.AsSpan().SequenceEqual(b)) throw new IOException($"{path}: changed while read");
        }
        uint U(long at) => BitConverter.ToUInt32(b, (int)at);
        if (U(0) != 0x0756442A) throw new InvalidDataException($"{path}: unknown format");
        uint apps = U(16), indexBytes = U(20), keyCount = U(24), keyBytes = U(28), dataBytes = U(32);
        if (U(8) != i || U(12) != 256 || 44L + indexBytes + keyBytes + dataBytes != b.Length || apps > indexBytes / 80 || keyCount > keyBytes
            || indexBytes > 64 << 20 || keyBytes > 64 << 20)
            throw new InvalidDataException($"{path}: damaged header");
        long end = 44L + indexBytes, data = end + keyBytes, at = 44;
        var entries = new List<(uint, int, int, uint)>((int)apps);
        for (uint n = 0; n < apps; n++)
        {
            if (end - at < 66) throw new InvalidDataException($"{path}: damaged index");
            uint id = U(at), offset = U(at + 4), size = U(at + 8), extra = U(at + 62);
            if (size < 20 || (long)offset + size > dataBytes || extra > indexBytes / 4 || end - at - 66 < 4L * extra + 14) throw new InvalidDataException($"{path}: damaged index");
            var from = at + 66 + 4L * extra + 13;
            var z = Array.IndexOf(b, (byte)0, (int)from, (int)(end - from));
            if (z < 0) throw new InvalidDataException($"{path}: damaged index");
            entries.Add((id, (int)(data + offset + 20), (int)size - 20, b[at + 32] == 0 ? 2u : 1u));
            at = z + 1;
        }
        if (at != end) throw new InvalidDataException($"{path}: damaged index");
        var names = new List<string>();
        for (long p = end; p < data;)
        {
            var z = Array.IndexOf(b, (byte)0, (int)p, (int)(data - p));
            if (z < 0) throw new InvalidDataException($"{path}: damaged key table");
            names.Add(Encoding.UTF8.GetString(b, (int)p, (int)(z - p)));
            p = z + 1;
        }
        if (names.Count != keyCount) throw new InvalidDataException($"{path}: damaged key table");
        return (entries, [.. names], b);
    }

    /// <summary>A binary KeyValues object up to its end marker: nested objects, strings and 32-bit ints kept, other numbers skipped.</summary>
    static Dictionary<string, object> Object(BinaryReader r, string[]? keys, int depth = 0)
    {
        if (depth > 64) throw new InvalidDataException("KeyValues nested deeper than 64");
        var o = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        for (byte t; (t = r.ReadByte()) != 8;)
        {
            var key = keys == null ? CString(r) : keys[r.ReadInt32()];
            switch (t)
            {
                case 0: o[key] = o.GetValueOrDefault(key) is Dictionary<string, object> had ? Merge(had, Object(r, keys, depth + 1)) : Object(r, keys, depth + 1); break;
                case 1: Keep(o, key, CString(r)); break;
                case 2: Keep(o, key, r.ReadInt32()); break;
                case 3 or 4 or 6: r.ReadInt32(); break;          // float, pointer, color
                case 7 or 10: r.ReadInt64(); break;              // uint64, int64
                default: throw new InvalidDataException($"KeyValues type {t}");
            }
        }
        return o;
    }

    // a key listed twice keeps both objects' keys, as the proxy's walk sees a category_8 in either
    static Dictionary<string, object> Merge(Dictionary<string, object> into, Dictionary<string, object> from)
    {
        foreach (var (k, v) in from)
            if (into.GetValueOrDefault(k) is Dictionary<string, object> a && v is Dictionary<string, object> b) Merge(a, b);
            else Keep(into, k, v);
        return into;
    }

    // a value never takes an object's place
    static void Keep(Dictionary<string, object> o, string key, object value)
    {
        if (o.GetValueOrDefault(key) is not Dictionary<string, object>) o[key] = value;
    }

    static string CString(BinaryReader r)
    {
        var bytes = new List<byte>();
        for (byte b; (b = r.ReadByte()) != 0;) bytes.Add(b);
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    /// <summary>Every value of <paramref name="key"/> in a text KeyValues (VDF/ACF) file, unescaped.</summary>
    public static IEnumerable<string> Values(string vdf, string key) =>
        Regex.Matches(vdf, $@"""{Regex.Escape(key)}""\s+""((?:[^""\\]|\\.)*)""", RegexOptions.IgnoreCase)
            .Select(m => Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1"));
}

/// <summary>A Steam game's Wine prefix under Proton (<see cref="SteamSource.PrefixOf"/>). <paramref name="Folder"/>:
/// steamapps/compatdata/&lt;app&gt;/pfx (<see cref="SteamSource.CompatDataOf"/>). <paramref name="Tool"/>: the compatibility tool Steam runs the
/// game with, by its internal name (<see cref="SteamSource.CompatTool"/>). <paramref name="LastRun"/>: the Proton that last
/// ran the prefix, as its config_info names it. Each null when Steam's files don't say.</summary>
public sealed record ProtonPrefix(uint AppId, string Folder, string? Tool, string? LastRun);
