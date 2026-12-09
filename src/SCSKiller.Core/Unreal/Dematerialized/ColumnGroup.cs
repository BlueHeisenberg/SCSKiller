using System.Buffers.Binary;

namespace SCSKiller.Core.Unreal.Dematerialized;

/// <summary>A block of a dematerialized module: its elements in order, each a child <see cref="ColumnBlock"/>, a
/// <see cref="ColumnRecord"/> or a <see cref="ClusterBlob"/>. A block-info block has no elements, only the ids it holds
/// info for.</summary>
public sealed record ColumnBlock(uint Id, int AbbrevWidth, List<object> Elements, List<uint>? InfoIds = null);

public sealed record ColumnRecord(uint Code, ulong[] Ops);

/// <summary>A function block's record 60: a cluster of instructions, its streams as stored.</summary>
public sealed record ClusterBlob(ulong Items, byte[] ShapeCodes, byte[] ArgCodes, byte[] WideArgs, bool[] Tiled, bool[] Masked)
{
    /// <summary>The record's blob: Items, ShapeCodes, ArgCodes and WideArgs lengths as vbr6 (each pair 32-bit aligned as
    /// written), the Tiled and Masked bitmaps (bit i = item i, least significant first), then the three streams, zero
    /// padded to 8 bytes.</summary>
    public byte[] Bytes()
    {
        var w = new BitWriter();
        w.WriteVbr(Items, 6);
        w.Align32();
        w.WriteVbr((ulong)ShapeCodes.Length, 6);
        w.WriteVbr((ulong)ArgCodes.Length, 6);
        w.WriteVbr((ulong)WideArgs.Length, 6);
        w.Align32();
        var head = w.ToArray();
        var map = (int)((Items + 7) / 8);
        var size = (head.Length + 2L * map + ShapeCodes.Length + ArgCodes.Length + WideArgs.Length + 7) & ~7L;
        if (size > int.MaxValue / 2) throw new InvalidDataException($"a cluster blob of {size} bytes");
        var b = new byte[size];
        head.CopyTo(b, 0);
        for (var i = 0; i < Tiled.Length; i++)
        {
            if (Tiled[i]) b[head.Length + i / 8] |= (byte)(1 << (i & 7));
            if (Masked[i]) b[head.Length + map + i / 8] |= (byte)(1 << (i & 7));
        }
        var at = head.Length + 2 * map;
        foreach (var s in new[] { ShapeCodes, ArgCodes, WideArgs }) { s.CopyTo(b, at); at += s.Length; }
        return b;
    }
}

/// <summary>A section of the DXBC container: DXIL's is rebuilt from the module (Bytes null), the others are stored (or a
/// shared part the canonical table holds, named by its 8-byte hash).</summary>
public sealed record ColumnSection(uint FourCC, byte[]? Bytes, bool Shared = false);

public sealed record ColumnShader(byte[] Prefix, byte[] Suffix, byte[] Checksum, ulong Reserved, List<ColumnSection> Sections,
    ushort ProgramVersion, ushort ProgramType, uint DxilVersion, ulong BitcodeOffset, ColumnBlock Module);

/// <summary>A group rebuild's limits, charged before each allocation: the rebuilt bytes (wrapper, container head, every
/// section), and the operands pulled from the canonical table or expanded from cluster templates (a crafted group can
/// name one large entry any number of times).</summary>
public sealed class RebuildBudget(long bytes, long operands)
{
    /// <summary>About 18 times the most any real group was measured to pull (917,119); bounds the module, and so the bitstream.</summary>
    public const long DefaultOperands = 1L << 24;

    public long Bytes { get; private set; }
    public long Operands { get; private set; }

    public void ChargeBytes(ulong n) => Bytes = Charge(Bytes, n, bytes, "bytes");

    public void ChargeOperands(ulong n) => Operands = Charge(Operands, n, operands, "operands");

    static long Charge(long used, ulong n, long limit, string what) =>
        n <= (ulong)(limit - used) ? used + (long)n : throw new InvalidDataException($"a shader group past its rebuild budget of {limit} {what}");
}

/// <summary>A dematerialized shader group ("SCOL", version 3): a directory of columns keyed by kind, LLVM block, record
/// code and operand slot, each column holding its values for every shader of the group one shader after another.</summary>
public sealed class ColumnGroup
{
    public enum Kind : byte
    {
        ShaderWrapper, ContainerHeader, SectionBytes, ProgramHeader, BlockLayout, ClusterSizes, TiledItems, MaskedItems, ShapeCodes,
        ArgCodes, WideArgs, RecordCodes, OperandCounts, ModuleOperands, TypeOperands, ConstantOperands, MetadataOperands,
        FunctionOperands, OtherOperands, OperandTail,
    }

    const uint ClusterCode = 60, BlockInfo = 0, ModuleBlock = 8, ConstantsBlock = 11, FunctionBlock = 12, MetadataBlock = 15, AttachmentBlock = 16,
        TypeBlock = 17;

    readonly Dictionary<ulong, Column> _columns = [];
    readonly Cant? _cant;
    readonly RebuildBudget? _budget;
    int _next;   // the next shader's ordinal

    public int ShaderCount { get; }
    public IReadOnlyCollection<ulong> Keys => _columns.Keys;

    public ColumnGroup(byte[] g, Cant? cant = null, RebuildBudget? budget = null)
    {
        _cant = cant;
        _budget = budget;
        if (g.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(g) != 0x4C4F4353) throw new InvalidDataException("not a column group");
        if (BinaryPrimitives.ReadUInt32LittleEndian(g.AsSpan(4)) is var v && v != 3) throw new InvalidDataException($"column group version {v}");
        var head = new Column(g, 8, g.Length);
        var shaders = head.Varint();
        if (shaders > (ulong)g.Length) throw new InvalidDataException($"{shaders} shaders");
        ShaderCount = (int)shaders;
        var k = head.Varint();
        if (k > (ulong)(g.Length - head.At) / 2) throw new InvalidDataException($"{k} columns");   // an entry takes 2 bytes at least
        var dir = new (ulong Key, ulong Length)[k];
        ulong key = 0;
        for (var i = 0UL; i < k; i++)
        {
            var delta = head.Varint();
            if (i > 0 && delta == 0 || key + delta < key) throw new InvalidDataException("column keys out of order");
            key += delta;
            dir[i] = (key, head.Varint());
        }
        long at = head.At;
        foreach (var (ck, len) in dir)
        {
            if (len > (ulong)(g.Length - at)) throw new InvalidDataException("a column past the group");
            _columns[ck] = new Column(g, (int)at, (int)(at + (long)len));
            at += (long)len;
        }
        if (at != g.Length) throw new InvalidDataException($"columns end at {at} of {g.Length}");
    }

    public static ulong Key(Kind kind, uint block = 0, uint record = 0, int slot = 0) =>
        (ulong)kind << 56 | (ulong)(block & 0xff) << 48 | (ulong)record << 16 | (uint)slot;

    /// <summary>The column family holding a block's record operands.</summary>
    static Kind OperandColumns(uint blockId)
    {
        if (blockId == FunctionBlock) return Kind.FunctionOperands;
        if (blockId == ConstantsBlock) return Kind.ConstantOperands;
        if (blockId is MetadataBlock or AttachmentBlock) return Kind.MetadataOperands;
        if (blockId == TypeBlock) return Kind.TypeOperands;
        return blockId == ModuleBlock ? Kind.ModuleOperands : Kind.OtherOperands;
    }

    /// <summary>Every column read to its end: what a whole group's read must leave.</summary>
    public bool AllConsumed => _columns.Values.All(c => c.At == c.End);

    Column Col(ulong key) => _columns.TryGetValue(key, out var c) ? c : throw new InvalidDataException($"column kind {key >> 56} missing");

    /// <summary>The next shader, in ordinal order (columns are only read forward).</summary>
    public ColumnShader Next()
    {
        if (_next >= ShaderCount) throw new InvalidOperationException("past the group's last shader");
        _next++;
        foreach (var c in _columns) if ((Kind)(c.Key >> 56) is >= Kind.ModuleOperands and <= Kind.OtherOperands) c.Value.Running = 0;
        var con = Col(Key(Kind.ContainerHeader));
        var wrap = Col(Key(Kind.ShaderWrapper));
        var prefixLength = con.Varint();
        _budget?.ChargeBytes(prefixLength);
        var prefix = wrap.Take(prefixLength);
        var suffixLength = con.Varint();
        _budget?.ChargeBytes(suffixLength);
        var suffix = wrap.Take(suffixLength);
        var checksum = con.Take(16UL);
        var reserved = con.Varint();
        var n = con.Varint();
        if (n > (ulong)(con.End - con.At)) throw new InvalidDataException($"{n} container sections");
        _budget?.ChargeBytes(4 + 32 + 12 * n);   // the cached code's length prefix, the container head, an offset and a header per section
        var sections = new List<ColumnSection>();
        for (var i = 0UL; i < n; i++)
        {
            var fourcc = BinaryPrimitives.ReadUInt32LittleEndian(con.Take(4UL));
            if (fourcc == 0x4C495844) { sections.Add(new(fourcc, null)); continue; }   // "DXIL"
            var bytes = Col(Key(Kind.SectionBytes, 0, fourcc)).Take(con.Varint());
            var at = bytes.Length == 8 && _cant != null ? _cant.PartAt(BinaryPrimitives.ReadUInt64LittleEndian(bytes)) : -1;
            _budget?.ChargeBytes(at >= 0 ? _cant!.SharedParts[at].Length : (ulong)bytes.Length);
            sections.Add(at >= 0 ? new(fourcc, _cant!.Part(at), true) : new(fourcc, bytes));
        }
        var mh = Col(Key(Kind.ProgramHeader));
        var version = BinaryPrimitives.ReadUInt16LittleEndian(mh.Take(2UL));
        var type = BinaryPrimitives.ReadUInt16LittleEndian(mh.Take(2UL));
        var dxil = BinaryPrimitives.ReadUInt32LittleEndian(mh.Take(4UL));
        var offset = mh.Varint();
        return new ColumnShader(prefix, suffix, checksum, reserved, sections, version, type, dxil, offset, Block(ModuleBlock, 0));
    }

    ColumnBlock Block(uint id, int depth)
    {
        if (depth > 64) throw new InvalidDataException("blocks nested past 64");
        var lengths = Col(Key(Kind.BlockLayout, id));
        var h = lengths.Varint();
        var (count, width) = (h >> 3, (int)(h & 7));
        var m = lengths.Varint();
        if (m > (ulong)(lengths.End - lengths.At)) throw new InvalidDataException($"{m} child blocks");
        if (id == BlockInfo)
        {
            var ids = new List<uint>();
            for (var i = 0UL; i < m; i++)
            {
                if (lengths.Varint() != 0) throw new InvalidDataException("a block-info entry with a run");
                ids.Add(U32(lengths.Varint()));
            }
            return new ColumnBlock(id, width, [], ids);
        }
        var children = new List<(ulong At, uint Id)>();
        ulong pos = 0;
        for (var i = 0UL; i < m; i++)
        {
            var run = lengths.Varint();
            if (pos >= count || run >= count - pos) throw new InvalidDataException("a child block past the block's elements");
            pos += run;
            children.Add((pos, U32(lengths.Varint())));
            pos++;
        }
        if (count > (ulong)int.MaxValue) throw new InvalidDataException($"{count} elements");
        var elements = new List<object>((int)Math.Min(count, 1 << 16));
        var ci = 0;
        var ids2 = Col(Key(Kind.RecordCodes, id));
        for (var e = 0UL; e < count; e++)
        {
            if (ci < children.Count && children[ci].At == e) { elements.Add(Block(children[ci++].Id, depth + 1)); continue; }
            var code = U32(ids2.Varint());
            if (id == FunctionBlock && code == ClusterCode) { elements.Add(Cluster()); continue; }
            var n = Col(Key(Kind.OperandCounts, id, code)).Varint();
            var arr = n > 8 ? Col(Key(Kind.OperandTail, id, code)) : null;
            if (arr != null && n - 8 > (ulong)(arr.End - arr.At)) throw new InvalidDataException($"a record of {n} operands past its column");   // a varint takes a byte at least
            var ops = new ulong[n];
            var kind = OperandColumns(id);
            for (var s = 0; s < (int)Math.Min(n, 8UL); s++)
            {
                var c = Col(Key(kind, id, code, s));
                c.Running += Unzig(c.Varint());
                ops[s] = c.Running;
            }
            for (var s = 8; s < ops.Length; s++) ops[s] = arr!.Varint();
            elements.Add(new ColumnRecord(code, ops));
        }
        return new ColumnBlock(id, width, elements);
    }

    ClusterBlob Cluster()
    {
        var head = Col(Key(Kind.ClusterSizes));
        var (items, sb, ab, wb) = (head.Varint(), head.Varint(), head.Varint(), head.Varint());
        if (items > MaxClusterItems) throw new InvalidDataException($"a cluster of {items} items");
        _budget?.ChargeOperands(2 * items);   // the two item bitmaps
        // each stream is its own column, so the order they're taken in doesn't change what is read
        var masked = Runs(Col(Key(Kind.MaskedItems)), items);
        var tiled = Runs(Col(Key(Kind.TiledItems)), items);
        var wide = Col(Key(Kind.WideArgs)).Take(wb);
        var args = Col(Key(Kind.ArgCodes)).Take(ab);
        var shapeCodes = Col(Key(Kind.ShapeCodes)).Take(sb);
        return new ClusterBlob(items, shapeCodes, args, wide, tiled, masked);
    }

    /// <summary>Alternating runs of 0 and 1 bits, starting with 0, until <paramref name="items"/> bits.</summary>
    static bool[] Runs(Column c, ulong items)
    {
        if (items > int.MaxValue) throw new InvalidDataException($"{items} cluster items");
        var bits = new bool[items];
        ulong at = 0;
        for (var one = false; at < items; one = !one)
        {
            var run = c.Varint();
            if (run > items - at) throw new InvalidDataException("a tag run past the cluster's items");
            if (one) Array.Fill(bits, true, (int)at, (int)run);
            at += run;
        }
        return bits;
    }

    const ulong MaxClusterItems = 1 << 24;

    static uint U32(ulong v) => v <= uint.MaxValue ? (uint)v : throw new InvalidDataException("an id past 32 bits");

    static ulong Unzig(ulong u) => (u >> 1) ^ (0UL - (u & 1));

    sealed class Column(byte[] b, int at, int end)
    {
        public int At = at;
        public readonly int End = end;
        public ulong Running;

        public ulong Varint()
        {
            ulong v = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (At >= End) throw new InvalidDataException("a column ends inside a value");
                var x = b[At++];
                if (shift == 63 && (x & 0x7e) != 0) throw new InvalidDataException("a varint past 64 bits");
                v |= (ulong)(x & 0x7f) << shift;
                if ((x & 0x80) == 0) return v;
            }
            throw new InvalidDataException("a varint past 64 bits");
        }

        public byte[] Take(ulong n)
        {
            if (n > (ulong)(End - At)) throw new InvalidDataException("a column ends inside a value");
            var s = b.AsSpan(At, (int)n).ToArray();
            At += (int)n;
            return s;
        }
    }
}
