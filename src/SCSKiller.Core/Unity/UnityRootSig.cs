using SCSKiller.Core;
using SCSKiller.Core.Planning;

namespace SCSKiller.Core.Unity;

/// <summary>Unity's D3D12 root signatures, built from the shaders' own resource bindings.
///
/// Unity ships no root signatures: its player builds them at run time (UnityReader.cs:18), so SCSKiller has to
/// reproduce them from what the shaders say. Measured against Dofus 3 (Unity 6000.3.16f1, D3D12): a root
/// signature is a function of the shaders' resource counts alone — 98 shader groups in the recording, none of
/// them with more than one root signature — so the construction below reproduces all of them.
///
/// The shape, as the recording shows it:
///   - the vertex stage's root constant buffers (b0, b1, b2), one per constant buffer the vertex shader binds;
///     then the pixel stage's (b0, b1), one per constant buffer the pixel shader binds
///   - then, per stage, a descriptor table of the stage's SRVs and one of its samplers
/// Every table's ranges are at register 0 in space 0; the SRV table's range is at offset 0 and the sampler's
/// at OFFSET_APPEND, as Unity writes them.
///
/// The counts come from the shaders: a stage's root constant buffers are its constant buffer bindings, and
/// its tables hold its SRV and sampler bindings.</summary>
public static class UnityRootSig
{
    /// <summary>Unity's root signature for a set of shaders.</summary>
    public static RootSig.Desc Build(IReadOnlyDictionary<Stage, ShaderInfo> stages)
    {
        var rows = new List<uint[]>();

        // the root constant buffers: the vertex stage's, then the pixel stage's
        foreach (var stage in new[] { Stage.Vertex, Stage.Pixel })
        {
            if (!stages.TryGetValue(stage, out var sh)) continue;
            var vis = RootSig.Vis(stage);
            for (var i = 0; i < sh.Counts.Cb; i++) rows.Add([2, vis, (uint)i, 0, 0]);
        }

        // the descriptor tables: per stage, the SRVs then the samplers. Unity writes the SRV table's range at
        // offset 0 and the sampler's at OFFSET_APPEND, so the SRV row carries an explicit offset and the
        // sampler row does not (a row without one is at OFFSET_APPEND).
        foreach (var stage in new[] { Stage.Vertex, Stage.Pixel })
        {
            if (!stages.TryGetValue(stage, out var sh)) continue;
            var vis = RootSig.Vis(stage);
            if (sh.Counts.Srv > 0) rows.Add([0, vis, 0, (uint)sh.Counts.Srv, 0, 0, 0, 0]);          // SRVs, at offset 0
            if (sh.Counts.Sampler > 0) rows.Add([0, vis, 3, (uint)sh.Counts.Sampler, 0, 0, 0]);        // samplers, at OFFSET_APPEND
        }

        // D3D12_ROOT_SIGNATURE_FLAG_ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT, as Unity sets it
        return new RootSig.Desc(1, rows, Version10: true);
    }
}
