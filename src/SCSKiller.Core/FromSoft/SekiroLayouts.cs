using SCSKiller.Core.Planning;
using static SCSKiller.Core.Planning.PsoDb;

namespace SCSKiller.Core.FromSoft;

/// <summary>Guesses for Sekiro's D3D11 input layouts on AMD. The signature gives the shader's
/// inputs, but the buffer formats and stream splits below are inferred from retail layout creates.</summary>
internal static class SekiroLayouts
{
    internal static bool Applies(Game game, EngineInfo engine, VendorCaps caps) =>
        caps.Profile == "amd-1" && engine is { Family: FromSoftReader.Family, GraphicsApi: "D3D11" }
        && FromSoftReader.TitleOf(game) is { Exe: "sekiro.exe" };

    // Non-system inputs in declaration order. Even an unread attribute occupies space before the next one.
    internal static IEnumerable<List<LayoutElem>> Guess(IReadOnlyList<SigElement> inputs)
    {
        if (inputs.Count is 0 or > 32) yield break;
        bool Has(string name, int index) => inputs.Any(i => i.Index == index && name.Equals(i.Semantic, StringComparison.OrdinalIgnoreCase));
        bool morph = Has("POSITION", 1), split = morph || Has("BINORMAL", 0);
        uint[] offsets = [0, 0, 0];
        var layout = new List<LayoutElem>(inputs.Count);
        foreach (var i in inputs)
        {
            string name = i.Semantic.ToUpperInvariant();
            uint format = Format(name, i.Index, i.CompType, i.Mask);
            if (format == 0 || (uint)i.Index > 31 || layout.Any(e => e.Semantic == name && e.Index == i.Index)) yield break;
            // Morph meshes store the third tangent ahead of BINORMAL in the shared stream.
            bool geometry = name is "POSITION" or "NORMAL" || name == "TANGENT" && !(morph && i.Index == 2);
            uint slot = morph && geometry && i.Index == 1 ? 2u : split && !geometry ? 1u : 0u;
            layout.Add(new(name, i.Index, format, offsets[slot], slot));
            offsets[slot] += ExactLayouts.FormatSize(format);
        }
        yield return layout;

        // Some passes declare only the skinning inputs but share a buffer with a tangent
        // between NORMAL and BLENDINDICES. Keep the packed guess and try that gap too.
        if (layout is [{ Semantic: "POSITION", Format: 6 }, { Semantic: "NORMAL", Format: 30 },
            { Semantic: "BLENDINDICES", Index: 0, Format: 30 }, { Semantic: "BLENDWEIGHT", Format: 28 }]
            && inputs.All(i => i.Index == 0))
        {
            var padded = new List<LayoutElem>(layout);
            padded[2] = padded[2] with { Offset = layout[2].Offset + 4 };
            padded[3] = padded[3] with { Offset = layout[3].Offset + 4 };
            yield return padded;
            yield return WideIndices(padded, 2);
            yield break;
        }

        int bones = layout.FindIndex(e => e is { Semantic: "BLENDINDICES", Index: 0, Format: 30 });
        if (bones >= 0 && Has("BLENDWEIGHT", 0))
            yield return WideIndices(layout, bones);

        // A trailing TEXCOORD read as xyz also occurs as half4 instead of UNORM8x4.
        // The last element can change size without shifting another attribute.
        if (!morph && inputs[^1].ReadMask == 7 && layout[^1] is { Semantic: "TEXCOORD", Format: 28 } last)
        {
            var alternate = new List<LayoutElem>(layout);
            alternate[^1] = last with { Format = 10 };
            yield return alternate;
        }
    }

    // R16G16B16A16_UINT occupies four more bytes than R8G8B8A8_UINT in this stream only.
    static List<LayoutElem> WideIndices(List<LayoutElem> layout, int index)
    {
        var wide = new List<LayoutElem>(layout);
        var bones = layout[index];
        wide[index] = bones with { Format = 12 };
        for (int i = index + 1; i < wide.Count; i++)
            if (wide[i].Slot == bones.Slot)
                wide[i] = wide[i] with { Offset = wide[i].Offset + 4 };
        return wide;
    }

    // DXBC component type (1 uint, 2 sint, 3 float) and declared mask -> DXGI_FORMAT.
    // Skip an unfamiliar signature rather than guessing the size of its elements.
    static uint Format(string name, int index, int type, byte mask) => (name, type, mask) switch
    {
        ("POSITION", 3, 3) => 16,
        ("POSITION", 3, 7) => 6,
        ("POSITION", 3, 15) => 2,
        ("NORMAL" or "TANGENT" or "BLENDINDICES", 1, 15) or ("BINORMAL", 1, 1) => 30,
        ("NORMAL" or "TANGENT" or "BINORMAL", 3, 7) or ("NORMAL", 3, 15) => 31,
        ("BLENDINDICES", 1, 1) => 42,
        ("BLENDWEIGHT", 3, 15) => 28,
        ("COLOR", 3, 3) => 37,
        ("COLOR", 3, 15) => index is 2 or 4 ? 2u : 28u,
        ("TEXCOORD", 2, 3) => 38,
        ("TEXCOORD", 2, 15) => 14,
        ("TEXCOORD", 3, 1) => 41,
        ("TEXCOORD", 3, 3) => 16,
        ("TEXCOORD", 3, 7) => index is 1 or 2 ? 31u : 6u,
        ("TEXCOORD", 3, 15) => index is 0 or 7 ? 2u : 28u,
        _ => 0
    };
}
