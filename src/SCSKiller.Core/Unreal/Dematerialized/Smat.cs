using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CUE4Parse.Compression;
using SCSKiller.Core.App;

namespace SCSKiller.Core.Unreal.Dematerialized;

/// <summary>The materialization chunk of a shader format (global.utoc, a ShaderCodeLibrary chunk): "SMATCHNK", u32 version
/// 1, u64 table size T, u64 dictionary size D, then the Oodle-compressed canonical table and the group dictionary (zero
/// padded at its front to whole 256 KiB Oodle blocks). A dematerialized library's groups decode with that dictionary in
/// front of them.</summary>
public sealed class Smat
{
    public const ulong Magic = 0x4B4E484354414D53;   // "SMATCHNK"

    /// <summary>Bounds on what a crafted chunk may make us allocate (Fortnite: a 9.9 MB table, groups of a few MB).</summary>
    const int MaxTable = 256 << 20, MaxGroup = 256 << 20;

    public required byte[] Table { get; init; }   // the canonical table, expanded
    public required byte[] Dictionary { get; init; }

    public static bool IsSmat(ReadOnlySpan<byte> chunk) => chunk.Length >= 8 && BinaryPrimitives.ReadUInt64LittleEndian(chunk) == Magic;

    public static Smat Read(byte[] chunk)
    {
        if (!IsSmat(chunk) || chunk.Length < 28) throw new InvalidDataException("not a materialization chunk");
        if (BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(8)) is var v && v != 1) throw new InvalidDataException($"materialization chunk version {v}");
        var t = BinaryPrimitives.ReadUInt64LittleEndian(chunk.AsSpan(12));
        var d = BinaryPrimitives.ReadUInt64LittleEndian(chunk.AsSpan(20));
        var rest = (ulong)chunk.Length - 28;
        if (t < 12 || t > rest || d != rest - t) throw new InvalidDataException("materialization chunk sizes don't add up");
        var table = chunk.AsSpan(28, (int)t);
        var expanded = BinaryPrimitives.ReadUInt64LittleEndian(table);
        var c = BinaryPrimitives.ReadInt32LittleEndian(table[8..]);
        if (c <= 0 || 12L + c != (long)t || expanded > MaxTable) throw new InvalidDataException("canonical table sizes don't add up");
        return new Smat { Table = UnrealReader.Decompress(chunk, 40, c, (int)expanded), Dictionary = chunk[(28 + (int)t)..] };
    }

    /// <summary>A column group's bytes: Oodle with the dictionary directly before the output. Oodle reports the full length
    /// with any dictionary, so only a parse of the result tells a right one.</summary>
    public unsafe byte[] DecodeGroup(ReadOnlySpan<byte> compressed, int size)
    {
        if (size is < 0 or > MaxGroup || (long)Dictionary.Length + size > int.MaxValue) throw new InvalidDataException($"a column group of {size} bytes");
        var buf = new byte[Dictionary.Length + size];
        Dictionary.CopyTo(buf, 0);
        long got;
        fixed (byte* src = compressed)
        fixed (byte* b = buf)
            got = Decoder()(src, compressed.Length, b + Dictionary.Length, size, 1, 0, 0, b, buf.Length, null, null, null, 0, 3);
        if (got != buf.Length) throw new InvalidDataException($"a column group doesn't decode ({compressed.Length} -> {size} bytes)");
        return buf[Dictionary.Length..];
    }

    // OodleLZ_Decompress(comp, compLen, raw, rawLen, fuzzSafe, checkCrc, verbosity, decBufBase, decBufSize, callback,
    // callbackData, decoderMemory, decoderMemorySize, threadPhase): CUE4Parse's wrapper takes no dictionary
    static unsafe delegate* unmanaged<byte*, long, byte*, long, int, int, int, byte*, long, void*, void*, void*, long, int, long> Decoder()
    {
        lock (DecoderLock)
        {
            if (_decoder != null) return _decoder;
            Codecs.Load(zlib: false);
            if (OodleHelper.Instance == null) throw new InvalidDataException(Codecs.NativeOodle ? Codecs.NoOodleDll : Codecs.NoNativeOodle);
            var lib = NativeLibrary.Load(Path.Combine(Codecs.Dir, OodleHelper.OodleFileName));
            return _decoder = (delegate* unmanaged<byte*, long, byte*, long, int, int, int, byte*, long, void*, void*, void*, long, int, long>)NativeLibrary.GetExport(lib, "OodleLZ_Decompress");
        }
    }

    static readonly object DecoderLock = new();

    static unsafe delegate* unmanaged<byte*, long, byte*, long, int, int, int, byte*, long, void*, void*, void*, long, int, long> _decoder;
}
