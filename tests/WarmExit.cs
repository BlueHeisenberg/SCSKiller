#:property TargetFramework=net10.0-windows
#:property PublishAot=false
#:property AssemblyName=SCSKiller.Tests
#:project ../src/SCSKiller.Core/SCSKiller.Core.csproj

using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using SCSKiller.Core;
using SCSKiller.Core.App;
using Snapshot = System.Collections.Generic.List<(int Pid, int Parent, string Exe)>;

var temp = Directory.CreateTempSubdirectory("scsk-exit-");
try
{
    var install = temp.CreateSubdirectory("game").FullName;
    var game = new Game("test", "Test", Store.Other, install, Path.Combine(install, "game.exe"));
    var warm = Path.Combine(temp.FullName, "scskiller_warm.exe");
    var staged = Path.Combine(temp.CreateSubdirectory(@"other\games\test\work\stage-10-1").FullName, "game.exe");
    File.WriteAllBytes(warm, [1, 2]);
    File.WriteAllBytes(game.ExePath, [3]);

    // Exercise the watcher without starting the app or running its startup cleanup.
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    var app = (ScsKiller)RuntimeHelpers.GetUninitializedObject(typeof(ScsKiller));
    void Set(string name, object value) => typeof(ScsKiller).GetField(name, flags)!.SetValue(app, value);
    Set("_lock", new object());
    Set("_games", new List<GameState>());
    Set("_silentGames", new List<Game> { game });
    Set("<Store>k__BackingField", new AppStore(Path.Combine(temp.FullName, "observer")));
    app.OwnWarm = _ => false;
    var running = typeof(ScsKiller).GetMethod("DiscoveredGamesRunning", flags)!.CreateDelegate<Func<IReadOnlySet<string>>>(app);

    Snapshot before = [(10, 1, "scskiller_warm.exe"), (20, 10, "game.exe")];
    Snapshot after = [(10, 1, "scskiller_warm.exe")];
    void Check(string label, string? path, Func<Snapshot>? refresh, bool expected, bool remove = false)
    {
        File.Copy(warm, staged, true);
        int polls = 0, parentReads = 0;
        app.Processes = fresh =>
        {
            if (!fresh) throw new Exception($"{label}: expected a fresh list");
            if (++polls == 1) return before;
            return refresh?.Invoke() ?? throw new Exception($"{label}: unexpected refresh");
        };
        app.ProcessPath = pid =>
        {
            if (pid == 20) return path;
            // Both paths were resolved, but the staged file disappears just before the byte comparison.
            if (remove && ++parentReads == 2) File.Delete(staged);
            return warm;
        };
        if (running().Contains("game.exe") != expected) throw new Exception(label);
        if (polls != (refresh == null ? 1 : 2)) throw new Exception($"{label}: got {polls} snapshots");
        if (remove && File.Exists(staged)) throw new Exception($"{label}: staged file wasn't removed");
    }

    Check("staged file removed on exit", staged, () => after, false, remove: true);
    Check("path lost on exit", null, () => after, false);
    Check("live process with unreadable path", null, () => before, true);
    Check("live process with missing file", staged, () => before, true, remove: true);
    Check("failed refresh", null, () => throw new Win32Exception(), true);
    Check("empty refresh", null, () => [], true);
    Check("matching warm", staged, null, false);
    Check("ordinary game", game.ExePath, null, true);
    Console.WriteLine("Windows warm exit checks passed.");
}
finally { temp.Delete(true); }
