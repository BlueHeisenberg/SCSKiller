using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace SCSKiller.Core.Games;

/// <summary>Whether Steam's app manifests leave a game's folder to apps without VAC, decided as the proxy's vac_now does
/// (admit.h, admission.h): both read the same files with the same checks.</summary>
static class SteamManifests
{
    /// <param name="Claim">the proxy's folder_claim: 2 with bytes there and fully installed, 1 with bytes otherwise, 0 without</param>
    sealed record Manifest(uint App, string Folder, int Claim);

    /// <param name="Unread">the app each manifest that can't be read as one folder and app names in its file name, 0: none, or it says another</param>
    /// <param name="Finals">the final path each folder of steamapps/common was resolved to, or that what it leads to is offline</param>
    sealed record Library(long Written, List<Manifest> Apps, List<uint> Unread, ConcurrentDictionary<string, Lazy<(string? Real, bool Offline)>> Finals, Stopwatch Age)
    {
        /// <summary>There is no steamapps there.</summary>
        public bool None { get; init; }
        /// <summary>It is on a drive or share that doesn't answer.</summary>
        public bool Offline { get; init; }
        /// <summary>Its steamapps/common is a link to one that doesn't.</summary>
        public bool CommonOffline { get; set; }
        /// <summary>The manifests behind <see cref="Unread"/> with their write times: one repaired in place leaves the folder's own.</summary>
        public List<(string Path, long Written)> Damaged { get; } = [];
    }

    static readonly TimeSpan Keep = TimeSpan.FromSeconds(30);
    static readonly ConcurrentDictionary<string, Library> _read = new();
    static readonly ConcurrentDictionary<string, Stopwatch> _failed = new();
    static readonly ConcurrentDictionary<string, object> Reading = new();
    static readonly StringComparison Names = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>True when a manifest gives the folder of the exe at <paramref name="exe"/> to a VAC app. Null when that can't be
    /// told: the app is unknown, a manifest that can't be read may name the folder and no other does or its app may be VAC, two
    /// name it and neither owns it (the proxy's folder_owner), or Steam's libraries can't be read. Else false, also for a game
    /// no manifest can name.</summary>
    /// <param name="vac">an app's VAC, null when Steam's data can't say or doesn't list it</param>
    /// <param name="leftOut">the folders the user left out, nothing in them listed: a manifest's folder counts by its name there, or by where
    /// it finally is (<see cref="Real"/>)</param>
    /// <param name="passed">given a library, or a link's target in one, that didn't answer or isn't there: the answer doesn't rest on it. Null:
    /// where a left-out folder leads can't be told</param>
    public static bool? Verdict(string exe, string steamRoot, Func<uint, bool?> vac, Func<string, bool>? leftOut = null, Action<string?>? passed = null)
    {
        var s = Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(exe);
        var final = GameFiles.FinalPath(full);
        var paths = new[] { full, final ?? full };
        if (steamRoot.Length > 0 && !LibrariesRead(steamRoot)) return null;
        bool Holds(string dir) => paths.Any(p => p.StartsWith(dir.TrimEnd(s) + s, Names));   // a drive's root too
        // the library and the steamapps/common folder each path names
        var own = paths.Select(p => p.IndexOf(SteamSource.CommonPart, StringComparison.OrdinalIgnoreCase) is var at and >= 0
            ? (Library: p[..at], Folder: p[(at + SteamSource.CommonPart.Length)..].Split(s)[0]) : default).Where(o => o.Library != null).ToList();
        var libraries = own.Select(o => o.Library).ToList();
        if (steamRoot.Length > 0 && !SteamSource.Absent(Path.Combine(steamRoot, "steamapps")))
        {
            libraries.Add(Path.GetFullPath(steamRoot));
            libraries.AddRange(SteamSource.Libraries(steamRoot));
        }
        var (owners, unread, inOwn, ownApp, cut, serverCut) = (new Dictionary<uint, int>(), new List<uint>(), false, false, false, false);
        var away = new List<Manifest>();   // folders that are links to a server, where they lead can't be told
        libraries = libraries.Select(Path.TrimEndingDirectorySeparator).Distinct(StringComparer.FromComparison(Names))
            .Where(l => leftOut?.Invoke(Path.Combine(l, "steamapps", "common")) != true).ToList()!;
        // all at once: each may take the whole limit
        foreach (var library in libraries) Ask(library);
        var files = libraries.Where(Answers).ToDictionary(l => l, Find);
        foreach (var library in libraries)
        {
            var common = Path.Combine(library, "steamapps", "common");
            // a game in an offline library can't run: only one that Steam's list alone names is passed over
            var here = Holds(library) || steamRoot.Length > 0 && library.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(steamRoot)), Names);
            if (!files.TryGetValue(library, out var asked))
            {
                cut |= here;
                passed?.Invoke(library);
                continue;
            }
            if (Within(asked) is not { Read: { } read, Links: var links })
            {
                passed?.Invoke(library);
                if (!here && DriveKind(library) == 'n') serverCut = true;
                else cut = true;
                continue;
            }
            cut |= read.Offline && here;
            if (read.None || read.Offline)
            {
                passed?.Invoke(library);
                continue;
            }
            if (links == null || read.CommonOffline || links.Count == 0 && SteamSource.LeadsNowhere(common)) passed?.Invoke(library);
            var open = new HashSet<string>();   // left-out folders whose end isn't told yet
            bool Shut(string folder, string? link) => leftOut?.Invoke(Path.Combine(common, folder)) == true || link != null && leftOut?.Invoke(link) == true;
            // all at once: each may take the whole limit
            void AskEnd(string folder, string to)
            {
                if (!Shut(folder, to)) Ask(to);
                else if (!Holds(to)) Real(Path.Combine(common, folder), wait: false);
            }
            // it leads to the exe, null: that can't be told
            bool? Leads(string folder)
            {
                var path = Path.Combine(common, folder);
                string? link = null;
                if (links != null && !links.TryGetValue(folder, out link)) return Holds(path);
                if (link == "") return null;
                // left out, or what a link leads to is: the names decide, else where it finally is, as what it names may be a link again
                if (Shut(folder, link))
                {
                    if (Holds(link ?? path)) return true;
                    // the folder itself: its link's text can name a volume without a letter, or be relative under a linked common
                    var (end, asking) = Real(path, wait: GameFiles.MayWait?.Invoke() != false);
                    if (asking)
                    {
                        open.Add(folder);
                        return null;
                    }
                    if (end == null) passed?.Invoke(null);
                    return end != null && Holds(end);
                }
                var (real, offline) = read.Finals.GetOrAdd(folder, _ => new(() => link != null && !Answers(link) ? (null, true) : GameFiles.FinalPath(path) is { } on ? (on, false) : (null, Offline(path)))).Value;
                if (real == null && (offline || link != null)) passed?.Invoke(link ?? path);
                return real != null ? Holds(real) : offline ? Holds(link ?? path) : SteamSource.Absent(path) || Gone(path) ? false : null;
            }
            foreach (var m in read.Apps)
                if (links?.GetValueOrDefault(m.Folder) is { Length: > 0 } to) AskEnd(m.Folder, to);
            var folders = own.Where(o => o.Library.Equals(library, Names)).Select(o => o.Folder).ToList();
            foreach (var m in read.Apps)
                if (folders.Any(f => f.Equals(m.Folder, Names)) || (Leads(m.Folder) ?? vac(m.App) != false))
                {
                    // not known yet, which isn't a finding to keep
                    if (open.Contains(m.Folder))
                    {
                        cut = true;
                        continue;
                    }
                    if (!folders.Any(f => f.Equals(m.Folder, Names)) && links?.GetValueOrDefault(m.Folder) is { Length: > 0 } link && DriveKind(library) == 'l' && DriveKind(link) == 'n' && Leads(m.Folder) == null)
                    {
                        away.Add(m);
                        continue;
                    }
                    owners[m.App] = Math.Max(owners.GetValueOrDefault(m.App), m.Claim);
                    ownApp |= folders.Any(f => f.Equals(m.Folder, Names));
                }
            if (read.Unread.Count == 0) continue;
            if (folders.Count == 0 && links != null)
            {
                foreach (var (name, to) in links)
                    if (to is { Length: > 0 }) AskEnd(name, to);
                if (!links.Keys.Any(f => Leads(f) != false)) continue;
            }
            unread.AddRange(read.Unread);
            inOwn |= folders.Count > 0;
        }
        // the recorder asks no server for a game its own local library gives to one app
        var alone = final != null && own is [var a, var b] && a.Library.Equals(b.Library, Names) && a.Folder.Equals(b.Folder, Names)
            && DriveKind(full) == 'l' && DriveKind(final) == 'l' && ownApp && owners.Count == 1 && unread.Count == 0;
        cut |= serverCut && !alone;
        if (!alone) foreach (var m in away) owners[m.App] = Math.Max(owners.GetValueOrDefault(m.App), m.Claim);
        if (owners.Keys.Any(a => vac(a) == true)) return true;
        if (cut || unread.Count > 0 && (owners.Count == 0 && (inOwn || own.Count == 0) || unread.Any(a => a == 0 || vac(a) != false))) return null;
        return owners.Keys.All(a => vac(a) == false) && (owners.Count < 2 || owners.Values.Where(c => c > 0).ToList() is [2]) ? false : null;
    }

    // the proxy's drive_kind: 'l' a disk of this PC, 'n' a server's, '?' unsure
    static char DriveKind(string path)
    {
        if (!OperatingSystem.IsWindows()) return '?';
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return path.Length > 2 && path[2] is '?' or '.' ? '?' : 'n';
        return path.Length > 2 && path[1] == ':' ? new DriveInfo(path[..1]).DriveType switch { DriveType.Fixed or DriveType.Removable => 'l', DriveType.Network => 'n', _ => '?' } : '?';
    }

    /// <summary>The entries of <paramref name="common"/> that can lead elsewhere, by name with what a link names: null for one
    /// that isn't a link by itself, "" for one that can't be read. Every entry when common itself is a link. Null when it can't
    /// be listed. No entry but a link itself is opened.</summary>
    static Dictionary<string, string?>? Links(string common, Library read)
    {
        var links = new Dictionary<string, string?>(StringComparer.FromComparison(Names));
        if (read.CommonOffline) return links;
        try
        {
            var linked = GameFiles.FinalPath(common) is { } real && !real.Equals(Path.GetFullPath(common), Names);
            foreach (var (name, mayLink, folder) in GameFiles.Entries(common))
                if (!mayLink)
                {
                    if (linked) links[name] = null;
                }
                else
                    try { links[name] = LinkOf(Path.Combine(common, name), folder); }
                    catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException) { links[name] = ""; }
            return links;
        }
        catch (Exception e) when (e is DirectoryNotFoundException || SteamSource.NotReady(e)) { return links; }
        catch (IOException e) when (SteamSource.Offline(e)) { read.CommonOffline = true; return links; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What the link <paramref name="path"/> names, itself not opened: null when it isn't one.</summary>
    internal static string? LinkOf(string path, bool folder) =>
        (folder ? new DirectoryInfo(path) : (FileSystemInfo)new FileInfo(path)).ResolveLinkTarget(false)?.FullName;   // LinkTarget says null for a link that can't be read

    sealed record Question(Task<string?> Path, Stopwatch Age, Task<string?>? Before, bool Old);
    static readonly Dictionary<string, Question> _reals = new();

    /// <summary>A scan starts: what was answered is asked again in it, a question still open isn't asked twice.</summary>
    internal static void AskAgain()
    {
        lock (_reals)
            foreach (var (target, asked) in _reals.ToList())
                if (asked.Path.IsCompleted) _reals[target] = asked with { Old = true };
    }

    /// <summary>Where <paramref name="target"/> finally is, asked once a scan on a thread of its own, nothing in it listed. Path null: no
    /// answer, or none within <see cref="Limit"/> of the question. A caller that can't <paramref name="wait"/> gets the scan before's
    /// answer meanwhile, Open: there is none.</summary>
    internal static (string? Path, bool Open) Real(string target, bool wait)
    {
        Question? asked;
        lock (_reals)
            if (!_reals.TryGetValue(target, out asked) || asked.Old)
                _reals[target] = asked = new(Task.Factory.StartNew(() =>
                {
                    try { return GameFiles.FinalPath(target); }
                    catch (Exception) { return null; }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default), Stopwatch.StartNew(), asked?.Path, false);
        if (wait && Limit - asked.Age.Elapsed is { Ticks: > 0 } left) asked.Path.Wait(left);
        if (asked.Path.IsCompleted) return (asked.Path.Result, false);
        return wait || asked.Age.Elapsed >= Limit ? (null, false) : (asked.Before?.Result, asked.Before == null);
    }

    /// <summary>The final path of an entry of a library's folder, null when nothing is there. Silent: what a link names, as
    /// text, as that doesn't answer (the proxy's owned_path). One that can't be told throws.</summary>
    internal static (string? Path, bool Silent) Final(string path, bool mayLink, bool folder)
    {
        try { if (mayLink && LinkOf(path, folder) is { } to && !Answers(to)) return (to, true); }
        catch (IOException) when (SteamSource.Absent(path)) { return (null, false); }
        if (GameFiles.FinalPath(path) is { } real) return (real, false);
        try { File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        return (null, false);
    }

    /// <summary>What a library's files say. Read null: its manifests can't be listed.</summary>
    sealed record Found(Library? Read, Dictionary<string, string?>? Links);
    static readonly Dictionary<string, (Task<Found> Answer, Stopwatch Age)> _finding = new();

    /// <summary>Reads <paramref name="library"/> on a thread of its own, afresh. Not while an earlier read is still open past its
    /// limit: that library counts as not read, whatever the read says later, as its files may be as old as it.</summary>
    static (Task<Found> Answer, Stopwatch Age) Find(string library)
    {
        lock (_finding)
        {
            if (_finding.TryGetValue(library, out var open) && !open.Answer.IsCompleted && open.Age.Elapsed >= Limit) return (Task.FromResult(new Found(null, null)), open.Age);
            return _finding[library] = (Task.Factory.StartNew(() =>
            {
                try { return Read(library) is { } read ? new(read, read.None || read.Offline ? null : Links(Path.Combine(library, "steamapps", "common"), read)) : new Found(null, null); }
                catch (Exception) { return new Found(null, null); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default), Stopwatch.StartNew());
        }
    }

    // null: not read within the limit, which counts as a library that can't be read
    static Found? Within((Task<Found> Answer, Stopwatch Age) found) =>
        found.Answer.IsCompleted || Limit - found.Age.Elapsed is { Ticks: > 0 } left && found.Answer.Wait(left) ? found.Answer.Result : null;

    // side by side, on threads of their own: a slow drive with many games answers within the limit
    static TOut[] Each<TIn, TOut>(TIn[] items, Func<TIn, TOut> f)
    {
        var (results, next) = (new TOut[items.Length], -1);
        void Work() { while (Interlocked.Increment(ref next) is var i && i < items.Length) results[i] = f(items[i]); }
        var more = Enumerable.Range(0, Math.Min(7, items.Length / 16))
            .Select(_ => Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        Work();
        Task.WaitAll(more);
        return results;
    }

    /// <param name="Answer">how long it took, and that it was <see cref="SteamSource.Offline"/> or its server refused the sign-in, which only the Library's line asks for</param>
    /// <param name="Slow">the answer before was that, after a wait: not waited for again</param>
    sealed record Asked(Task<(TimeSpan Took, bool Offline, bool Refused)> Answer, bool Slow, Stopwatch Age);
    static readonly Dictionary<string, Asked> _asked = new();
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);   // a disk asleep takes several

    /// <summary>Asks <paramref name="dir"/> for its folders on a thread of its own, unless it was asked within <see cref="Keep"/>
    /// or a question to it is still open: a mount whose server is off may never answer.</summary>
    static Asked Ask(string dir)
    {
        lock (_asked)
        {
            if (_asked.TryGetValue(dir, out var asked) && (!asked.Answer.IsCompleted || asked.Age.Elapsed - asked.Answer.Result.Took < Keep)) return asked;   // from the answer: a slow place would be asked by each scan anew
            var age = Stopwatch.StartNew();
            return _asked[dir] = new(Task.Factory.StartNew(() =>
            {
                var (offline, refused) = (false, false);
                foreach (var d in new[] { dir, Path.Combine(dir, "steamapps"), Path.Combine(dir, "steamapps", "common") })
                    try { if (!offline) _ = GameFiles.Entries(d, first: true); }
                    catch (Exception e)
                    {
                        var above = !d.EndsWith("common", StringComparison.Ordinal);
                        offline = above && SteamSource.Offline(e);
                        refused |= above && SteamSource.Refused(e);
                    }
                return (age.Elapsed, offline, refused);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default), asked?.Answer.Result is { Offline: true } last && (last.Took > TimeSpan.FromSeconds(1) || asked.Slow), age);
        }
    }

    /// <summary>Whether <paramref name="library"/> is <see cref="SteamSource.Offline"/> or refuses the sign-in, null without an answer within <paramref name="limit"/>.</summary>
    internal static async Task<bool?> CantBeReached(string library, TimeSpan limit)
    {
        var answer = Ask(library).Answer;
        return await Task.WhenAny(answer, Task.Delay(limit)) == answer ? await answer is { Offline: true } or { Refused: true } : null;
    }

    /// <param name="From">when it counts as silent (<see cref="Environment.TickCount64"/>): one that answered last time has a moment to do so again</param>
    sealed record Place(Task<(TimeSpan Took, bool Offline, bool Refused)> Answer, long From)
    {
        public bool Silent => !Answer.IsCompleted ? Environment.TickCount64 >= From : Answer.IsCompletedSuccessfully && Answer.Result.Offline;
    }
    static volatile Dictionary<string, Place> _places = [];

    /// <summary>Asks <paramref name="dirs"/> side by side: each is <see cref="Silent(string?)"/> until it answers. The questions to
    /// <paramref name="wait"/>.</summary>
    internal static Task[] AskAll(IEnumerable<string> dirs, IReadOnlySet<string> wait)
    {
        var (before, now) = (_places, Environment.TickCount64);
        var asked = new Dictionary<string, Place>(StringComparer.FromComparison(Names));
        foreach (var d in dirs) asked.TryAdd(d, new(Ask(d).Answer, before.GetValueOrDefault(d) is { Answer.IsCompleted: true, Silent: false } ? now + 2000 : now));
        _places = asked;
        return [.. asked.Where(a => wait.Contains(a.Key)).Select(a => a.Value.Answer)];
    }

    /// <summary>The path is in a place the last scan asked that hasn't answered or was offline, by its name alone: a look into it may
    /// never return, so what is there isn't known, never closed, gone or free of anti-cheat.</summary>
    internal static bool Silent(string? path)
    {
        if (path is not { Length: > 0 } || _places is not { Count: > 0 } places) return false;
        try
        {
            var p = GameFiles.DirKey(path);
            return places.Any(a => a.Value.Silent && (p.Equals(a.Key, Names) || p.StartsWith(a.Key.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, Names)));
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException) { return false; }
    }

    internal static bool Silent(Game g) => Silent(g.InstallDir) || Silent(g.ExePath);

    /// <summary>It answered within <see cref="Limit"/> of the question, and isn't offline.</summary>
    internal static bool Answers(string dir) => Ask(dir) is var asked
        && (asked.Answer.IsCompleted || !asked.Slow && Limit - asked.Age.Elapsed is { Ticks: > 0 } left && asked.Answer.Wait(left)) && !asked.Answer.Result.Offline;

    /// <summary>Asks what each link among <paramref name="entries"/> names, all at once, before <see cref="Final"/> waits for them one by one.</summary>
    internal static void AskLinks(IEnumerable<(string Path, bool MayLink, bool Folder)> entries)
    {
        foreach (var e in entries.Where(e => e.MayLink))
            try { if (LinkOf(e.Path, e.Folder) is { } to) Ask(to); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException) { }   // Final says what it is
    }

    /// <summary>Those of <paramref name="dirs"/> that answer, all asked at once.</summary>
    internal static List<string> Answering(IReadOnlyCollection<string> dirs)
    {
        foreach (var dir in dirs) Ask(dir);
        return dirs.Where(Answers).ToList();
    }

    /// <summary>What <paramref name="path"/> leads to is on a drive or share that doesn't answer (<see cref="SteamSource.Offline"/>).</summary>
    static bool Offline(string path)
    {
        try { Directory.GetFileSystemEntries(path); return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return SteamSource.Offline(e); }
    }

    // a link to nothing
    static bool Gone(string path)
    {
        try { Directory.GetFileSystemEntries(path); return false; }
        catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException || SteamSource.NotReady(e)) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // null: it can't be listed, remembered as a list is: each try on a share that doesn't answer waits for it
    static Library? Read(string library)
    {
        var apps = Path.Combine(library, "steamapps");
        lock (Reading.GetOrAdd(library, _ => new()))
        try
        {
            if (_failed.TryGetValue(library, out var failed) && failed.Elapsed < Keep) return null;
            if (_read.TryGetValue(library, out var off) && off.Offline && off.Age.Elapsed < Keep) return off;
            var written = Directory.GetLastWriteTimeUtc(apps).Ticks;
            if (_read.TryGetValue(library, out var known) && known.Written == written && known.Age.Elapsed < Keep && known.Damaged.TrueForAll(d => WrittenAt(d.Path) == d.Written)) return known;
            var read = new Library(written, [], [], new(), Stopwatch.StartNew());
            var again = false;
            var stamps = new Dictionary<string, long>();
            var acfs = GameFiles.Entries(apps).Where(e => !e.Folder && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression("appmanifest_*.acf", e.Name, OperatingSystem.IsWindows()))
                .Select(e => Path.Combine(apps, e.Name)).ToArray();
            foreach (var (acf, first) in acfs.Zip(Each(acfs, acf => (One: Parse(acf, out var said), Said: said))))
            {
                var (one, said) = first;
                // Steam may be writing it: looked at once more, one wait for all
                if (one == null && File.Exists(acf))
                {
                    if (!again) Thread.Sleep(Again);
                    again = true;
                    stamps[acf] = WrittenAt(acf);   // before the read: a write after it is seen
                    one = Parse(acf, out said);
                }
                var named = Named(acf);
                if (one is var (app, folder, claim)) read.Apps.Add(new(app, folder, claim));
                else
                {
                    read.Unread.Add(said != 0 && said != named ? 0 : named);
                    read.Damaged.Add((acf, stamps.GetValueOrDefault(acf)));
                }
            }
            return _read[library] = read;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (e is DirectoryNotFoundException or FileNotFoundException || SteamSource.NotReady(e)) return new(0, [], [], new(), Stopwatch.StartNew()) { None = true };
            if (SteamSource.Offline(e)) return _read[library] = new(0, [], [], new(), Stopwatch.StartNew()) { Offline = true };
            _failed[library] = Stopwatch.StartNew();
            return null;
        }
    }

    static long WrittenAt(string file)
    {
        try { return File.GetLastWriteTimeUtc(file).Ticks; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The app a manifest's file name gives, 0: none.</summary>
    internal static uint Named(string acf) => AppId(Path.GetFileNameWithoutExtension(acf)["appmanifest_".Length..]);

    const int Again = 100;   // ms
    sealed record Failed(string Root, Stopwatch Age);
    static volatile Failed? _unread;   // the libraryfolders.vdf that last couldn't be read twice: no wait for each game

    internal static bool LibrariesRead(string steamRoot)
    {
        if (LibrariesParse(steamRoot)) return true;
        if (_unread is { } u && u.Root == steamRoot && u.Age.Elapsed < Keep) return false;
        Thread.Sleep(Again);
        if (LibrariesParse(steamRoot)) return true;
        _unread = new(steamRoot, Stopwatch.StartNew());
        return false;
    }

    // libraryfolders.vdf names every library with one path, or there is no steamapps to have any
    static bool LibrariesParse(string steamRoot)
    {
        var apps = Path.Combine(steamRoot, "steamapps");
        if (Text(Path.Combine(apps, "libraryfolders.vdf")) is not { } text) return SteamSource.Absent(apps);
        var at = 0;
        return Pairs(text, ref at, 0) is [{ Kids: { } libraries } root] && Same(root.Key, "libraryfolders")
            && libraries.All(l => l.Kids != null ? One(l.Kids, "path") is { Length: > 0 } : !Digits(l.Key) || l.Value.Length > 0);
    }

    // null: it can't be read, or is over the proxy's cap
    static string? Text(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (f.Length > 1 << 20) return null;
            var b = new byte[f.Length];
            f.ReadExactly(b);
            return Encoding.UTF8.GetString(b);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <param name="said">the app the manifest names, 0 when that can't be read</param>
    internal static (uint App, string Folder, int Claim)? Parse(string acf, out uint said)
    {
        said = 0;
        if (Text(acf) is not { } text) return null;
        var at = 0;
        if (Pairs(text, ref at, 0) is not [{ Kids: { } app } root] || !Same(root.Key, "AppState")) return null;
        said = AppId(One(app, "appid") ?? "");
        if (said == 0 || One(app, "installdir") is not { } dir || dir is "" or "." or ".." || dir.IndexOfAny(['\\', '/', ':']) >= 0) return null;
        var size = One(app, "SizeOnDisk") ?? "";
        var bytes = Digits(size) && size.Any(c => c != '0');
        return (said, dir, !bytes ? 0 : One(app, "StateFlags") is { Length: <= 10 } flags && Digits(flags) && (ulong.Parse(flags) & 4) != 0 ? 2 : 1);
    }

    static bool Digits(string s) => s.Length > 0 && s.All(char.IsAsciiDigit);
    static uint AppId(string s) => s.Length <= 10 && Digits(s) && uint.TryParse(s, out var id) ? id : 0;
    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    // the one string value of a key: null when it is missing, an object or there twice
    static string? One(List<Node> kids, string key) => kids.Where(k => Same(k.Key, key)).ToList() is [{ Kids: null } one] ? one.Value : null;

    sealed record Node(string Key, string Value, List<Node>? Kids);

    // the proxy's vdf_pairs: quoted strings with backslash escapes and braces, nothing else; null when the text isn't that
    static List<Node>? Pairs(string t, ref int i, int depth)
    {
        var list = new List<Node>();
        while (true)
        {
            Space(t, ref i);
            if (i >= t.Length) return depth == 0 ? list : null;
            if (t[i] == '}') { i++; return depth > 0 ? list : null; }
            if (Quoted(t, ref i) is not { } key) return null;
            Space(t, ref i);
            if (i < t.Length && t[i] == '{')
            {
                i++;
                if (depth >= 32 || Pairs(t, ref i, depth + 1) is not { } kids) return null;
                list.Add(new(key, "", kids));
            }
            else if (Quoted(t, ref i) is { } value) list.Add(new(key, value, null));
            else return null;
        }
    }

    static void Space(string t, ref int i) { while (i < t.Length && t[i] is (' ' or '\t' or '\r' or '\n')) i++; }

    static string? Quoted(string t, ref int i)
    {
        if (i >= t.Length || t[i] != '"') return null;
        var s = new StringBuilder();
        for (i++; i < t.Length && t[i] != 0; i++)
        {
            if (t[i] == '"') { i++; return s.ToString(); }
            if (t[i] != '\\') { s.Append(t[i]); continue; }
            if (++i >= t.Length || t[i] == 0) return null;
            s.Append(t[i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', var c => c });
        }
        return null;
    }
}
