using SCSKiller.Core.Dx9;

namespace SCSKiller.Core.App;

/// <summary>DirectX 9 on NVIDIA (Dx9Plan): the game is switched to DXVK's d3d9.dll (<see cref="DxvkD3D9"/>) before its
/// compile, so the Vulkan cache scskiller_warm9 fills is the one the game reads. SCSKiller's copy is recorded
/// (GameRecord.Dxvk9Dll) and taken out by its hash when the setting is turned off, anti-cheat shows up, or SCSKiller is uninstalled.</summary>
public sealed partial class ScsKiller
{
    /// <summary>Why a DirectX 9 game isn't compiled, ahead of the plan's own check; null for any other game, or one that is.
    /// Anti-cheat or VAC (an unfinished check counts) keeps SCSKiller's DLL out of its folder: only a DXVK the game already
    /// runs on lets it compile, as nothing goes into the folder then.</summary>
    string? Dx9Blocked(Game g, GameRecord rec, EngineInfo? engine, AntiCheat antiCheat, bool vac)
    {
        if (!Dx9Reader.Is(engine)) return null;
        if (!Settings.Dx9Dxvk) return Dx9Plan.OffReason;
        if (!vac && antiCheat == AntiCheat.None || DxvkD3D9.Of(g.ExePath) == DxvkD3D9.Kind.OtherDxvk) return null;
        if (antiCheat != AntiCheat.None) return Dx9Plan.AntiCheatReason;
        if (!rec.DxvkVac) return Dx9Plan.AskVacReason;
        return null;
    }

    /// <summary>The page's switch for a VAC game: a ban is permanent, so SCSKiller never puts DXVK in one by itself, only once
    /// the user turned it on there, warned each time. Null: not a VAC game, or it has a DXVK of its own already.</summary>
    bool? VacAnswer(Game g, GameRecord rec, EngineInfo? engine, bool vac) =>
        vac && OnDxvk(engine) && (rec.Dxvk9Dll != null || DxvkD3D9.Of(g.ExePath) != DxvkD3D9.Kind.OtherDxvk) ? rec.DxvkVac : null;

    bool? OverlayOff(Game g, GameRecord rec, EngineInfo? engine)
    {
        if (!OnDxvk(engine)) return null;
        try { return Dx9Games.ForeignConf(g.ExePath) || rec.Dxvk9Dll == null && DxvkD3D9.Of(g.ExePath) == DxvkD3D9.Kind.OtherDxvk ? null : rec.DxvkOverlayOff; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The window's question once a compile read a game with more shaders than the driver's cache holds
    /// (<see cref="Dx9Plan.OverLimit"/>), as <see cref="OldPlansQuestion"/>: true leaves out the ones of many combinations, false
    /// compiles them up to the limit, null: not answered. Few: the choice in use.</summary>
    public Func<(string Title, string Text, bool Few), CancellationToken, Task<bool?>>? CombosQuestion { get; set; }

    public static (string Title, string Text, bool Few) CombosText(string name, bool few) => ($"{name} has more shaders than the driver's cache holds",
        "NVIDIA's cache for this game loses what is past 4 GB. A few of its shaders have over 1,000 combinations each, of which the game uses "
        + "few. All the others compile either way, and what isn't compiled now compiles while you play.", few);

    /// <summary>Asks <see cref="CombosQuestion"/> before the plan of a compile a person started, each time. No answer, or
    /// no window to ask in: the compile goes on with the last one (<see cref="GameRecord.DxvkFewCombos"/>).</summary>
    async Task AskCombos(Game game, GameRecord rec, EngineInfo engine, ShaderIndex index, CancellationToken ct)
    {
        if (!Dx9Reader.Is(engine)) return;
        if (!Dx9Plan.OverLimit(index)) { rec.DxvkFewCombos = false; return; }   // all of them fit (an earlier build's may not have)
        if (CombosQuestion is not { } ask || Unseen()) return;
        lock (_lock)
            if (!_asksOldPlans.Contains(game.Id)) return;   // a compile no person just started
        bool? few = null;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(OldPlansWait);
        ShowWait(QueueStage.Paused, OldPlansWaitNote);
        try { few = await ask(CombosText(game.Name, rec.DxvkFewCombos), wait.Token).WaitAsync(wait.Token); }
        catch (Exception e) when (!ct.IsCancellationRequested) { Log?.Report($"{game.Name}: no answer about its shaders of many combinations: {e.Message}"); }
        finally { EndWait(OldPlansWaitNote); }
        ct.ThrowIfCancellationRequested();
        Log?.Report($"{game.Name}: more than {Dx9Plan.MaxShaders:N0} shaders, the ones of many combinations {((few ?? rec.DxvkFewCombos) ? "left out" : "up to the limit")}{(few == null ? " (no answer)" : "")}");
        if (few is not { } answer) return;
        rec.DxvkFewCombos = answer;
        AppStore.Locked(Path.Combine(Store.GameDir(game.Id), "state.json"), () =>
        {
            var r = Store.LoadGame(game.Id);
            r.DxvkFewCombos = answer;
            Store.SaveGame(game.Id, r);
        }, TimeSpan.FromSeconds(5));
    }

    bool? FewCombos(Game g, GameRecord rec, EngineInfo? engine) => OnDxvk(engine) && Dx9Games.SourceBin(g.ExePath) != null ? rec.DxvkFewCombos : null;

    bool OnDxvk(EngineInfo? engine) => OperatingSystem.IsWindows() && OwnDriver == GpuVendor.Nvidia && Dx9Reader.Is(engine) && engine!.Unsupported == null;

    /// <summary>A compiled DirectX 9 game whose DXVK is no longer in its folder (taken out by hand, by another program or an
    /// update): it runs on DirectX 9, which reads nothing of the compile. Null otherwise.</summary>
    string? DxvkGone(Game g, EngineInfo? engine) => OnDxvk(engine) && DxvkD3D9.Of(g.ExePath) == DxvkD3D9.Kind.None
        ? "DXVK is no longer in its folder, so the game doesn't use the compile. Compile again to put it back" : null;

    /// <summary>Before a DirectX 9 compile: the game runs on DXVK from here on. Puts the shipped DLL beside the exe when its
    /// folder has none (after the anti-cheat and VAC check an install does, <see cref="RefuseAntiCheat"/>), and records
    /// SCSKiller's copy so it can be taken out. A DXVK already there is used as it is. Throws InvalidOperationException with
    /// the reason otherwise: the compile doesn't start.</summary>
    void PlaceDxvk(Game game, string id, GameRecord rec)
    {
        if (!Settings.Dx9Dxvk) throw new InvalidOperationException($"{game.Name}: {Dx9Plan.OffReason}");
        switch (DxvkD3D9.Of(game.ExePath))
        {
            case DxvkD3D9.Kind.OtherDxvk:
                return;   // the game's own DXVK, or the user's: the warm runs on it
            case DxvkD3D9.Kind.Foreign:
                throw new InvalidOperationException($"{game.Name}: {DxvkD3D9.ForeignReason}");
            case DxvkD3D9.Kind.Ours when rec.Dxvk9Dll != null:
                break;
            case DxvkD3D9.Kind.Ours:
                RecordDxvk(id, rec, DxvkD3D9.Beside(game.ExePath));   // placed by a run whose record was lost: still SCSKiller's to take out
                break;
        }
        RefuseAntiCheat(game, rec, vacAccepted: rec.DxvkVac);
        // recorded first: a crash between the two leaves a record whose removal finds nothing, never a DLL no record names
        RecordDxvk(id, rec, Path.Combine(Dx9Games.DllDir(game.ExePath), DxvkD3D9.Dll));
        string dll;
        try { dll = DxvkD3D9.Install(game, l => Log?.Report(l)); }
        catch (InvalidOperationException)
        {
            if (!DxvkD3D9.IsOurs(rec.Dxvk9Dll!)) RecordDxvk(id, rec, null);
            throw;
        }
        if (!DxvkD3D9.IsOurs(dll)) RecordDxvk(id, rec, null);   // another DXVK appeared meanwhile: not SCSKiller's
        else
            try { Dx9Games.SetOverlay(game.ExePath, !rec.DxvkOverlayOff); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log?.Report($"{game.Name}: DXVK's overlay couldn't be set ({e.Message})"); }
    }

    void RecordDxvk(string id, GameRecord rec, string? dll)
    {
        rec.Dxvk9Dll = dll;
        AppStore.Locked(Path.Combine(Store.GameDir(id), "state.json"), () =>
        {
            var r = Store.LoadGame(id);
            r.Dxvk9Dll = dll;
            Store.SaveGame(id, r);
        }, TimeSpan.FromSeconds(5));
    }

    /// <summary>Takes SCSKiller's DXVK out of one game's folder (by its hash: a d3d9.dll that replaced it stays) and clears
    /// the record. False when the DLL is held (the game runs): tried again at the next one.</summary>
    bool TakeOutDxvk(string id, string name, string why)
    {
        var rec = Store.LoadGame(id);
        if (rec.Dxvk9Dll is not { } dll) return true;
        if (!DxvkD3D9.Remove(dll, out var held))
        {
            Log?.Report($"{name}: DXVK's d3d9.dll stays in {Path.GetDirectoryName(dll)} for now ({held})");
            return false;
        }
        AppStore.Locked(Path.Combine(Store.GameDir(id), "state.json"), () =>
        {
            var r = Store.LoadGame(id);
            r.Dxvk9Dll = null;
            Store.SaveGame(id, r);
        }, TimeSpan.FromSeconds(5));
        Log?.Report($"{name}: DXVK's d3d9.dll taken out of {Path.GetDirectoryName(dll)} ({why}): the game runs on DirectX 9 again");
        return true;
    }

    /// <summary>The setting turned off: SCSKiller's DXVK out of every game it was put in.</summary>
    void RemoveDxvk()
    {
        var games = Path.Combine(Store.DataDir, "games");
        foreach (var dir in Directory.Exists(games) ? Directory.GetDirectories(games) : [])
        {
            var id = AppStore.GameId(Path.GetFileName(dir));
            try { TakeOutDxvk(id, Games.FirstOrDefault(s => s.Game.Id == id)?.Game.Name ?? id, "DirectX 9 through DXVK turned off"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                Log?.Report($"{id}: DXVK's d3d9.dll: {e.Message}");
            }
        }
    }
}
