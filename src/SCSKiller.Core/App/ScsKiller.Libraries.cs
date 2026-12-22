using SCSKiller.Core.Games;

namespace SCSKiller.Core.App;

public sealed partial class ScsKiller
{
    static readonly TimeSpan LibrariesAgain = TimeSpan.FromMinutes(3), LibraryLimit = TimeSpan.FromSeconds(60);   // a dead share takes Windows about 21 s
    readonly SemaphoreSlim _askLibraries = new(0);
    int _askingLibraries;
    volatile IReadOnlyList<string> _deadLibraries = [];

    public IReadOnlyList<string> DeadLibraries => [.. _deadLibraries.Where(l => !LibraryLeftOut(l))];

    /// <summary>The user closed the "can't be reached" line of <paramref name="dir"/>, and it hasn't been back since.</summary>
    public static bool LineClosed(Settings s, string dir) => s.ClosedPlaces?.Contains(GameFiles.DirKey(dir), StringComparer.FromComparison(GameFiles.Names)) == true;

    public static Settings CloseLines(Settings s, IEnumerable<string> dirs) =>
        s with { ClosedPlaces = [.. (s.ClosedPlaces ?? []).Concat(dirs.Select(GameFiles.DirKey)).Distinct(StringComparer.FromComparison(GameFiles.Names))] };

    /// <summary>The closed lines of the places <paramref name="back"/> has seen: lost again, they show again.</summary>
    void Reopen(Func<string, bool> back)
    {
        if (Settings.ClosedPlaces is not { Count: > 0 } closed || closed.Where(back).ToHashSet() is not { Count: > 0 } seen) return;
        try { lock (_settingsWrite) Settings = Settings with { ClosedPlaces = [.. (Settings.ClosedPlaces ?? []).Where(p => !seen.Contains(p))] }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the next look tries again
    }

    // an unplugged drive answers too, without its folders
    static async Task<bool> Holds(string library) =>
        Task.Run(() => Directory.Exists(Path.Combine(library, "steamapps"))) is var look && await Task.WhenAny(look, Task.Delay(LibraryLimit)) == look && look.Result;

    // the settings as they are, the sources' own are the last scan's
    bool LibraryLeftOut(string library) => LeftOutFolder(library) || LeftOutFolder(Path.Combine(library, "steamapps", "common"));

    static readonly TimeSpan PlacesLimit = TimeSpan.FromSeconds(15);
    volatile List<string> _silentPlaces = [];   // what the last scan asked and got no answer from
    volatile List<Game> _silentGames = [];      // known games the last scan couldn't list for such a place: whether one runs is told by its exe's name alone
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _ranAs = new();   // game id -> the exe of its folders it last ran under, when that isn't its own
    volatile List<string> _linked = [];         // known games' folders that are links: they may lead to such a place

    /// <summary>Asks Steam's libraries and the places of the games added by hand side by side, before a scan or the watcher looks into
    /// any (<see cref="SteamManifests.Silent(string?)"/>). Never Steam's own folder.</summary>
    /// <returns>the places, and the questions a scan waits for: none to a place that didn't answer the last one</returns>
    (List<string> Places, Task[] Asked) AskPlaces()
    {
        try
        {
            var names = StringComparer.FromComparison(GameFiles.Names);
            var own = GameFiles.DirKey(SteamSource.Root());
            var leftOut = LeftOutDirs(Games.Select(s => s.Game));
            var places = _sources.OfType<SteamSource>().SelectMany(s => s.Listed()).Where(l => !LibraryLeftOut(l))
                .Concat(Store.LoadManualGames().Select(e => e.InstallDir)).Concat(_linked.Where(l => !leftOut(l))).Concat((Store.LoadAddedLibrary().Folders ?? []).Where(f => !LeftOutFolder(f)))
                .Where(p => p.Length > 0).Select(GameFiles.DirKey).Where(p => !p.Equals(own, GameFiles.Names)).Distinct(names).ToList();
            return (places, SteamManifests.AskAll(places, wait: places.Except(_silentPlaces, names).ToHashSet(names)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return ([], []); }   // the scan says it
    }

    /// <summary>Waits for them, <see cref="PlacesLimit"/> at most for all. One still open after 2 seconds: <see cref="RemoveOwed"/>
    /// starts beside it.</summary>
    void AwaitPlaces((List<string> Places, Task[] Asked) scan, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (!Task.WaitAll(scan.Asked, 2000, ct))
        {
            _ = Task.Factory.StartNew(RemoveOwed, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task.WaitAll(scan.Asked, (int)Math.Max(0, (PlacesLimit - clock.Elapsed).TotalMilliseconds), ct);
        }
        _silentPlaces = [.. scan.Places.Where(SteamManifests.Silent)];
        // the links among the games' folders are asked next, on a thread of its own as the look at them may hang too
        var links = Task.Factory.StartNew(() =>
        {
            var known = Games.Select(s => s.Game).Concat(Store.LoadDiscovered(CoreBuild)).Where(g => g.InstallDir.Length > 0).ToList();
            var leftOut = LeftOutDirs(known);   // as the sources skip them
            return (Left: leftOut, Links: known.Where(g => !SteamManifests.Silent(g)).Select(g => GameFiles.DirKey(g.InstallDir)).Distinct(StringComparer.FromComparison(GameFiles.Names))
                .Where(d => !leftOut(d) && IsLink(d)).ToList());
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (Only != null || !links.Wait(2000, ct)) return;
        _linked = [.. links.Result.Links.Union(_linked.Where(l => SteamManifests.Silent(l) && !links.Result.Left(l)))];
        if (_linked.Except(scan.Places).ToList() is { Count: > 0 } more)
        {
            scan = ([.. scan.Places, .. more], SteamManifests.AskAll([.. scan.Places, .. more], more.ToHashSet()));
            Task.WaitAll(scan.Asked, (int)Math.Max(2000, (PlacesLimit - clock.Elapsed).TotalMilliseconds), ct);
        }
        _silentPlaces = [.. scan.Places.Where(SteamManifests.Silent)];

        static bool IsLink(string dir)
        {
            try { return new DirectoryInfo(dir).LinkTarget != null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>The recorders that have to go and don't wait for a drive that says nothing: first those of games known for
    /// anti-cheat, then those a look at the game's own folder finds it in. On a thread of its own: a link may lead to that drive.</summary>
    void RemoveOwed()
    {
        if (!ManageRecorders) return;
        var recorded = Games.Where(s => !IsUnchecked(s) && !SteamManifests.Silent(s.Game) && RecorderIn(s)).ToList();
        bool Known(GameState s) => s.AntiCheat != AntiCheat.None && !s.AntiCheatUnfinished || s.Vac && !s.VacUnknown;
        void Remove(GameState s)
        {
            try
            {
                if (Known(s))
                {
                    // a look before the lock: behind a link to a silent drive it never returns
                    if (!Directory.Exists(Path.GetDirectoryName(s.Game.ExePath)) || GameFiles.FinalPath(s.Game.InstallDir) == null) return;
                    lock (_recorderLock)
                        if (!_removedFromAll) Reconcile(s);
                    return;
                }
                var late = false;
                var found = GameFiles.DetectAntiCheat(s.Game, steamRoot: "", late: () => late = true);
                if (found != AntiCheat.None && !late) AntiCheatFound(s.Game, found);
            }
            catch (Exception e) { Log?.Report($"{s.Game.Name}: looking for anti-cheat failed: {e.Message}"); }
        }
        // one after the other, but one that hangs holds the next up for 2 seconds only
        foreach (var s in recorded.OrderBy(s => Known(s) ? 0 : 1))
            Task.Factory.StartNew(() => Remove(s), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Wait(2000);
    }

    /// <summary>After each of the app's scans: asks Steam's listed libraries beside it, and the offline ones again while there are
    /// any. One that is back is scanned for its games.</summary>
    void WatchLibraries()
    {
        if (!_manageRecorders) return;
        if (_askLibraries.CurrentCount == 0) _askLibraries.Release();
        AskLibraries();
    }

    void AskLibraries()
    {
        if (Interlocked.Exchange(ref _askingLibraries, 1) != 0) return;
        Task.Run(async () =>
        {
            do
            {
                var scanned = await _askLibraries.WaitAsync(LibrariesAgain);
                try
                {
                    var steams = _sources.OfType<SteamSource>().ToList();
                    var libraries = steams.SelectMany(s => s.Listed()).Where(l => !LibraryLeftOut(l) && (scanned || _deadLibraries.Contains(l))).Distinct().ToList();
                    // the scan's own answer is newer than a kept one
                    var unreached = scanned ? libraries.Where(l => steams.Any(s => s.Unreached.ContainsKey(l))).ToList() : [];
                    if (unreached.Except(_deadLibraries).ToList() is { Count: > 0 } found)
                    {
                        foreach (var l in found) Log?.Report($"Steam: library {l} doesn't answer");
                        _deadLibraries = [.. _deadLibraries, .. found];
                        ScanProgressed?.Invoke();
                    }
                    var before = _deadLibraries;
                    // one without an answer stays as it was
                    var answers = await Task.WhenAll(libraries.Select(async l => unreached.Contains(l) ? true : await SteamManifests.CantBeReached(l, LibraryLimit)));
                    var dead = libraries.Where((l, i) => answers[i] ?? before.Contains(l)).ToList();
                    var seen = new List<string>();
                    foreach (var l in libraries.Where((l, i) => answers[i] == false && LineClosed(Settings, l) && !steams.Any(s => s.Unreached.ContainsKey(l))))
                        if (await Holds(l)) seen.Add(GameFiles.DirKey(l));
                    Reopen(seen.Contains);
                    // an added game's folder that answers again: its game is read
                    var answered = (await Task.WhenAll(_silentPlaces.Except(libraries.Select(GameFiles.DirKey)).Select(p => SteamManifests.CantBeReached(p, LibraryLimit)))).Contains(false);
                    if (dead.Count == before.Count && !dead.Except(before).Any() && !answered) continue;
                    foreach (var l in dead.Except(before)) Log?.Report($"Steam: library {l} doesn't answer");
                    var back = before.Except(dead).Where(libraries.Contains).ToList();
                    if (back.Count > 0 || answered) await ScanAsync(CancellationToken.None);
                    _deadLibraries = [.. dead, .. back.Where(l => steams.Any(s => s.Unreached.ContainsKey(l)))];
                    ScanProgressed?.Invoke();
                }
                catch (Exception e)   // libraryfolders.vdf while Steam writes it, or the scan, whose end asks again at once
                {
                    Log?.Report($"Steam's libraries weren't asked: {e.GetType().Name}");
                    await Task.Delay(LibrariesAgain);
                }
            }
            while (_deadLibraries.Count > 0 || _silentPlaces.Count > 0 || _askLibraries.CurrentCount > 0);
            Volatile.Write(ref _askingLibraries, 0);
            if (_askLibraries.CurrentCount > 0) AskLibraries();   // a scan that ended meanwhile
        });
    }
}
