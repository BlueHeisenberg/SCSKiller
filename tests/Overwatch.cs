#:property TargetFramework=net10.0-windows
#:property PublishAot=false
#:property AssemblyName=SCSKiller.Tests
#:project ../src/SCSKiller.Core/SCSKiller.Core.csproj
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SCSKiller.Core;
using SCSKiller.Core.Games;
using SCSKiller.Core.Planning;
using SCSKiller.Core.Tank;

var temp = Directory.CreateTempSubdirectory();
try
{
    var root = temp.FullName;
    string Write(string rel, byte[] bytes)
    {
        var path = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }
    static void Require(bool value, string why)
    {
        if (!value) throw new Exception(why);
    }
    var gameDir = Path.Combine(root, "Battle");
    var exe = Write(@"Battle\_retail_\Overwatch.exe", []);
    Write(@"Battle\Overwatch Launcher.exe", new byte[128]);
    var battle = BattleNetSource.InstalledGame("Overwatch", gameDir, "uninstaller.exe --uid=prometheus")!;
    Require(battle.ExePath == exe, "retail exe selection");
    Require(GameFiles.DetectAntiCheat(battle) == AntiCheat.Other, "Battle.net anti-cheat");
    Require(!StoreLaunch.Supported(battle) && StoreLaunch.Command(battle) == null, "no launcher for recorder sessions");
    var dxbc = new byte[52];
    "DXBC"u8.CopyTo(dxbc);
    dxbc[20] = 1;
    dxbc[24] = 52;
    dxbc[28] = 1;
    dxbc[32] = 36;
    "SHDR"u8.CopyTo(dxbc.AsSpan(36));
    dxbc[40] = 8;
    dxbc[44] = 0x50;
    dxbc[48] = 2;
    using var asset = new MemoryStream();
    asset.Write(Enumerable.Repeat((byte)255, 8).ToArray());
    using (var gzip = new GZipStream(asset, CompressionMode.Compress, true)) gzip.Write(dxbc);
    var blte = new byte[37 + asset.Length];
    "BLTE"u8.CopyTo(blte);
    blte[7] = 36;
    blte[8] = 15;
    blte[11] = 1;
    BinaryPrimitives.WriteInt32BigEndian(blte.AsSpan(12), (int)asset.Length + 1);
    BinaryPrimitives.WriteInt32BigEndian(blte.AsSpan(16), (int)asset.Length);
    blte[36] = (byte)'N';
    asset.ToArray().CopyTo(blte, 37);
    const int offset = 64;
    var archive = new byte[offset + 30 + blte.Length];
    BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(offset + 16), 30 + blte.Length);
    blte.CopyTo(archive, offset + 30);
    var ix = new byte[58];
    ix[0] = 16;
    ix[8] = 7;
    new byte[] { 4, 5, 9, 30 }.CopyTo(ix, 12);
    ix[32] = 18;
    ix[50] = 0x40; // archive 1, file offset 64 in the low 30 bits
    ix[53] = offset;
    BinaryPrimitives.WriteInt32LittleEndian(ix.AsSpan(54), 30 + blte.Length);
    Write(@"Battle\data\casc\data\0000000001.idx", []);
    Write(@"Battle\data\casc\data\0000000002.idx", ix);
    Write(@"Battle\data\casc\data\data.001", archive);
    Write(@"steamapps\appmanifest_2357570.acf", Encoding.UTF8.GetBytes("""
        "AppState" { "appid" "2357570" "name" "Overwatch" "StateFlags" "4" "installdir" "Overwatch" "buildid" "1" }
        """));
    Write(@"steamapps\common\Overwatch\Overwatch.exe", []);
    Write(@"steamapps\common\Overwatch\data\.build.config", "build-product = Prometheus"u8.ToArray());
    Write(@"steamapps\common\Overwatch\data\data.000.000", blte);
    var steam = new SteamSource(root).Discover().Single(g => g.Id == "steam:2357570");
    var reader = new TankReader(root);
    var planner = new Planner();
    var amd = new VendorCaps("amd-1", true, true, false);
    foreach (var game in new[] { battle, steam })
    {
        Write(@"Overwatch\Settings\Settings_v0.ini", "GraphicsAPI = Dx11"u8.ToArray());
        var engine = reader.Detect(game)!;
        Require(engine.Family == "Tank" && planner.Check(game, engine, null, amd).Readiness == Readiness.Ready, "DX11 readiness");
        var index = reader.Index(game, engine, null, default);
        Require(index.Shaders.Count == 1, "DX11 shader count");
        var plan = planner.Build(game, engine, index, null, amd, Path.Combine(root, "plans", game.Store.ToString()), null, default);
        Require(plan.Stats.D3D11Shaders == 1, "planned shader count");
        var work = Path.Combine(root, "work", game.Store.ToString());
        Directory.CreateDirectory(work);
        planner.Materialize(plan, game, engine, reader, null, work, default);
        Require(new FileInfo(Path.Combine(work, "scskiller_gen.db")).Length > 0, "warm input");
        int count = 0;
        reader.ReadShaders(game, engine, index.Shaders.Keys.ToHashSet(), (_, shader) =>
        {
            Require(shader.SequenceEqual(dxbc), "shader readback");
            count++;
        }, default);
        Require(count == 1, "readback count");
        Write(@"Overwatch\Settings\Settings_v0.ini", "GraphicsAPI = Dx12"u8.ToArray());
        Require(planner.Check(game, reader.Detect(game)!, null, amd).Readiness != Readiness.Ready, "DX12 readiness");
    }
    archive[offset + 8] ^= 1;
    Write(@"Battle\data\casc\data\data.001", archive);
    try { reader.Index(battle, reader.Detect(battle)!, null, default); throw new Exception("accepted mismatched CASC entry"); }
    catch (AggregateException e) when (e.Flatten().InnerExceptions.All(x => x is InvalidDataException)) { }
    Console.WriteLine("Passed Overwatch Battle.net and Steam CPU fixtures.");
}
finally { temp.Delete(recursive: true); }
