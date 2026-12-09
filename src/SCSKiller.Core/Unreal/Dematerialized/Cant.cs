using System.Buffers.Binary;
using System.Text;

namespace SCSKiller.Core.Unreal.Dematerialized;

/// <summary>A canonical record: the LLVM record code it stands for, its operands as an LLVM-style bit range (a vbr4 count,
/// then vbr6 operands), a name (types, metadata) and a type index (constants; uint.MaxValue = none). Its position in its
/// bucket is its canonical index.</summary>
public sealed record TableRecord(uint Code, byte[] OperandRange, string? Name = null, uint ConstantType = uint.MaxValue)
{
    public ulong[] Operands(RebuildBudget? budget = null)
    {
        var r = new BitReader(OperandRange);
        var n = r.ReadVbr(4);
        if (n > (ulong)OperandRange.Length * 8) throw new InvalidDataException($"an operand range of {n} operands in {OperandRange.Length} bytes");
        budget?.ChargeOperands(n);
        var ops = new ulong[n];
        for (var i = 0; i < ops.Length; i++) ops[i] = r.ReadVbr(6);
        return ops;
    }
}

/// <summary>Shape: 26 bytes as stored (template offset u32, template length u16, instruction count, external ports, produced
/// values, census u32, successor offset u32, successor count, 8 slot address modes).</summary>
public readonly record struct ClusterShape(uint CodeAt, ushort CodeLength, byte Instructions, byte Ports, byte Produced, uint Census,
    uint NextShapesStart, byte Successors, ulong PortModes);

/// <summary>The canonical table ("CANT", version 1) a dematerialized library's records point into: five buckets, then the
/// cluster section (version 2) with the shapes, templates, successors and the shared container parts by content hash.</summary>
public sealed class Cant
{
    public required List<TableRecord> Types, Constants, Metadata, Functions;
    public required List<string> Symbols;
    public required List<ClusterShape> TileShapes;
    public required byte[] TemplateCode, PartData;
    public required ushort[] SuccessorList;
    public required (ulong Hash, uint Offset, uint Length)[] SharedParts;   // sorted by hash
    internal TemplateInstruction[]?[]? ParsedTemplates;
    internal long ParsedTemplateOperands;

    public static Cant Read(byte[] b)
    {
        var p = new Cursor(b);
        if (p.U32() != 0x544E4143) throw new InvalidDataException("not a canonical table");
        if (p.U32() is var v && v != 1) throw new InvalidDataException($"canonical table version {v}");
        p.Bool();
        var types = p.List(() => new TableRecord(p.U32(), p.Bytes(), Name: p.Str()));
        var constants = p.List(() => new TableRecord(p.U32(), p.Bytes(), ConstantType: p.U32()));
        var metadata = p.List(() => new TableRecord(p.U32(), p.Bytes(), Name: p.Str()));
        var symbols = p.List(() => p.Str() ?? "");
        var functions = p.List(() => new TableRecord(p.U32(), p.Bytes()));
        if (p.U32() is var cv && cv != 2) throw new InvalidDataException($"cluster section version {cv}");
        p.Bool();
        var tileShapes = p.List(() => new ClusterShape(p.U32(), p.U16(), p.U8(), p.U8(), p.U8(), p.U32(), p.U32(), p.U8(), p.U64()));
        var code = p.Bytes();
        var successors = p.List(p.U16).ToArray();
        var sharedParts = p.List(() => (p.U64(), p.U32(), p.U32())).ToArray();
        var partData = p.Bytes();
        if (p.At != b.Length) throw new InvalidDataException($"canonical table ends at {p.At} of {b.Length}");
        for (var i = 1; i < sharedParts.Length; i++)
            if (sharedParts[i].Item1 <= sharedParts[i - 1].Item1) throw new InvalidDataException("shared parts out of hash order");
        foreach (var (_, off, len) in sharedParts)
            if ((ulong)off + len > (ulong)partData.Length) throw new InvalidDataException("a shared part past the part bytes");
        return new Cant
        {
            Types = types, Constants = constants, Metadata = metadata, Symbols = symbols, Functions = functions, TileShapes = tileShapes,
            TemplateCode = code, SuccessorList = successors, SharedParts = sharedParts, PartData = partData,
        };
    }

    /// <summary>The position in <see cref="SharedParts"/> of the shared container part a stored 8-byte value names, or -1.</summary>
    public int PartAt(ulong hash)
    {
        int lo = 0, hi = SharedParts.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var h = SharedParts[mid].Hash;
            if (h == hash) return mid;
            if (h < hash) lo = mid + 1; else hi = mid - 1;
        }
        return -1;
    }

    public byte[] Part(int at) => PartData.AsSpan((int)SharedParts[at].Offset, (int)SharedParts[at].Length).ToArray();

    sealed class Cursor(byte[] b)
    {
        public int At;

        ReadOnlySpan<byte> Take(long n)
        {
            if (n < 0 || At + n > b.Length) throw new InvalidDataException($"canonical table: {n} bytes past its end at {At}");
            var s = b.AsSpan(At, (int)n);
            At += (int)n;
            return s;
        }

        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public bool Bool() => U32() switch { 0 => false, 1 => true, var x => throw new InvalidDataException($"canonical table: bool {x}") };
        public byte[] Bytes() => Take(I32()).ToArray();

        public List<T> List<T>(Func<T> item)
        {
            var n = I32();
            if (n < 0 || n > b.Length - At) throw new InvalidDataException($"canonical table: a list of {n}");
            var l = new List<T>(n);
            for (var i = 0; i < n; i++)
                try { l.Add(item()); }
                catch (InvalidDataException e) when (!e.Message.Contains(" at item ")) { throw new InvalidDataException($"{e.Message} (list of {n} at item {i})", e); }
            return l;
        }

        /// <summary>i32 N, then N bytes of text (no terminator); N = 0 is empty.</summary>
        public string? Str()
        {
            var n = I32();
            if (n < 0) throw new InvalidDataException($"canonical table: a string of length {n}");
            return n == 0 ? null : Encoding.Latin1.GetString(Take(n));
        }
    }
}
