#:property TargetFramework=net10.0-windows
#:property PublishAot=false
#:project ../../src/SCSKiller.Core/SCSKiller.Core.csproj

using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using SCSKiller.Core;
using SCSKiller.Core.App;
using SCSKiller.Core.Unity;

var temp = Directory.CreateTempSubdirectory("scsk-hearthstone-");
try
{
    var install = temp.FullName;
    var game = new Game("battlenet:hs_beta", "Hearthstone", Store.Other, install, Path.Combine(install, "Hearthstone.exe"));
    var neighbor = game with { Id = "battlenet:other" };
    var wrongExe = game with { ExePath = Path.Combine(install, "Other.exe") };
    var data = Directory.CreateDirectory(Path.Combine(install, "Hearthstone_Data"));
    var external = Path.Combine(install, "Data", "Win", "enUS");
    File.WriteAllBytes(game.ExePath, []);
    File.WriteAllBytes(wrongExe.ExePath, []);
    File.WriteAllBytes(Path.Combine(install, "UnityPlayer.dll"), []);
    File.WriteAllBytes(Path.Combine(data.FullName, "globalgamemanagers"), Serialized(UnityFiles.BuildSettingsClass, Bytes(w =>
    {
        w.Write(1);
        w.Write(2); // D3D11
    })));

    var stock = Dxbc(1);
    var first = Dxbc(2);
    var updated = Dxbc(3);
    var second = Dxbc(4);
    var other = Dxbc(5);
    var stockAsset = Path.Combine(data.FullName, "resources.assets");
    File.WriteAllBytes(stockAsset, Serialized(UnityFiles.ComputeShaderClass, stock));
    var outside = Directory.CreateDirectory(Path.Combine(install, "Data", "Mac"));
    WriteBundle(Path.Combine(outside.FullName, "ignored"), other);

    var reader = ScsKiller.DefaultReaders(install);
    var engine = reader.Detect(game);
    Check(engine is { Family: UnityReader.Family, GraphicsApi: "D3D11", Unsupported: null }, "Hearthstone Unity detection failed");
    Check(reader.Detect(neighbor) == engine && reader.Detect(wrongExe) == engine, "Unity detection changed with the game ID or exe name");

    const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
    var indexBuildStamp = typeof(ScsKiller).GetMethod("IndexBuildStamp", privateStatic)!.CreateDelegate<Func<Game, string>>();
    var indexIsInstalled = typeof(ScsKiller).GetMethod("IndexIsInstalled", privateStatic)!.CreateDelegate<Func<Game, GameRecord, bool>>();
    var indexed = typeof(ScsKiller).GetMethod("Indexed", privateStatic)!.CreateDelegate<Func<Game, GameRecord, bool>>();

    var stockIndex = Index(game, stock);
    var stamps = Stamps(game);
    var legacy = new GameRecord { IndexContentHash = stockIndex.ContentHash, IndexExeStamp = indexBuildStamp(neighbor) };
    Check(!indexIsInstalled(game, legacy) && !indexed(game, legacy), "The exe-only Hearthstone index was accepted");
    Check(indexIsInstalled(neighbor, legacy) && indexed(neighbor, legacy), "The neighboring Unity index was rejected");
    var neighborStamps = Stamps(neighbor);
    var wrongExeStamps = Stamps(wrongExe);

    Directory.CreateDirectory(external);
    var bundle = Path.Combine(external, "a41d"); // no extension or shader marker
    var extraBundle = Path.Combine(external, "be35");
    WriteBundle(bundle, first);
    var expanded = Changed(stamps, stockIndex, stock, first);
    Check(expanded.Maps.Any(m => m.Library == @"Data\Win\enUS\a41d|CAB-test"), "External map lost its bundle or node path");
    Check(Stamps(neighbor) == neighborStamps && Stamps(wrongExe) == wrongExeStamps, "An unrelated Unity install's stamps changed");
    var scopedStamps = Stamps(game);
    WriteBundle(Path.Combine(outside.FullName, "ignored-too"), other);
    WriteBundle(Path.Combine(external, "ignored.resS"), other);
    Check(Stamps(game) == scopedStamps, "An out-of-scope file changed the Hearthstone stamps");
    Index(game, stock, first);
    var neighborIndex = Index(neighbor, stock);
    Check(neighborIndex.Maps.Single().Library == "resources.assets", "Ordinary Unity map paths changed");
    Index(wrongExe, stock);

    // A fresh process has no location table from Index, so it must discover the external bundle during readback.
    CheckReadback(ScsKiller.DefaultReaders(install), game, stock, first);

    var before = Stamps(game);
    var regrouped = Path.Combine(external, "ff02");
    WriteBundle(regrouped, [.. stock, .. first]);
    var regroupedIndex = Changed(before, expanded, stock, first);
    Check(regroupedIndex.Maps.Count == expanded.Maps.Count + 1, "A bundle that regrouped known shaders did not add a map");
    File.Delete(regrouped);
    Check(Stamps(game) == before, "Removing the regrouped bundle did not restore the prior stamps");

    var oldTime = File.GetLastWriteTimeUtc(bundle);
    var oldLength = new FileInfo(bundle).Length;
    WriteBundle(bundle, updated);
    File.SetLastWriteTimeUtc(bundle, oldTime.AddSeconds(2));
    Check(new FileInfo(bundle).Length == oldLength, "The replacement must exercise a same-size update");
    var afterUpdate = Changed(before, expanded, stock, updated);
    before = Stamps(game);
    WriteBundle(extraBundle, second);
    var afterAdd = Changed(before, afterUpdate, stock, updated, second);
    before = Stamps(game);
    File.Delete(bundle);
    var afterRemove = Changed(before, afterAdd, stock, second);
    before = Stamps(game);
    File.Delete(extraBundle);
    Check(Changed(before, afterRemove, stock).ContentHash == stockIndex.ContentHash, "Removing the last bundle did not restore stock content");
    Check(Stamps(game) == stamps, "An empty external folder changed the original stamps");

    var stockBundle = Path.Combine(data.FullName, "stock-bundle");
    WriteBundle(stockBundle, other);
    Changed(stamps, stockIndex, stock, other);
    Check(Stamps(neighbor) == neighborStamps, "Ordinary Unity began stamping its bundle files");
    Index(neighbor, stock, other);
    Console.WriteLine("Hearthstone Unity scan roots, bundle invalidation, persisted index checks, and exact readback passed.");

    (string Detect, string DetectUnknown, string Index, string Build) Stamps(Game g) =>
        (reader.DetectStamp(g, engine), reader.DetectStamp(g, null), reader.IndexStamp(g, engine), indexBuildStamp(g));

    ShaderIndex Changed((string Detect, string DetectUnknown, string Index, string Build) previous, ShaderIndex oldIndex, params byte[][] wanted)
    {
        var current = Stamps(game);
        Check(current.Detect != previous.Detect && current.DetectUnknown != previous.DetectUnknown
            && current.Index != previous.Index && current.Build != previous.Build, "A bundle change did not invalidate every stamp");
        var record = new GameRecord { IndexContentHash = oldIndex.ContentHash, IndexExeStamp = previous.Build };
        Check(!indexIsInstalled(game, record) && !indexed(game, record), "The old index still matched a changed install");
        var index = Index(game, wanted);
        Check(index.ContentHash != oldIndex.ContentHash, "A changed bundle kept the prior content hash");
        record.IndexContentHash = index.ContentHash;
        record.IndexExeStamp = current.Build;
        Check(indexIsInstalled(game, record) && indexed(game, record), "The rebuilt index did not match the install");
        Check(Stamps(game) == current, "A stable install produced different stamps");
        return index;
    }

    ShaderIndex Index(Game g, params byte[][] wanted)
    {
        var index = reader.Index(g, engine!, null, CancellationToken.None);
        Check(index.Shaders.Keys.ToHashSet().SetEquals(wanted.Select(Hash)), $"Unexpected shaders for {g.Id}");
        CheckReadback(reader, g, wanted);
        return index;
    }

    void CheckReadback(IEngineReader r, Game g, params byte[][] wanted)
    {
        var expected = wanted.ToDictionary(Hash);
        r.ReadShaders(g, engine!, expected.Keys.ToHashSet(), (sha, bytes) =>
            Check(expected.Remove(sha, out var original) && bytes.AsSpan().SequenceEqual(original), "Wrong bytes or duplicate shader"), CancellationToken.None);
        Check(expected.Count == 0, "A shader did not read back");
    }
}
finally { temp.Delete(recursive: true); }

static byte[] Dxbc(byte marker) => Bytes(w =>
{
    w.Write("DXBC"u8);
    w.Write(marker);
    w.Write(new byte[15]); // 16-byte checksum (unused by the reader)
    w.Write(1);
    w.Write(52); // container length
    w.Write(1); // one part
    w.Write(36); // part offset
    w.Write("SHEX"u8);
    w.Write(8); // two program tokens
    w.Write(0x00050050); // cs_5_0
    w.Write(2); // length in tokens
});

static byte[] Serialized(int cls, byte[] payload)
{
    var metadata = Bytes(w =>
    {
        w.Write("6000.3.25f1\0"u8);
        w.Write(19); // Windows player
        w.Write(false); // no type trees
        w.Write(1); // one serialized type
        w.Write(cls);
        w.Write(false); // type not stripped
        w.Write((short)-1); // no script index
        w.Write(new byte[16]); // type hash
        w.Write(1); // one object
        while (w.BaseStream.Position % 4 != 0) w.Write((byte)0);
        w.Write(1L); // object path id
        w.Write(0L); // start in the data section
        w.Write(payload.Length);
        w.Write(0); // type index
    });
    var offset = 48 + metadata.Length;
    return Bytes(w =>
    {
        w.Write(new byte[8]); // legacy size fields
        Big32(w, 22); // serialized format
        w.Write(new byte[8]); // legacy offset and little-endian metadata flag
        Big32(w, metadata.Length);
        Big64(w, offset + payload.Length);
        Big64(w, offset);
        w.Write(0L);
        w.Write(metadata);
        w.Write(payload);
    });
}

static void WriteBundle(string path, byte[] dxbc)
{
    var node = Serialized(UnityFiles.ComputeShaderClass, dxbc);
    var table = Bytes(w =>
    {
        w.Write(new byte[16]); // bundle hash
        Big32(w, 1); // one data block
        Big32(w, node.Length);
        Big32(w, node.Length);
        w.Write((ushort)0); // uncompressed data
        Big32(w, 1); // one node
        Big64(w, 0); // node offset
        Big64(w, node.Length);
        Big32(w, 4); // serialized data
        w.Write("CAB-test\0"u8);
    });
    File.WriteAllBytes(path, Bytes(w =>
    {
        w.Write("UnityFS\0"u8);
        Big32(w, 6); // no header alignment
        w.Write("6000.3.25f1\0"u8);
        w.Write("6000.3.25f1\0"u8);
        Big64(w, w.BaseStream.Position + 20 + table.Length + node.Length);
        Big32(w, table.Length);
        Big32(w, table.Length);
        Big32(w, 0x40); // combined, uncompressed block/node table
        w.Write(table);
        w.Write(node);
    }));
}

static byte[] Bytes(Action<BinaryWriter> write)
{
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    write(writer);
    return stream.ToArray();
}

static void Big32(BinaryWriter w, int n) => w.Write(BinaryPrimitives.ReverseEndianness(n));
static void Big64(BinaryWriter w, long n) => w.Write(BinaryPrimitives.ReverseEndianness(n));
static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));
static void Check(bool condition, string reason) { if (!condition) throw new InvalidOperationException(reason); }
