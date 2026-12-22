namespace SCSKiller.Core.Vendors;

/// <summary>Intel XeSS as a game starts it (<c>xessD3D12CreateContext</c>, then <c>xessD3D12BuildPipelines</c>), so a warm can start it
/// the same way (scskiller_warm --xess). On NVIDIA, in some games, a device XeSS was started on keeps the pipelines created
/// after it under another driver cache key, with the same compiled code. Shipping or starting XeSS isn't enough to tell (Gears of
/// War: E-Day matches without it), so only a measured game's plan rule turns it on (nv.xess.v1).</summary>
public static class NvXess
{
    public const string DllName = "libxess.dll";

    /// <summary>The game's own XeSS DLL when a warm of it starts XeSS; null: it doesn't, or the install has none.</summary>
    public static string? DllFor(Game g) => Rule(g) ? NvAftermath.DllFor(g, DllName) : null;

    static bool Rule(Game g)
    {
        var exe = Planning.RulesFile.ExeKey(g);
        return Planning.RulesFile.Current.Rules.Any(r => r.Xess is { } games && (games.Contains(g.Id) || games.Contains(exe)));
    }
}
