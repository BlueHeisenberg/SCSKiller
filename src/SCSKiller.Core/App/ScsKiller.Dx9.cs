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
    string? Dx9Blocked(Game g, EngineInfo? engine, AntiCheat antiCheat, bool vac)
    {
        if (!Dx9Reader.Is(engine)) return null;
        if (!Settings.Dx9Dxvk) return Dx9Plan.OffReason;
        if ((antiCheat != AntiCheat.None || vac) && DxvkD3D9.Of(g.ExePath) != DxvkD3D9.Kind.OtherDxvk) return Dx9Plan.AntiCheatReason;
        return null;
    }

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
                return;
            case DxvkD3D9.Kind.Ours:
                RecordDxvk(id, rec, DxvkD3D9.Beside(game.ExePath));   // placed by a run whose record was lost: still SCSKiller's to take out
                return;
        }
        RefuseAntiCheat(game, rec);
        // recorded first: a crash between the two leaves a record whose removal finds nothing, never a DLL no record names
        RecordDxvk(id, rec, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(game.ExePath))!, DxvkD3D9.Dll));
        string dll;
        try { dll = DxvkD3D9.Install(game, l => Log?.Report(l)); }
        catch (InvalidOperationException)
        {
            if (!DxvkD3D9.IsOurs(rec.Dxvk9Dll!)) RecordDxvk(id, rec, null);
            throw;
        }
        if (!DxvkD3D9.IsOurs(dll)) RecordDxvk(id, rec, null);   // another DXVK appeared meanwhile: not SCSKiller's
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
