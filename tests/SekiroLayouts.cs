#:property TargetFramework=net10.0-windows
#:property PublishAot=false
#:property AssemblyName=SCSKiller.Tests
#:project ../src/SCSKiller.Core/SCSKiller.Core.csproj

using SCSKiller.Core;
using SCSKiller.Core.FromSoft;
using SCSKiller.Core.Planning;
using static SCSKiller.Core.Planning.PsoDb;

static void Check(bool ok, string why)
{
    if (!ok) throw new Exception(why);
}

var game = new Game("steam:814380", "Sekiro", Store.Steam, ".", "SEKIRO.EXE");
var engine = new EngineInfo(FromSoftReader.Family, "DXBC", null, "D3D11", false, null);
var amd = new VendorCaps("amd-1", true, false, false, PerStageCache: true);
Check(SekiroLayouts.Applies(game, engine, amd), "Sekiro on AMD");
Check(!SekiroLayouts.Applies(game with { ExePath = "DarkSoulsIII.exe" }, engine, amd)
    && !SekiroLayouts.Applies(game, engine with { Family = "Unity" }, amd)
    && !SekiroLayouts.Applies(game, engine with { GraphicsApi = "D3D12" }, amd)
    && !SekiroLayouts.Applies(game, engine, amd with { Profile = "nvidia-1" }), "scope");

var pos = new SigElement("position", 0, 0, 7, 0, 3, 7);
var normal = new SigElement("NORMAL", 0, 1, 15, 0, 1, 0);
var uv = new SigElement("TEXCOORD", 0, 2, 3, 0, 2, 3);
var last = new SigElement("TEXCOORD", 2, 3, 15, 0, 3, 7);
var system = new SigElement("SV_VertexID", 0, 4, 1, 6, 1, 1);
var vs = new ShaderInfo(new string('a', 40), Stage.Vertex, "vs_5_0", 0, new(0, 0, 0, 0), [],
    [pos, normal, uv, last, system], []);
Draws11.Result Project(ShaderInfo shader, params Draw11[] records) =>
    Draws11.Plan(records, h => h == shader.Sha1 ? shader : null, [shader.Sha1, shader.Sha1], SekiroLayouts.Guess);
var result = Project(vs);
Check(result is { Exact: 0, Projected: 2, VssProjected: 1 }, "two distinct guesses");
var layout = new LayoutElem[] { new("NORMAL", 0, 30, 12), new("POSITION", 0, 6, 0),
    new("TEXCOORD", 0, 38, 16), new("TEXCOORD", 2, 28, 20) };
Check(result.Items[0].Layout.SequenceEqual(layout), "unread input still occupies space, system value omitted");
layout[^1] = layout[^1] with { Format = 10 };
Check(result.Items[1].Layout.SequenceEqual(layout), "trailing xyz alternate");
foreach (byte read in new byte[] { 0, 1, 15, SigElement.UnknownReadMask })
    Check(Project(vs with { Inputs = [pos, last with { ReadMask = read }] }).Projected == 1, "alternate too broad");

var split = SekiroLayouts.Guess([pos, normal, pos with { Index = 1 }, uv, normal with { Index = 1 }]).Single();
Check(split.Select(e => (e.Slot, e.Offset)).SequenceEqual(new[] { (0u, 0u), (0u, 12u), (2u, 0u), (1u, 0u), (2u, 12u) }),
    "morph offsets");
var binormal = new SigElement("BINORMAL", 0, 1, 1, 0, 1, 1);
Check(SekiroLayouts.Guess([pos, binormal, uv]).Single() is [_, { Slot: 1, Offset: 0 }, { Slot: 1, Offset: 4 }], "split");
var bones = new SigElement("BLENDINDICES", 0, 3, 15, 0, 1, 15);
var weights = new SigElement("BLENDWEIGHT", 0, 4, 15, 0, 3, 15);
var tangent = normal with { Semantic = "TANGENT" };
var skin = SekiroLayouts.Guess([pos, normal, tangent, bones, weights, uv]).ToArray();
Check(skin is [
    [_, _, _, { Format: 30, Offset: 20 }, { Offset: 24 }, { Offset: 28 }],
    [_, _, _, { Format: 12, Offset: 20 }, { Offset: 28 }, { Offset: 32 }]], "bone widths");
var morph = SekiroLayouts.Guess([pos, pos with { Index = 1 }, tangent, tangent with { Index = 1 },
    tangent with { Index = 2 }, binormal, bones, weights, normal with { Index = 1 }, uv]).ToArray();
Check(morph is [
    [_, _, _, _, { Slot: 1, Offset: 0 }, { Slot: 1, Offset: 4 }, { Slot: 1, Offset: 8 }, { Offset: 12 }, { Slot: 2, Offset: 16 }, { Offset: 16 }],
    [_, _, _, _, _, _, { Format: 12, Offset: 8 }, { Offset: 16 }, { Slot: 2, Offset: 16 }, { Offset: 20 }]], "shared tangent and independent streams");
Check(SekiroLayouts.Guess([pos, tangent with { Index = 2 }, bones, weights]).First()[1].Slot == 0, "ordinary tangent");
Check(SekiroLayouts.Guess([pos, normal, bones, weights]).ToArray() is [
    [_, _, { Format: 30, Offset: 16 }, { Offset: 20 }],
    [_, _, { Format: 30, Offset: 20 }, { Offset: 24 }],
    [_, _, { Format: 12, Offset: 20 }, { Offset: 28 }]], "implicit tangent gap");
Check(SekiroLayouts.Guess([pos, bones with { Mask = 1 }, weights]).Single()[1].Format == 42, "scalar indices");
Check(SekiroLayouts.Guess([pos, bones]).Count() == 1, "no weights");
foreach (var bad in new[] { pos, normal with { Semantic = "UNKNOWN" }, uv with { Index = -1 },
    normal with { CompType = 2 }, pos with { Index = 1, Mask = 5 } })
    Check(Project(vs with { Inputs = [pos, bad] }).Items.Count == 0, "partial or invalid signature");
Check(Project(vs with { Inputs = [system] }).Items.Count == 0, "system only");

var known = result.Items[0] with { Ps = false, Topology = 1 };
Check(Project(vs, known, known) is { Items: [{ Ps: false, Topology: 1 }], Exact: 1, Projected: 0 }, "recorded precedence");
var borrowed = Enumerable.Range(0, 8).Select(n => known with { Vs = Zero,
    Layout = known.Layout.Select(e => e with { Offset = e.Offset + (uint)n * 4 }).ToList() }).ToArray();
var mixed = Project(vs, borrowed);
Check(mixed is { Exact: 0, Projected: Draws11.MaxGuesses, VssProjected: 1 }
    && mixed.Items.Select(d => Draws11.AmdKey(d, vs)).Distinct().Count() == Draws11.MaxGuesses
    && mixed.Items.Take(2).Select(d => Draws11.AmdKey(d, vs)).SequenceEqual(result.Items.Select(d => Draws11.AmdKey(d, vs))), "bounded, deduplicated guesses");
Check(Draws11.Plan([], _ => vs, [vs.Sha1]).Items.Count == 0, "default planner");
Console.WriteLine("PASS scope, packing, skinning, morph streams, alternate, invalid inputs, precedence, deduplication and cap");
