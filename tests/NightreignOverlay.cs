#:property TargetFramework=net10.0-windows
#:property PublishAot=false
#:property AssemblyName=SCSKiller.Tests
#:project ../src/SCSKiller.Core/SCSKiller.Core.csproj
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using SCSKiller.Core;
using SCSKiller.Core.App;
using SCSKiller.Core.FromSoft;

var temp = Directory.CreateTempSubdirectory();
try
{
    var root = temp.FullName;
    var mod = Path.Combine(root, "sample mod");
    var shader = Directory.CreateDirectory(Path.Combine(mod, "shader")).FullName;
    var bundle = Path.Combine(shader, "shaderbdle.shaderbdlebnd.dcx");
    var dlc = Path.Combine(shader, "shaderbdle_dlc01.shaderbdlebnd.dcx");
    var profile = Path.Combine(root, "test.me3");
    const string text = """
        profileVersion = "v1"
        [[supports]]
        game = "nightreign"
        [[natives]]
        path = 'ignored.dll'
        [[packages]]
        path = 'sample mod' # relative to the profile
        """;
    File.WriteAllText(profile, text);
    var bytes = Bundle(bundle, 1);
    File.WriteAllBytes(Path.Combine(shader, "unrelated.dcx"), []);
    var overlay = NightreignOverlay.Open(profile);
    Require(overlay.Id == NightreignOverlay.Open(mod).Id, "profile resolution");
    var game = new Game(NightreignOverlay.GameId, "Nightreign", Store.Steam, root, Path.Combine(root, "nightreign.exe"));
    var store = new AppStore(root) { ShaderMod = overlay };
    Require(store.GameDir(game.Id) != store.StockGameDir(game.Id), "separate plan directory");
    Require(store.GameDir("steam:1") == store.StockGameDir("steam:1"), "unrelated game");
    var original = new AppStore(root);
    original.SaveGame(game.Id, new GameRecord { ShaderCount = 10 });
    store.SaveGame(game.Id, new GameRecord { ShaderCount = 11 });
    store.SaveScan([]);
    Require(original.LoadGame(game.Id).ShaderCount == 10 && store.LoadGame(game.Id).ShaderCount == 11, "separate persisted counts");
    Require(!File.Exists(Path.Combine(root, "scan.json")), "separate scan cache");
    var reader = new FromSoftReader(root) { Overlay = overlay };
    var stock = new FromSoftReader(root);
    var engine = reader.Detect(game)!;
    var index = reader.Index(game, engine, null, default);
    var hash = Convert.ToHexStringLower(SHA1.HashData(bytes));
    Require(index.Shaders.Keys.SequenceEqual([hash]), "bundle contents");
    var bare = stock.Index(game, engine, null, default);
    Require(bare.Shaders.Count == 0 && bare.ContentHash != index.ContentHash, "stock left alone");
    var fresh = ScsKiller.DefaultReaders(root, overlay);
    int read = 0;
    fresh.ReadShaders(game, engine, new HashSet<string> { hash }, (h, b) =>
    {
        Require(h == hash && b.SequenceEqual(bytes), "fresh reader bytes");
        read++;
    }, default);
    Require(read == 1, "fresh readback");
    var stamp = reader.DetectStamp(game, engine);
    File.SetLastWriteTimeUtc(bundle, File.GetLastWriteTimeUtc(bundle).AddMinutes(1));
    Require(reader.DetectStamp(game, engine) != stamp, "same-size update");
    Reject<IOException>(() => reader.ReadShaders(game, engine, new HashSet<string> { hash }, (_, _) => { }, default));
    Bundle(bundle, 2);
    var updated = reader.Index(game, engine, null, default);
    Require(updated.ContentHash != index.ContentHash && !updated.Shaders.ContainsKey(hash), "replaced content");
    var one = reader.IndexStamp(game);
    Bundle(dlc, 3);
    Require(one != reader.IndexStamp(game) && reader.Index(game, engine, null, default).Shaders.Count == 2, "added bundle");
    File.Delete(dlc);
    Require(one == reader.IndexStamp(game), "removed bundle");
    File.WriteAllText(profile, text + "\n[[packages]]\npath = 'other'");
    Reject<ArgumentException>(() => NightreignOverlay.Open(profile));
    File.WriteAllText(profile, text.Replace("nightreign", "eldenring"));
    Reject<ArgumentException>(() => NightreignOverlay.Open(profile));
    File.WriteAllText(profile, text + "\noptional = true");
    Reject<ArgumentException>(() => NightreignOverlay.Open(profile));
    File.WriteAllText(profile, text.Replace("sample mod", "../elsewhere"));
    Reject<ArgumentException>(() => NightreignOverlay.Open(profile));
    File.WriteAllBytes(bundle, []);
    Reject<InvalidDataException>(() => reader.Index(game, engine, null, default));
    File.Delete(bundle);
    Reject<InvalidDataException>(() => NightreignOverlay.Open(mod));
    Console.WriteLine("Nightreign overlay checks passed.");
}
finally { temp.Delete(true); }

static void Require(bool ok, string what)
{
    if (!ok) throw new Exception(what);
}

static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static byte[] Bundle(string path, byte id)
{
    var shader = new byte[52];
    "DXBC"u8.CopyTo(shader);
    shader[4] = id;
    shader[20] = 1;
    shader[24] = 52;
    shader[28] = 1;
    shader[32] = 36;
    "SHDR"u8.CopyTo(shader.AsSpan(36));
    shader[40] = 8;
    shader[44] = 0x50;
    shader[48] = 2;
    var header = new byte[0x4C];
    "DCX\0"u8.CopyTo(header);
    "DCS\0"u8.CopyTo(header.AsSpan(0x18));
    "DFLT"u8.CopyTo(header.AsSpan(0x28));
    "DCA\0"u8.CopyTo(header.AsSpan(0x44));
    using var data = new MemoryStream();
    using (var z = new ZLibStream(data, CompressionLevel.Optimal, true)) z.Write(shader);
    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0x1C), shader.Length);
    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0x20), (int)data.Length);
    File.WriteAllBytes(path, [.. header, .. data.ToArray()]);
    return shader;
}
