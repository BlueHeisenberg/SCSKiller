namespace SCSKiller.Core.App;

/// <summary>What anti-cheat checks found, by game id: kept until a finished check that passed over no Steam library finds none,
/// whatever changed since (the game, its scan result, SCSKiller itself). A check that didn't finish never writes here.</summary>
sealed class EarlierFindings(AppStore store)
{
    /// <param name="Lost">earlier findings couldn't be read: every game is not known until a finished check of it</param>
    /// <param name="Checked">the games finished checks found clean since then</param>
    internal sealed record Saved(Dictionary<string, Finding> Games, bool Lost = false, List<string>? Checked = null);
    /// <param name="Own">the game's own files hold it: a finished look at them decides, whatever library is left out</param>
    internal sealed record Finding(AntiCheat Files, bool Vac, bool Own = false);

    /// <summary>The Steam libraries the user left out, as far as they matter to a finding: <see cref="There"/> keeps one,
    /// also while the library's drive is gone: a pulled drive makes no game free.</summary>
    internal enum LeftOut { None, There }

    readonly object _gate = new();
    readonly List<Action<Saved>> _unsaved = [];
    readonly Dictionary<(string Id, bool Vac), long> _kept = [];
    Saved? _saved;
    long _now;

    /// <summary>Taken before a check: a finding kept after it isn't dropped by that check.</summary>
    public long Now { get { lock (_gate) { _ = Current; return _now; } } }

    Saved Current
    {
        get
        {
            if (_saved != null) return _saved;
            Change(_ => { });
            return _saved!;
        }
    }

    public AntiCheat Files(string id) { lock (_gate) return Current.Games.GetValueOrDefault(id)?.Files ?? AntiCheat.None; }

    public bool Has(string id) { lock (_gate) return Current.Games.ContainsKey(id); }

    /// <summary>Nothing is known of the game: the findings were lost, and no finished check of it came since.</summary>
    public bool Unknown(string id) { lock (_gate) return Current.Lost && Current.Checked?.Contains(id) != true; }

    /// <param name="own">the game's own files hold it, null when it can't be told</param>
    public void Keep(string id, AntiCheat found, bool? own)
    {
        if (found == AntiCheat.None) return;
        lock (_gate)
        {
            _kept[(id, false)] = ++_now;
            var was = Current.Games.GetValueOrDefault(id);
            var held = own ?? (was?.Files == found && was.Own);
            if (was?.Files != found || was.Own != held) Change(s => s.Games[id] = new(found, s.Games.GetValueOrDefault(id)?.Vac == true, held));
        }
    }

    /// <summary>What a check of the game's files counts as: <paramref name="found"/>, or the earlier finding (<paramref name="kept"/>)
    /// when it found none and didn't finish (<paramref name="late"/>) or passed over a library. A finished one drops it.</summary>
    public AntiCheat Settle(string id, AntiCheat found, ref bool late, bool passed, long since, LeftOut left, out bool kept)
    {
        kept = false;
        if (found is AntiCheat.EasyAntiCheat or AntiCheat.BattlEye || found != AntiCheat.None && !late) return found;
        lock (_gate)
        {
            var was = Files(id);
            if (was == AntiCheat.None) return found;
            if (Current.Games[id].Own) left = LeftOut.None;
            if (late || passed || left == LeftOut.There || _kept.GetValueOrDefault((id, false)) > since)
            {
                (late, kept) = (false, true);
                return was;
            }
            Change(s => Set(s, id, new(AntiCheat.None, s.Games.GetValueOrDefault(id)?.Vac == true)));
            return found;
        }
    }

    /// <summary>The VAC check's answer, or VAC when an earlier one said so and this one can't tell or passed over a library.</summary>
    public bool? Vac(string id, bool? said, bool passed, long since, LeftOut left)
    {
        lock (_gate)
        {
            var was = Current.Games.GetValueOrDefault(id)?.Vac == true;
            if (said == true)
            {
                _kept[(id, true)] = ++_now;
                if (!was) Change(s => s.Games[id] = (s.Games.GetValueOrDefault(id) ?? new(AntiCheat.None, false)) with { Vac = true });
            }
            else if (was)
            {
                if (said == null || passed || left == LeftOut.There || _kept.GetValueOrDefault((id, true)) > since) return true;
                Change(s => Set(s, id, (s.Games.GetValueOrDefault(id) ?? new(AntiCheat.None, false)) with { Vac = false }));
            }
            return said;
        }
    }

    /// <summary>A finished check that passed over no library found the game clean.</summary>
    public void Clean(string id)
    {
        lock (_gate)
            if (Unknown(id)) Change(s => { if (s.Checked?.Contains(id) != true) s.Checked?.Add(id); });
    }

    static void Set(Saved s, string id, Finding to)
    {
        if (to is { Files: AntiCheat.None, Vac: false }) s.Games.Remove(id);
        else s.Games[id] = to;
    }

    // on what is on disk now, which another SCSKiller process may have changed; one that can't be saved counts in this run
    // and goes in with the next
    void Change(Action<Saved> change)
    {
        _unsaved.Add(change);
        if (store.ChangeFindings(_unsaved, out var saved) is { } now) _saved = now;
        else change(_saved ??= new([], Lost: true, Checked: []));   // it can't be read just now: lost for this run
        if (saved) _unsaved.Clear();
    }
}
