using SCSKiller.Core.Games;
using SCSKiller.Core.Planning;
using static SCSKiller.Core.Planning.PsoDb;

namespace SCSKiller.Core.Dx9;

/// <summary>A DirectX 9 game's plan: every vertex and pixel shader <see cref="Dx9Reader"/> found, each once, which
/// scskiller_warm9 creates through DXVK and draws with (proxy/warm9.cpp), on NVIDIA under Windows. No recording: a D3D9 shader
/// compiles to a Vulkan pipeline library of its own whatever it is drawn with (DXVK 3.2.1 with the graphics pipeline library
/// NVIDIA's driver has), so the shaders alone are the plan. The work folder holds scskiller_gen.db ('B' blobs, then
/// <see cref="Tag"/> items) and <see cref="WorkFile"/>, which sends the warm to scskiller_warm9 (Warmer.StartOne).</summary>
public static class Dx9Plan
{
    public const string Platform = "D3D9 (DXVK)";

    /// <summary>A plan and gen db item: u32 stage (1 VS, 2 PS), the shader's SHA-1 (PsoDb.D3D11Item's layout).</summary>
    public const char Tag = '7';

    /// <summary>The most shaders a game compiles: NVIDIA's Vulkan cache indexes 4 GB of a file, and what is past it is lost
    /// (Black Mesa's 1,189,010: 29 GB written, about a quarter kept). At 27 KB each, the most measured (Garry's Mod: 720 MB for
    /// 28,045), about 3 GB, which leaves room for what the game adds.</summary>
    public const int MaxShaders = 110_000;

    /// <summary>A Source game with more shaders than <see cref="MaxShaders"/>, some of them of many combinations: what the game's
    /// page and <see cref="App.ScsKiller.CombosQuestion"/> let the user choose about.</summary>
    internal static bool OverLimit(ShaderIndex index) => index.Shaders.Count >= MaxShaders && index.Maps.Any(m => m.Library.EndsWith(Dx9Reader.Many, StringComparison.Ordinal));

    /// <summary>In a work folder: its plan is a DirectX 9 one, warmed by scskiller_warm9 (<see cref="WarmExe"/>).</summary>
    public const string WorkFile = "scskiller_d3d9.txt";

    public const string ReadyReason = "compiles every DirectX 9 shader through DXVK (the game runs on Vulkan from then on)";
    public const string WindowsOnly = "runs on DirectX 9: on Linux, Proton's DXVK compiles it (its Steam shader cache)";
    public const string NvidiaOnly = "runs on DirectX 9: SCSKiller compiles it through DXVK on NVIDIA only";
    public const string OffReason = "runs on DirectX 9: compiling it through DXVK is off in Settings";
    public const string AntiCheatReason = "runs on DirectX 9 and has anti-cheat: SCSKiller doesn't put DXVK's d3d9.dll in its folder";

    public const string AskVacReason = "runs on DirectX 9 and uses VAC: turn on \"Use DXVK in this game\" on its page to compile it";

    /// <summary>The warm exe of a game's bitness, relative to native\.</summary>
    public static string WarmExe(bool x86) => x86 ? Path.Combine("x86", "scskiller_warm9.exe") : "scskiller_warm9.exe";

    public static bool IsWork(string workDir) => File.Exists(Path.Combine(workDir, WorkFile));

    /// <summary>Whether a DirectX 9 game compiles here: Windows, NVIDIA (AMD's own DirectX 9 cache wants the recorder's draws,
    /// Planner.Dx9AmdReason), and a folder DXVK can go in (<see cref="DxvkD3D9.Blocker"/>). The setting and the anti-cheat
    /// check are the app's (ScsKiller's status).</summary>
    public static PlanCheck Check(Game game, EngineInfo engine, VendorCaps caps)
    {
        if (engine.Unsupported != null) return new(Readiness.Unsupported, engine.Unsupported);
        if (!OperatingSystem.IsWindows()) return new(Readiness.Unsupported, WindowsOnly);
        if (!caps.Profile.StartsWith("nvidia", StringComparison.Ordinal))
            return new(Readiness.Unsupported, caps.Profile.StartsWith("amd", StringComparison.Ordinal) ? Planner.Dx9AmdReason : NvidiaOnly);
        return DxvkD3D9.Blocker(game) is { } why ? new(Readiness.Unsupported, $"runs on DirectX 9: {why}") : new(Readiness.Ready, ReadyReason);
    }

    public static Rec Item(Stage stage, string sha1) => new(Tag, D3D11Item(stage, sha1));

    public static (Stage Stage, string Sha1) ParseItem(ReadOnlySpan<byte> payload) => ((Stage)BitConverter.ToUInt32(payload), Hex(payload.Slice(4, 20)));

    /// <summary>The plan: vertex shaders then pixel shaders, each by SHA-1; without the ones only a Source shader of many
    /// combinations has when the game's page leaves those out (<see cref="VendorCaps.FewCombos"/>).</summary>
    public static Plan Build(Game game, ShaderIndex index, VendorCaps caps, string outDir, IProgress<string>? log)
    {
        var few = !caps.FewCombos || !index.Maps.Any(m => m.Library.EndsWith(Dx9Reader.Many, StringComparison.Ordinal)) ? null
            : index.Maps.Where(m => !m.Library.EndsWith(Dx9Reader.Many, StringComparison.Ordinal)).SelectMany(m => m.Shaders).ToHashSet();
        var shaders = index.Shaders.Values.Where(s => s.Stage is Stage.Vertex or Stage.Pixel && few?.Contains(s.Sha1) != false)
            .OrderBy(s => s.Stage).ThenBy(s => s.Sha1, StringComparer.Ordinal).ToList();
        Directory.CreateDirectory(outDir);
        var plan = new Plan(game.Id, index.ContentHash, Platform, caps.Profile, new PlanStats(0, shaders.Count, 0, 0, false, StageSets: shaders.Count,
            UnreadLibraries: Math.Max(index.Unread?.Count ?? 0, few != null ? 1 : 0)), Path.Combine(outDir, "plan.bin"));
        PlanFile.Write(plan, shaders.Select(s => Item(s.Stage, s.Sha1)));
        log?.Report($"plan: {shaders.Count} DirectX 9 shaders ({string.Join(", ", shaders.GroupBy(s => s.ShaderModel).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}"))}) "
            + $"through DXVK {DxvkD3D9.Version}, {new FileInfo(plan.FilePath).Length / 1024} KiB -> {plan.FilePath}");
        return plan;
    }

    /// <summary>The warm's work folder: scskiller_gen.db with each planned shader's bytes read again from the game ('B'), then
    /// its items in plan order; an item whose bytes didn't read (the game was patched since) is left out and counted in
    /// Planner.SkippedFile. An empty scskiller.db for the app's own checks, and <see cref="WorkFile"/>.</summary>
    public static void Materialize(Plan plan, Game game, EngineInfo engine, IEngineReader reader, string workDir, IProgress<string>? log, CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        GenRam.Drop(workDir);
        foreach (var f in new[] { Vulkan.VulkanPlan.WorkFile, Vulkan.VulkanPlan.ValidatedFile }) File.Delete(Path.Combine(workDir, f));
        var items = PlanFile.Read(plan.FilePath).Records.Where(r => r.Tag == Tag).ToList();
        var want = items.Select(r => ParseItem(r.Payload).Sha1).ToHashSet();
        var gen = Path.Combine(workDir, "scskiller_gen.db");
        var tmp = gen + ".tmp";
        var have = new HashSet<string>();
        using (var f = new BufferedStream(File.Create(tmp), 1 << 20))
        {
            reader.ReadShaders(game, engine, want, (h, b) =>
            {
                lock (have)
                    if (want.Contains(h) && have.Add(h))
                    {
                        WriteBlob(f, h, b);
                        Planner.Steps.Value?.Invoke("shaders read from the game", have.Count, want.Count);
                    }
            }, ct);
            foreach (var r in items.Where(r => have.Contains(ParseItem(r.Payload).Sha1))) Write(f, r.Tag, r.Payload);
        }
        File.Move(tmp, gen, overwrite: true);
        File.WriteAllBytes(Path.Combine(workDir, "scskiller.db"), []);
        var skipped = items.Count - have.Count;
        File.WriteAllText(Path.Combine(workDir, Planner.SkippedFile), $"{skipped} 0");
        File.WriteAllText(Path.Combine(workDir, WorkFile), Platform);
        log?.Report($"{game.Name}: {have.Count:N0} DirectX 9 shaders to compile" + (skipped > 0 ? $", {skipped:N0} left out: their bytes changed since the game was read" : ""));
    }
}
