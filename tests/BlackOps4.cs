#:property TargetFramework=net10.0-windows
#:property PublishAot=false
#:property AssemblyName=SCSKiller.Tests
#:project ../src/SCSKiller.Core/SCSKiller.Core.csproj
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Security.Cryptography;
using SCSKiller.Core;
using SCSKiller.Core.App;
using SCSKiller.Core.Games;
using SCSKiller.Core.Planning;
using SCSKiller.Core.Treyarch;

var temp = Directory.CreateTempSubdirectory();
try
{
    var root = temp.FullName;
    var data = Path.Combine(root, "Data", "data");
    Directory.CreateDirectory(data);
    var executable = Path.Combine(root, "BlackOps4.exe");
    File.WriteAllBytes(executable, []);
    File.WriteAllBytes(Path.Combine(root, "Black Ops 4 Launcher.exe"), new byte[128]);
    var game = BattleNetSource.InstalledGame("Black Ops 4", root, "uninstaller.exe --uid=viper")!;
    Require(game.Id == "battlenet:viper" && game.ExePath == executable, "Battle.net should select the game executable");
    Require(GameFiles.DetectAntiCheat(game) == AntiCheat.Other && !StoreLaunch.Supported(game), "Battle.net's recorder policy should apply");

    var shader = new byte[52];
    "DXBC"u8.CopyTo(shader);
    shader[20] = 1;
    shader[24] = 52;
    shader[28] = 1;
    shader[32] = 36;
    "SHDR"u8.CopyTo(shader.AsSpan(36));
    shader[40] = 8;
    shader[44] = 0x50;
    shader[48] = 2;

    // Put the DXBC FourCC across both a FastFile block boundary and the carver's initial read.
    var firstBlock = new byte[(256 << 10) - 2];
    var tail = new byte[shader.Length + 1];
    shader.CopyTo(tail, 0);
    var baseFile = FastFileAsset("base", 0, [firstBlock, tail[..1], tail[1..]]);
    var updated = (byte[])shader.Clone();
    updated[4] = 1;
    var delta = DeltaAsset(baseFile, updated, firstBlock.Length);
    var fallback = (byte[])shader.Clone();
    fallback[4] = 2;
    var fallbackBase = FastFileAsset("fallback", 0, [fallback]);
    var corruptDelta = DeltaAsset(fallbackBase, updated, 0, corrupt: true);
    var absentBase = FastFileAsset("absent", 0, [shader]);
    var missingBaseDelta = DeltaAsset(absentBase, updated, 0);
    var damaged = FastFileAsset("damaged", 0, [shader]);
    damaged[FastFile.HeaderSize + 12] ^= 1;

    // Place deltas before their bases to exercise lookup independent of archive order.
    byte[][] entries = [delta, corruptDelta, missingBaseDelta, baseFile, fallbackBase, damaged];
    using var archive = new MemoryStream();
    archive.Write(new byte[64]);
    var table = new byte[40 + entries.Length * 18];
    table[0] = 16;
    table[8] = 7;
    new byte[] { 4, 5, 9, 30 }.CopyTo(table, 12);
    Write32(table, 32, entries.Length * 18);
    int entry = 40;
    foreach (var file in entries)
    {
        var blte = Blte(file);
        var envelope = new byte[30];
        int length = envelope.Length + blte.Length;
        Write32(envelope, 16, length);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(entry + 10), (uint)archive.Position + (1u << 30));
        Write32(table, entry + 14, length);
        archive.Write(envelope);
        archive.Write(blte);
        entry += 18;
    }
    var archivePath = Path.Combine(data, "data.001");
    File.WriteAllBytes(archivePath, archive.ToArray());
    File.WriteAllBytes(Path.Combine(data, "0000000001.idx"), []);
    var indexPath = Path.Combine(data, "0000000002.idx");
    File.WriteAllBytes(indexPath, table);

    var reader = ScsKiller.DefaultReaders(root);
    var engine = reader.Detect(game)!;
    Require(engine.Family == BlackOps4Reader.Family && engine.GraphicsApi == "D3D11", "the normal reader should recognize the install");
    var index = reader.Index(game, engine, null, default);
    var expected = new[] { updated, fallback }.ToDictionary(bytes => Convert.ToHexStringLower(SHA1.HashData(bytes)));
    Require(index.Shaders.Keys.ToHashSet().SetEquals(expected.Keys) && index.Maps.Count == 2,
        "the delta should replace the base shader, and the corrupt delta should leave its base readable");
    Require(index.Unread?.Count == 3 && index.Unread.Any(lib => lib.Why == "binary delta base not found")
        && index.Unread.Any(lib => lib.Why.Contains("xxHash32", StringComparison.Ordinal))
        && index.Unread.Any(lib => lib.Why.Contains("block position", StringComparison.Ordinal)),
        "the corrupt delta, missing base, and damaged base should be reported");

    var planner = new Planner();
    var amd = new VendorCaps("amd-1", true, true, false);
    var plan = planner.Build(game, engine, index, null, amd, Path.Combine(root, "plan"), null, default);
    Require(plan.Stats.D3D11Shaders == 2 && plan.Stats.UnreadLibraries == 3, "the AMD plan should reflect the effective shaders and unread files");
    var reopenedReader = ScsKiller.DefaultReaders(root);
    int read = 0;
    reopenedReader.ReadShaders(game, engine, index.Shaders.Keys.ToHashSet(), (hash, bytes) =>
    {
        Require(bytes.AsSpan().SequenceEqual(expected[hash]), "readback should reproduce the exact DXBC bytes");
        read++;
    }, default);
    Require(read == 2, "a new reader instance should recover the shaders");
    var stamp = reader.IndexStamp(game);
    File.SetLastWriteTimeUtc(archivePath, File.GetLastWriteTimeUtc(archivePath).AddMinutes(1));
    Require(reader.IndexStamp(game) != stamp, "a same-size archive update should invalidate the index");
    stamp = reader.IndexStamp(game);
    File.Move(indexPath, Path.Combine(data, "0000000003.idx"));
    Require(reader.IndexStamp(game) != stamp, "changing the active CASC generation should invalidate the index");

    var before = Directory.EnumerateFiles(Path.GetTempPath(), "scskiller-bo4-*.tmp").ToHashSet();
    using var stop = new CancellationTokenSource();
    using var interruptedBase = new InterruptedBase(stop);
    using var deltaStream = new MemoryStream(delta);
    var deltaHeader = FastFile.Describe(delta)!.Value;
    try
    {
        using var interrupted = new FastFileDelta(interruptedBase, deltaStream, deltaHeader,
            FastFileDelta.HeaderHash(baseFile), stop.Token);
        throw new InvalidOperationException("cancelled base staging completed");
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    Require(before.SetEquals(Directory.EnumerateFiles(Path.GetTempPath(), "scskiller-bo4-*.tmp")),
        "cancelled base staging should close and delete its scratch file");
    Console.WriteLine("Passed Black Ops 4 D3D11 reader, readback, and planning fixtures.");
}
finally { temp.Delete(recursive: true); }

static void Require(bool value, string reason)
{
    if (!value) throw new InvalidOperationException(reason);
}

static void Write32(Span<byte> data, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(data[offset..], value);

static byte[] FastFileAsset(string name, byte codec, byte[][] blocks)
{
    var header = new byte[FastFile.HeaderSize];
    "TAff0000"u8.CopyTo(header);
    Write32(header, 8, 0x27F);
    header[13] = codec;
    Write32(header, 0x490, blocks.Sum(block => block.Length));
    System.Text.Encoding.ASCII.GetBytes(name).CopyTo(header, 0x6F0);
    using var file = new MemoryStream();
    file.Write(header);
    foreach (var block in blocks)
    {
        var framing = new byte[16];
        Write32(framing, 0, block.Length);
        Write32(framing, 4, block.Length);
        Write32(framing, 8, block.Length);
        Write32(framing, 12, (int)file.Position);
        file.Write(framing);
        file.Write(block);
    }
    return file.ToArray();
}

static byte[] DeltaAsset(byte[] basis, byte[] target, int copyOffset, bool corrupt = false)
{
    var header = new byte[FastFileDelta.HeaderSize];
    basis.AsSpan(0, FastFile.HeaderSize).CopyTo(header);
    basis.AsSpan(0, FastFile.HeaderSize).CopyTo(header.AsSpan(FastFile.HeaderSize));
    header[13] = 6;
    Write32(header, 0x490, target.Length);
    Write32(header, FastFile.HeaderSize * 2, header.Length);
    BinaryPrimitives.WriteSingleLittleEndian(header.AsSpan(FastFile.HeaderSize * 2 + 8), 1);
    int baseLength = BinaryPrimitives.ReadInt32LittleEndian(basis.AsSpan(0x490));

    using var patch = new MemoryStream();
    patch.Write(header);
    using (var delta = new ZLibStream(patch, CompressionLevel.Fastest, leaveOpen: true))
    {
        delta.Write([0xD6, 0xC3, 0xC4, 0, 0]);
        // Copy "DX" from the original and put the rest of the new shader in a second window.
        DeltaWindow(delta, target.AsSpan(0, 2), baseLength, copyOffset, copy: true);
        DeltaWindow(delta, target.AsSpan(2), baseLength, 0, copy: false, corrupt);
    }
    return patch.ToArray();
}

static void DeltaWindow(Stream delta, ReadOnlySpan<byte> bytes, int sourceLength, int offset, bool copy, bool corrupt = false)
{
    using var instructions = new MemoryStream();
    instructions.WriteByte(copy ? (byte)19 : (byte)1);
    Number(instructions, bytes.Length);
    using var address = new MemoryStream();
    if (copy) Number(address, offset);
    using var block = new MemoryStream();
    Number(block, bytes.Length);
    block.WriteByte(0);
    Number(block, copy ? 0 : bytes.Length);
    Number(block, (int)instructions.Length);
    Number(block, (int)address.Length);
    if (!copy) block.Write(bytes);
    instructions.WriteTo(block);
    address.WriteTo(block);

    delta.WriteByte(copy ? (byte)9 : (byte)8);
    if (copy)
    {
        Number(delta, sourceLength);
        Number(delta, 0);
    }
    Number(delta, (int)block.Length);
    block.WriteTo(delta);
    Span<byte> checksum = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(checksum, XxHash32.HashToUInt32(bytes) ^ (corrupt ? 1u : 0u));
    delta.Write(checksum);
}

static void Number(Stream stream, int n)
{
    if (n > 127) NumberPrefix(stream, n >> 7);
    stream.WriteByte((byte)(n & 127));

    static void NumberPrefix(Stream stream, int n)
    {
        if (n > 127) NumberPrefix(stream, n >> 7);
        stream.WriteByte((byte)((n & 127) | 128));
    }
}

static byte[] Blte(byte[] file)
{
    const int head = 60, split = 1024; // split the FastFile header across BLTE chunks
    int first = Math.Min(split, file.Length), second = file.Length - first;
    var result = new byte[head + file.Length + 2];
    "BLTE"u8.CopyTo(result);
    result[7] = head;
    result[8] = 15;
    result[11] = 2;
    BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(12), first + 1);
    BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(16), first);
    BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(36), second + 1);
    BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(40), second);
    result[head] = result[head + first + 1] = (byte)'N';
    file.AsSpan(0, first).CopyTo(result.AsSpan(head + 1));
    file.AsSpan(first).CopyTo(result.AsSpan(head + first + 2));
    return result;
}

sealed class InterruptedBase(CancellationTokenSource stop) : MemoryStream
{
    public override long Length => 129L << 20;
    public override int Read(Span<byte> buffer)
    {
        buffer.Clear();
        stop.Cancel();
        return buffer.Length;
    }
}
