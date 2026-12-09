namespace SCSKiller.Core.Unreal.Dematerialized;

/// <summary>Reads bits least significant first, as LLVM's bitstream packs them (llvm.org/docs/BitCodeFormat).</summary>
public sealed class BitReader(ReadOnlyMemory<byte> data)
{
    public long Position { get; private set; }
    public long Length { get; } = data.Length * 8L;

    /// <summary>The end of the block being read: no read passes it.</summary>
    public long Limit { get; set; } = data.Length * 8L;

    public ulong Read(int width)
    {
        if (width is < 0 or > 64) throw new InvalidDataException($"a {width}-bit field");
        if (Position + width > Limit) throw new InvalidDataException("a read past the block or the bitstream");
        var s = data.Span;
        ulong v = 0;
        for (var got = 0; got < width;)
        {
            int at = (int)(Position >> 3), bit = (int)(Position & 7), take = Math.Min(8 - bit, width - got);
            v |= (ulong)((s[at] >> bit) & ((1 << take) - 1)) << got;
            got += take;
            Position += take;
        }
        return v;
    }

    public ulong ReadVbr(int width)
    {
        if (width is < 2 or > 32) throw new InvalidDataException($"a vbr{width} field");
        ulong v = 0, hi = 1UL << (width - 1);
        for (var shift = 0; ; shift += width - 1)
        {
            var chunk = Read(width);
            var payload = chunk & (hi - 1);
            if (shift >= 64 ? payload != 0 : shift + width - 1 > 64 && payload >> (64 - shift) != 0) throw new InvalidDataException("a vbr value past 64 bits");
            if (shift < 64) v |= payload << shift;
            if ((chunk & hi) == 0) return v;
            if (shift > 70) throw new InvalidDataException("a vbr value past 64 bits");
        }
    }

    public void Align32()
    {
        var to = (Position + 31) & ~31L;
        if (to > Limit) throw new InvalidDataException("alignment past the block or the bitstream");
        Position = to;
    }

    /// <summary>Whether every bit from <paramref name="bit"/> to the end is zero.</summary>
    public bool ZeroFrom(long bit)
    {
        var s = data.Span;
        var at = (int)(bit >> 3);
        if (at < s.Length && (s[at] >> (int)(bit & 7)) != 0) return false;
        return !s[Math.Min(at + 1, s.Length)..].ContainsAnyExcept((byte)0);
    }

    public byte[] Bytes(int n)
    {
        if (n < 0 || (Position & 7) != 0 || Position + n * 8L > Limit) throw new InvalidDataException("a blob past the block or the bitstream");
        var b = data.Span.Slice((int)(Position >> 3), n).ToArray();
        Position += n * 8L;
        return b;
    }
}

public sealed class BitWriter
{
    readonly List<byte> _bytes = [];
    public long Position { get; private set; }

    public void Write(ulong v, int width)
    {
        if (width is < 0 or > 64) throw new InvalidOperationException($"a {width}-bit field");
        for (var put = 0; put < width;)
        {
            int bit = (int)(Position & 7), take = Math.Min(8 - bit, width - put);
            if (bit == 0) _bytes.Add(0);
            _bytes[^1] |= (byte)(((v >> put) & ((1UL << take) - 1)) << bit);
            put += take;
            Position += take;
        }
    }

    public void WriteVbr(ulong v, int width)
    {
        if (width is < 2 or > 32) throw new InvalidOperationException($"a vbr{width} field");
        ulong hi = 1UL << (width - 1);
        for (; v >= hi; v >>= width - 1) Write((v & (hi - 1)) | hi, width);
        Write(v, width);
    }

    public void Align32()
    {
        if ((Position & 31) != 0) Write(0, (int)(32 - (Position & 31)));
    }

    public void Bytes(ReadOnlySpan<byte> b)
    {
        if ((Position & 7) != 0) throw new InvalidOperationException("bytes off a byte boundary");
        foreach (var x in b) _bytes.Add(x);
        Position += b.Length * 8L;
    }

    /// <summary>Overwrites the 32 bits at a 32-bit aligned <paramref name="bit"/> (a block's length word).</summary>
    public void Patch32(long bit, uint v)
    {
        var at = (int)(bit >> 3);
        for (var i = 0; i < 4; i++) _bytes[at + i] = (byte)(v >> (8 * i));
    }

    public byte[] ToArray() => [.. _bytes];
}

public enum AbbrevKind { Literal = 0, Fixed = 1, Vbr = 2, Array = 3, Char6 = 4, Blob = 5 }

/// <summary>Literal: Value is the value; Fixed and Vbr: Value is the width; Array, Char6, Blob: none.</summary>
public readonly record struct AbbrevOp(AbbrevKind Kind, ulong Value);

public sealed record Abbrev(AbbrevOp[] Ops);

public abstract record BitItem;

public sealed record BitBlock(uint Id, int AbbrevWidth, List<BitItem> Items) : BitItem;

public sealed record DefineAbbrev(Abbrev Abbrev) : BitItem;

/// <summary>A record as written: AbbrevId 3 is unabbreviated, 4 and up name the abbreviation it was written with. Ops holds
/// every field after the code, array elements included; a blob operand's bytes are in Blob.</summary>
public sealed record BitRecord(uint AbbrevId, uint Code, ulong[] Ops, byte[]? Blob = null) : BitItem;

/// <summary>A bitstream as a tree of blocks, abbreviation definitions and records, written back bit for bit: each record
/// keeps the abbreviation it was read with, and block lengths are recomputed. The 32-bit magic and any zero bits after the
/// last block are kept as they were.</summary>
public sealed record Bitstream(uint Magic, List<BitBlock> Blocks, long TrailingZeroBits)
{
    const int EndBlock = 0, EnterSubblock = 1, DefineAbbrevId = 2, Unabbreviated = 3, BlockInfo = 0, SetBid = 1;

    const string Char6Chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._";

    public static Bitstream Read(ReadOnlyMemory<byte> data)
    {
        var r = new BitReader(data);
        var magic = (uint)r.Read(32);
        var info = new Dictionary<uint, List<Abbrev>>();
        var blocks = new List<BitBlock>();
        while (r.Position < r.Length)
        {
            var at = r.Position;
            if (r.Length - at >= 2 && r.Read(2) == EnterSubblock) { blocks.Add(ReadBlock(r, info, 0)); continue; }
            if (!r.ZeroFrom(at)) throw new InvalidDataException("data after the last top-level block");
            return new Bitstream(magic, blocks, r.Length - at);
        }
        return new Bitstream(magic, blocks, 0);
    }

    /// <summary>The deepest block nesting read or written (LLVM's DXIL nests a few levels).</summary>
    const int MaxDepth = 64;

    static BitBlock ReadBlock(BitReader r, Dictionary<uint, List<Abbrev>> info, int depth)
    {
        if (depth >= MaxDepth) throw new InvalidDataException($"blocks nested past {MaxDepth}");
        var parentLimit = r.Limit;
        var bid = r.ReadVbr(8);
        if (bid > uint.MaxValue) throw new InvalidDataException("a block id past 32 bits");
        var id = (uint)bid;
        var wide = r.ReadVbr(4);
        var width = wide is >= 2 and <= 32 ? (int)wide : -1;
        if (width is < 2 or > 32) throw new InvalidDataException($"block {id}: abbreviation width {width}");
        r.Align32();
        var words = r.Read(32);
        var end = r.Position + (long)words * 32;
        if (end > parentLimit) throw new InvalidDataException($"block {id}: its length runs past its parent");
        r.Limit = end;
        var abbrevs = info.TryGetValue(id, out var inherited) ? new List<Abbrev>(inherited) : [];
        var items = new List<BitItem>();
        uint? target = null;   // BLOCKINFO's current SETBID
        while (true)
        {
            var a = (uint)r.Read(width);
            switch (a)
            {
                case EndBlock:
                    r.Align32();
                    if (r.Position != end) throw new InvalidDataException($"block {id}: ends at bit {r.Position}, its length says {end}");
                    r.Limit = parentLimit;
                    return new BitBlock(id, width, items);
                case EnterSubblock:
                    items.Add(ReadBlock(r, info, depth + 1));
                    break;
                case DefineAbbrevId:
                    var ab = ReadAbbrev(r);
                    items.Add(new DefineAbbrev(ab));
                    if (id == BlockInfo)
                    {
                        if (target is not { } t) throw new InvalidDataException("BLOCKINFO defines an abbreviation before SETBID");
                        (info.TryGetValue(t, out var l) ? l : info[t] = []).Add(ab);
                    }
                    else abbrevs.Add(ab);
                    break;
                case Unabbreviated:
                    var code = r.ReadVbr(6);
                    if (code > uint.MaxValue) throw new InvalidDataException("a record code past 32 bits");
                    var n = r.ReadVbr(6);
                    if (n > (ulong)(end - r.Position)) throw new InvalidDataException($"block {id}: a record of {n} operands past the block");
                    var ops = new ulong[n];
                    for (var i = 0; i < ops.Length; i++) ops[i] = r.ReadVbr(6);
                    items.Add(new BitRecord(a, (uint)code, ops));
                    if (id == BlockInfo && code == SetBid) target = ops is [<= uint.MaxValue and var t0, ..] ? (uint)t0 : throw new InvalidDataException("SETBID without a block id");
                    break;
                default:
                    if (a - 4 >= abbrevs.Count) throw new InvalidDataException($"block {id}: abbreviation {a} undefined");
                    items.Add(ReadRecord(r, a, abbrevs[(int)a - 4], end));
                    if (id == BlockInfo && items[^1] is BitRecord { Code: SetBid, Ops: [var b, ..] }) target = b <= uint.MaxValue ? (uint)b : throw new InvalidDataException("SETBID past 32 bits");
                    break;
            }
        }
    }

    static Abbrev ReadAbbrev(BitReader r)
    {
        var count = r.ReadVbr(5);
        if (count > int.MaxValue || count > (ulong)(r.Limit - r.Position) / 4) throw new InvalidDataException($"an abbreviation of {count} operands past the block");   // each takes 4 bits at least
        var n = (int)count;
        var ops = new AbbrevOp[n];
        for (var i = 0; i < n; i++)
        {
            if (r.Read(1) == 1) { ops[i] = new(AbbrevKind.Literal, r.ReadVbr(8)); continue; }
            var kind = (AbbrevKind)r.Read(3);
            ops[i] = kind switch
            {
                AbbrevKind.Fixed or AbbrevKind.Vbr => new(kind, r.ReadVbr(5)),
                AbbrevKind.Array or AbbrevKind.Char6 or AbbrevKind.Blob => new(kind, 0),
                _ => throw new InvalidDataException($"abbreviation encoding {(int)kind}"),
            };
            // a zero width reads as the value 0 (LLVM's reader takes Fixed(0) and VBR(0) so)
            if (kind == AbbrevKind.Vbr && ops[i].Value is 1 or > 32 || kind == AbbrevKind.Fixed && ops[i].Value > 64)
                throw new InvalidDataException($"abbreviation {kind} width {ops[i].Value}");
        }
        for (var i = 0; i < n; i++)
            if (ops[i].Kind == AbbrevKind.Array && (i != n - 2 || ops[i + 1].Kind is AbbrevKind.Array or AbbrevKind.Blob or AbbrevKind.Literal)
                || ops[i].Kind == AbbrevKind.Blob && i != n - 1)
                throw new InvalidDataException("an array or blob out of place in an abbreviation");
        return new Abbrev(ops);
    }

    static ulong Scalar(BitReader r, AbbrevOp op) => op.Kind switch
    {
        AbbrevKind.Literal => op.Value,
        AbbrevKind.Fixed => r.Read((int)op.Value),
        AbbrevKind.Vbr => op.Value == 0 ? 0 : r.ReadVbr((int)op.Value),
        AbbrevKind.Char6 => Char6Chars[(int)r.Read(6)],
        _ => throw new InvalidDataException($"{op.Kind} as a scalar"),
    };

    static BitRecord ReadRecord(BitReader r, uint id, Abbrev ab, long end)
    {
        var fields = new List<ulong>();
        byte[]? blob = null;
        for (var i = 0; i < ab.Ops.Length; i++)
        {
            var op = ab.Ops[i];
            if (op.Kind == AbbrevKind.Array)
            {
                var n = r.ReadVbr(6);
                var each = ab.Ops[i + 1] switch { { Kind: AbbrevKind.Char6 } => 6UL, var e => e.Value };   // bits an element takes at least
                if (each == 0 ? n > 1 << 24 : n > (ulong)(end - r.Position) / each) throw new InvalidDataException($"an array of {n} past the block");
                for (var k = 0UL; k < n; k++) fields.Add(Scalar(r, ab.Ops[i + 1]));
                break;
            }
            if (op.Kind == AbbrevKind.Blob)
            {
                var n = r.ReadVbr(6);
                r.Align32();
                if (n > (ulong)(end - r.Position) / 8) throw new InvalidDataException($"a blob of {n} bytes past the block");
                blob = r.Bytes((int)n);
                r.Align32();
                break;
            }
            fields.Add(Scalar(r, op));
        }
        if (fields.Count == 0 || fields[0] > uint.MaxValue) throw new InvalidDataException("an abbreviated record without a 32-bit code");
        return new BitRecord(id, (uint)fields[0], [.. fields.Skip(1)], blob);
    }

    public byte[] Write()
    {
        var w = new BitWriter();
        w.Write(Magic, 32);
        var info = new Dictionary<uint, List<Abbrev>>();
        foreach (var b in Blocks)
        {
            w.Write(EnterSubblock, 2);
            WriteBlock(w, b, info, 0);
        }
        for (var z = TrailingZeroBits; z > 0; z -= Math.Min(z, 64)) w.Write(0, (int)Math.Min(z, 64));
        return w.ToArray();
    }

    static void WriteBlock(BitWriter w, BitBlock b, Dictionary<uint, List<Abbrev>> info, int depth)
    {
        if (depth >= MaxDepth) throw new InvalidOperationException($"blocks nested past {MaxDepth}");
        if (b.AbbrevWidth is < 2 or > 32) throw new InvalidOperationException($"block {b.Id}: abbreviation width {b.AbbrevWidth}");
        w.WriteVbr(b.Id, 8);
        w.WriteVbr((ulong)b.AbbrevWidth, 4);
        w.Align32();
        var lengthAt = w.Position;
        w.Write(0, 32);
        var abbrevs = info.TryGetValue(b.Id, out var inherited) ? new List<Abbrev>(inherited) : [];
        uint? target = null;
        foreach (var item in b.Items)
            switch (item)
            {
                case BitBlock child:
                    w.Write(EnterSubblock, b.AbbrevWidth);
                    WriteBlock(w, child, info, depth + 1);
                    break;
                case DefineAbbrev(var ab):
                    w.Write(DefineAbbrevId, b.AbbrevWidth);
                    WriteAbbrev(w, ab);
                    if (b.Id == BlockInfo)
                    {
                        if (target is not { } t) throw new InvalidOperationException("BLOCKINFO defines an abbreviation before SETBID");
                        (info.TryGetValue(t, out var l) ? l : info[t] = []).Add(ab);
                    }
                    else abbrevs.Add(ab);
                    break;
                case BitRecord rec:
                    if ((ulong)rec.AbbrevId >> b.AbbrevWidth != 0 || rec.AbbrevId < 3) throw new InvalidOperationException($"block {b.Id}: abbreviation {rec.AbbrevId} past its {b.AbbrevWidth}-bit width");
                    if (rec.Blob is { Length: > 0 } && (rec.AbbrevId == Unabbreviated || rec.AbbrevId - 4 < abbrevs.Count && abbrevs[(int)rec.AbbrevId - 4].Ops is not [.., { Kind: AbbrevKind.Blob }]))
                        throw new InvalidOperationException($"block {b.Id}: a blob its abbreviation can't carry");
                    w.Write(rec.AbbrevId, b.AbbrevWidth);
                    if (rec.AbbrevId == Unabbreviated)
                    {
                        w.WriteVbr(rec.Code, 6);
                        w.WriteVbr((ulong)rec.Ops.Length, 6);
                        foreach (var o in rec.Ops) w.WriteVbr(o, 6);
                    }
                    else if (rec.AbbrevId - 4 < abbrevs.Count) WriteRecord(w, rec, abbrevs[(int)rec.AbbrevId - 4]);
                    else throw new InvalidOperationException($"block {b.Id}: abbreviation {rec.AbbrevId} undefined");
                    if (b.Id == BlockInfo && rec.Code == SetBid)
                        target = rec.Ops is [<= uint.MaxValue and var bid, ..] ? (uint)bid : throw new InvalidOperationException("SETBID without a 32-bit block id");
                    break;
            }
        w.Write(EndBlock, b.AbbrevWidth);
        w.Align32();
        w.Patch32(lengthAt, checked((uint)((w.Position - lengthAt - 32) / 32)));
    }

    static void WriteAbbrev(BitWriter w, Abbrev ab)
    {
        Check(ab);
        w.WriteVbr((ulong)ab.Ops.Length, 5);
        foreach (var op in ab.Ops)
        {
            if (op.Kind == AbbrevKind.Literal) { w.Write(1, 1); w.WriteVbr(op.Value, 8); continue; }
            w.Write(0, 1);
            w.Write((ulong)op.Kind, 3);
            if (op.Kind is AbbrevKind.Fixed or AbbrevKind.Vbr) w.WriteVbr(op.Value, 5);
        }
    }

    static void WriteScalar(BitWriter w, AbbrevOp op, ulong v)
    {
        switch (op.Kind)
        {
            case AbbrevKind.Literal:
                if (v != op.Value) throw new InvalidOperationException($"a field of {v} where the abbreviation's literal is {op.Value}");
                break;
            case AbbrevKind.Fixed:
                if (op.Value < 64 && v >> (int)op.Value != 0) throw new InvalidOperationException($"{v} past a {op.Value}-bit field");
                w.Write(v, (int)op.Value);
                break;
            case AbbrevKind.Vbr:
                if (op.Value == 0) { if (v != 0) throw new InvalidOperationException($"{v} in a zero-width field"); break; }
                w.WriteVbr(v, (int)op.Value);
                break;
            case AbbrevKind.Char6:
                var c = v < 128 ? Char6Chars.IndexOf((char)v) : -1;
                w.Write(c >= 0 ? (ulong)c : throw new InvalidOperationException($"{v} isn't a char6 character"), 6);
                break;
            default: throw new InvalidOperationException($"{op.Kind} as a scalar");
        }
    }

    /// <summary>The placement and widths LLVM's reader accepts (and <see cref="ReadAbbrev"/> checks).</summary>
    static void Check(Abbrev ab)
    {
        var n = ab.Ops.Length;
        for (var i = 0; i < n; i++)
        {
            var op = ab.Ops[i];
            if (op.Kind == AbbrevKind.Vbr && op.Value is 1 or > 32 || op.Kind == AbbrevKind.Fixed && op.Value > 64
                || op.Kind == AbbrevKind.Array && (i != n - 2 || ab.Ops[i + 1].Kind is AbbrevKind.Array or AbbrevKind.Blob or AbbrevKind.Literal)
                || op.Kind == AbbrevKind.Blob && i != n - 1 || !Enum.IsDefined(op.Kind))
                throw new InvalidOperationException("an abbreviation LLVM wouldn't read");
        }
    }

    static void WriteRecord(BitWriter w, BitRecord rec, Abbrev ab)
    {
        Check(ab);
        ulong[] fields = [rec.Code, .. rec.Ops];
        var i = 0;
        for (var k = 0; k < ab.Ops.Length; k++)
        {
            var op = ab.Ops[k];
            if (op.Kind == AbbrevKind.Array)
            {
                w.WriteVbr((ulong)(fields.Length - i), 6);
                for (; i < fields.Length; i++) WriteScalar(w, ab.Ops[k + 1], fields[i]);
                break;
            }
            if (op.Kind == AbbrevKind.Blob)
            {
                var blob = rec.Blob ?? [];
                w.WriteVbr((ulong)blob.Length, 6);
                w.Align32();
                w.Bytes(blob);
                w.Align32();
                break;
            }
            WriteScalar(w, op, i < fields.Length ? fields[i++] : throw new InvalidOperationException("a record shorter than its abbreviation"));
        }
        if (i != fields.Length) throw new InvalidOperationException("a record longer than its abbreviation");
    }
}
