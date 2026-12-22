using SCSKiller.Core;
using SCSKiller.Core.App;

namespace SCSKiller.Ui.Models;

/// <summary>The real quit (the tray's Quit, or the close button when it quits). With a compile running, the compile stops
/// gracefully and the app exits once the warm has exited (scskiller_warm bounds the driver's cache write: 600 s after its
/// last line, a warm that ignores the stop is ended after 30 s), at most <see cref="Limit"/> later. Quit again meanwhile
/// ("Quit now (loses unsaved cache)") exits at once: the warm job kills the warm.</summary>
public sealed class QuitFlow
{
    TaskCompletionSource? now;   // set while the quit waits for the compile

    public bool Quitting { get; private set; }
    public string Label => now != null ? "Quit now (loses unsaved cache)" : "Quit";

    /// <summary>False: a quit already runs, and one waiting for the compile stops waiting.</summary>
    public bool Begin()
    {
        if (now != null) { now.TrySetResult(); return false; }
        if (Quitting) return false;
        return Quitting = true;
    }

    /// <summary>The longest a quit waits for a compile that doesn't stop: the warm's 600 s, 30 s for one that ignores the stop
    /// and 90 s more. Past it the app exits and the warm job ends the warm.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(720);
    static readonly TimeSpan AfterMerge = TimeSpan.FromSeconds(10);   // the item's own end

    /// <summary>Stops the running compile and waits for its warm to exit, for a second <see cref="Begin"/> or for
    /// <see cref="Limit"/>. Past the limit it still waits for a merge that runs, none starts after it, then at most
    /// <see cref="AfterMerge"/>. <paramref name="stopping"/> runs first, only when there is a compile to wait for.</summary>
    public async Task StopAsync(IScsKiller core, Action stopping, IProgress<string>? log = null)
    {
        if (!core.Compiling) return;   // a removed item's warm too: it is still saving
        now = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stopping();
        StopAll(core);
        await Task.WhenAny(Task.Run(() => Stopped(core, log)), now.Task);
    }

    static async Task Stopped(IScsKiller core, IProgress<string>? log)
    {
        var (clock, limit, told) = (System.Diagnostics.Stopwatch.StartNew(), LimitNow(), false);
        for (var until = limit; core.Compiling; await Task.Delay(250))
        {
            if (clock.Elapsed < limit) continue;
            if (core.EndFolds())
            {
                if (!told) log?.Report("quit: a compile is still going into its game's cache, waiting for it");
                (told, until) = (true, clock.Elapsed + AfterMerge);
            }
            else if (clock.Elapsed >= until)
            {
                log?.Report(FormattableString.Invariant($"quit: the compile hasn't stopped after {clock.Elapsed.TotalSeconds:0} s, quitting without it"));
                return;
            }
        }
    }

    static TimeSpan LimitNow()
    {
#if SCSK_TEST_HOOKS
        // SCSKILLER_TEST_QUIT_WAIT_S=<s>: a shorter limit (E2E)
        if (int.TryParse(Environment.GetEnvironmentVariable("SCSKILLER_TEST_QUIT_WAIT_S"), out var s) && s > 0) return TimeSpan.FromSeconds(Math.Min(s, Limit.TotalSeconds));
#endif
        return Limit;
    }

    public static QueueItem? Running(IScsKiller core) => core.Queue.FirstOrDefault(Format.Running);

    /// <summary>Stops the running compile gracefully (the stop event: in-flight items finish, the driver writes its cache)
    /// and drops the waiting items, which don't outlive the app anyway ("when idle" ones would otherwise start).</summary>
    public static void StopAll(IScsKiller core)
    {
        foreach (var q in core.Queue.Where(q => q.Stage == QueueStage.Waiting).ToList()) core.Remove(q.GameId);
        core.StopQueue();
    }

    /// <summary>The session's end: blocks until the warm exited (a removed item's too), at most <paramref name="max"/>.</summary>
    public static void WaitStopped(IScsKiller core, TimeSpan max)
    {
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); core.Compiling && clock.Elapsed < max;) Thread.Sleep(100);
    }
}

/// <summary>A quit signal on Linux: the session's end as on Windows, then the app exits, even with its UI thread blocked.</summary>
public sealed class SignalQuit
{
    /// <summary>Before the stop, off the UI thread: calls off a wake's resume that would start the queue again.</summary>
    public Action CallOff { get; init; } = () => { };
    /// <summary>On the UI thread, first.</summary>
    public Action Hide { get; init; } = () => { };
    /// <summary>After the wait, off the UI thread.</summary>
    public Func<Task> Flush { get; init; } = () => Task.CompletedTask;
    /// <summary>On the UI thread, last: ends the app.</summary>
    public Action End { get; init; } = () => { };
    /// <summary>Ends the process when <see cref="End"/> hasn't, <see cref="Grace"/> after the wait.</summary>
    public Action Exit { get; init; } = () => Environment.Exit(0);
    /// <summary>The most the stopped warm gets.</summary>
    public TimeSpan Wait { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>From the signal's thread. The stop and the wait run on the thread pool, so a blocked UI thread can't hold
    /// them up: the queue stops with or without a warm yet, and the waiting items are dropped.</summary>
    public async Task RunAsync(IScsKiller core, IUiThread ui)
    {
        ui.TryEnqueue(Hide);
        try
        {
            await Task.Run(() =>
            {
                CallOff();
                QuitFlow.StopAll(core);
                QuitFlow.WaitStopped(core, Wait);
            }).ConfigureAwait(false);
            await Flush().ConfigureAwait(false);
        }
        finally
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ui.TryEnqueue(() =>
            {
                End();
                ended.TrySetResult();
            });
            if (await Task.WhenAny(ended.Task, Task.Delay(Grace)).ConfigureAwait(false) != ended.Task) Exit();
        }
    }
}
