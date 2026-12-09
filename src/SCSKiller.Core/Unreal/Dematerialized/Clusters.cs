using System.Numerics;

namespace SCSKiller.Core.Unreal.Dematerialized;

/// <summary>One instruction of a shape's template: record code, flags (bit 0 produces a value, bit 1
/// terminator) and its operands as (payload, kind).</summary>
public sealed record TemplateInstruction(uint Code, int Flags, (ulong Payload, int Kind)[] Ops);

/// <summary>Counts of what isn't an error but a correct expansion keeps, for a counts-only check.</summary>
public sealed class ClusterTally
{
    public long Bodies, Items, Tiles, StreamsLeft, BlocksDiffer, ProducesDiffer;
}

/// <summary>Instruction cluster expansion: turns a clustered function body's blob back into plain instruction
/// records in the dematerialized numbering.</summary>
public static class Clusters
{
    const int CacheSize = 61;
    const long MaxOperands = 1 << 24;

    public static bool IsOpcodeRecord(uint code) => code is 2 or 3 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 15 or 16 or 19 or 20
        or 22 or 24 or 26 or 27 or 28 or 29 or 30 or 34 or 38 or 43 or 44 or 46;

    static bool Terminator(uint code) => code is 10 or 11 or 12 or 15;

    /// <summary>The engine's varint: the first byte's leading 1 bits count the extra bytes, its other bits lead, the extra
    /// bytes follow big-endian. Not SCOL's LEB128 (they agree below 0x80).</summary>
    public static ulong Varint(ReadOnlySpan<byte> b, ref int at)
    {
        if (at >= b.Length) throw new InvalidDataException("a cluster varint past its stream");
        var first = b[at++];
        var extra = BitOperations.LeadingZeroCount((uint)(byte)~first) - 24;
        if (b.Length - at < extra) throw new InvalidDataException("a cluster varint past its stream");
        var v = (ulong)(first & (0x7F >> extra));
        for (var i = 0; i < extra; i++) v = v << 8 | b[at++];
        return v;
    }

    /// <summary>A shape's template instructions; <paramref name="used"/> is how many template bytes they took.</summary>
    public static TemplateInstruction[] Template(Cant cant, int rank, out int used)
    {
        var s = cant.TileShapes[rank];
        if ((ulong)s.CodeAt + s.CodeLength > (ulong)cant.TemplateCode.Length) throw new InvalidDataException("a shape's template past the template bytes");
        var t = cant.TemplateCode.AsSpan((int)s.CodeAt, s.CodeLength);
        var at = 0;
        if (s.Instructions * 2 > t.Length) throw new InvalidDataException("a shape with more instructions than its template holds");   // two varints each at least
        var list = new TemplateInstruction[s.Instructions];
        for (var k = 0; k < list.Length; k++)
        {
            var head = Varint(t, ref at);
            var n = Varint(t, ref at);
            if (n > (ulong)(t.Length - at)) throw new InvalidDataException("template operands past the template");
            var ops = new (ulong, int)[n];
            for (var j = 0; j < ops.Length; j++)
            {
                var v = Varint(t, ref at);
                ops[j] = (v >> 3, (int)(v & 7));
            }
            if (head >> 2 > uint.MaxValue) throw new InvalidDataException("a template record code past 32 bits");
            list[k] = new TemplateInstruction((uint)(head >> 2), (int)(head & 3), ops);
        }
        used = at;
        return list;
    }

    static TemplateInstruction[] Template(Cant cant, int rank)
    {
        if (cant.ParsedTemplates == null) Interlocked.CompareExchange(ref cant.ParsedTemplates, new TemplateInstruction[cant.TileShapes.Count][], null);
        var cache = cant.ParsedTemplates;
        if (cache[rank] is { } done) return done;
        var t = Template(cant, rank, out _);
        if (Interlocked.Add(ref cant.ParsedTemplateOperands, t.Sum(i => 1L + i.Ops.Length)) > MaxParsedTemplateOperands)
            throw new InvalidDataException("cluster templates parsed past their bound");
        return cache[rank] = t;
    }

    /// <summary>The parsed templates a table keeps for all its groups: about 12 times every real shape's together (1,351,582).</summary>
    const long MaxParsedTemplateOperands = 1L << 24;

    /// <summary>The body's new element list: elements other than instructions keep their places around the blob,
    /// the blob becomes the expanded items. <paramref name="produces"/> says whether a plain instruction makes a value.</summary>
    internal static List<object> Expand(List<object> elements, Cant cant, ulong typeStart, ulong valueStart, Func<MRecord, bool> produces, ClusterTally? tally,
        RebuildBudget? budget = null)
    {
        var at = elements.FindIndex(e => e is ClusterBlob);
        var blob = (ClusterBlob)elements[at];
        var plain = elements.OfType<MRecord>().Where(r => IsOpcodeRecord(r.Code)).ToList();
        // every tile takes a rank byte at least, every plain item a record
        if (blob.Items > (ulong)blob.ShapeCodes.Length + (ulong)plain.Count) throw new InvalidDataException("more cluster items than its streams hold");
        var items = (int)blob.Items;
        var first = new long[items];
        var expanded = new List<object>();
        long before = 0, block = 0, operands = 0;
        int nextPlain = 0, shapeAt = 0, argAt = 0, wideAt = 0, prevShape = -1;
        var prevArgs = Array.Empty<long>();
        var cache = new List<long>(CacheSize);   // most recent first
        // far list kept most recent LAST, so a push is O(1); a crafted 0xFE run is quadratic in the far stream's length (bounded by the group)
        var far = new List<long>();
        for (var i = 0; i < items; i++)
        {
            first[i] = before;
            if (!blob.Tiled[i])
            {
                if (nextPlain >= plain.Count) throw new InvalidDataException("a cluster with fewer plain instructions than its items");
                var r = plain[nextPlain++];
                expanded.Add(r);
                if ((operands += 1 + r.Ops.Count) > MaxOperands) throw new InvalidDataException("a cluster expanding past its operand bound");
                if (produces(r)) before++;
                if (Terminator(r.Code)) block++;
                continue;
            }
            var rank = Rank(blob.ShapeCodes, ref shapeAt, prevShape, cant);
            prevShape = rank;
            var shape = cant.TileShapes[rank];
            var mask = blob.Masked[i] ? Byte(blob.ArgCodes, ref argAt) : 0;
            var args = new long[shape.Ports];
            for (var p = 0; p < args.Length; p++)
            {
                long a;
                if (p < 8 && (mask >> p & 1) != 0) a = Back(first, i, (int)(shape.PortModes >> 8 * p & 0xFF));
                else
                {
                    var c = Byte(blob.ArgCodes, ref argAt);
                    a = c switch
                    {
                        < 0x08 => c < prevArgs.Length ? prevArgs[c] : throw new InvalidDataException("a cluster argument past the previous tile's"),
                        < 0xC0 => Back(first, i, c),
                        < 0xFD => c - 0xC0 < cache.Count ? cache[c - 0xC0] : throw new InvalidDataException("a cluster argument past the cache"),
                        0xFD => Push(far, before - (long)Varint(blob.WideArgs, ref wideAt)),
                        0xFE => Lift(far, Varint(blob.WideArgs, ref wideAt)),
                        _ => Push(far, Signed(Varint(blob.WideArgs, ref wideAt))),
                    };
                }
                var hit = cache.IndexOf(a);
                if (hit >= 0) cache.RemoveAt(hit);
                else if (cache.Count == CacheSize) cache.RemoveAt(CacheSize - 1);
                cache.Insert(0, a);
                args[p] = a;
            }
            var tileFirst = before;
            foreach (var t in Template(cant, rank))
            {
                if ((operands += 1 + t.Ops.Length) > MaxOperands) throw new InvalidDataException("a cluster expanding past its operand bound");
                budget?.ChargeOperands(1 + (ulong)t.Ops.Length);
                var phi = t.Code == 16;
                var ops = new List<ulong>(t.Ops.Length);
                foreach (var (payload, kind) in t.Ops)
                    ops.Add(kind switch
                    {
                        1 => (ulong)(block + Signed(payload)),
                        2 => payload + typeStart,
                        3 => phi ? (payload + valueStart) * 2 : payload + valueStart,
                        4 => EncodeDistance(before - (tileFirst + (long)payload), phi),
                        5 => EncodeDistance(before - (payload < (ulong)args.Length ? args[(int)payload] : throw new InvalidDataException("a template port past the shape's")), phi),
                        _ => payload,
                    });
                expanded.Add(new MRecord(t.Code, ops) { Produces = (t.Flags & 1) != 0 });
                if ((t.Flags & 1) != 0) before++;
                if ((t.Flags & 2) != 0) block++;
            }
            prevArgs = args[..Math.Min(8, args.Length)];
            if (tally != null) tally.Tiles++;
        }
        if (nextPlain != plain.Count) throw new InvalidDataException("plain instructions left after the cluster");
        if (tally != null)
        {
            tally.Bodies++;
            tally.Items += items;
            if (shapeAt != blob.ShapeCodes.Length || argAt != blob.ArgCodes.Length || wideAt != blob.WideArgs.Length) tally.StreamsLeft++;
            if (elements.OfType<MRecord>().FirstOrDefault(r => r.Code == 1) is { Ops: [var declared, ..] } && (ulong)block != declared) tally.BlocksDiffer++;
        }
        var keep = (object e) => e is not MRecord r || !IsOpcodeRecord(r.Code);
        return [.. elements.Take(at).Where(keep), .. expanded, .. elements.Skip(at + 1).Where(keep)];
    }

    public static int Rank(byte[] s, ref int at, int prev, Cant cant)
    {
        int b = Byte(s, ref at);
        long rank = b switch
        {
            < 0x40 => Successor(cant, prev, b),
            < 0x80 => b - 0x40,
            < 0xC0 => 64 + ((b & 0x3F) << 8 | Byte(s, ref at)),
            _ => 64 + 16384 + ((b & 0x2F) << 16 | Byte(s, ref at) << 8 | Byte(s, ref at)),
        };
        return rank < cant.TileShapes.Count ? (int)rank : throw new InvalidDataException("a cluster rank past the shapes");
    }

    static int Successor(Cant cant, int prev, int b)
    {
        if (prev < 0) throw new InvalidDataException("a successor rank with no previous shape");
        var s = cant.TileShapes[prev];
        if (b >= s.Successors || s.NextShapesStart + (ulong)b >= (ulong)cant.SuccessorList.Length) throw new InvalidDataException("a successor rank past its list");
        return cant.SuccessorList[s.NextShapesStart + b];
    }

    static int Byte(byte[] s, ref int at) => at < s.Length ? s[at++] : throw new InvalidDataException("a cluster stream ends early");

    static long Back(long[] first, int i, int code)
    {
        var back = code >> 3;
        if (back < 1 || back > i) throw new InvalidDataException("a cluster argument before the body's first item");
        return first[i - back] + (code & 7);
    }

    static long Push(List<long> far, long v)
    {
        far.Add(v);
        return v;
    }

    static long Lift(List<long> far, ulong k)
    {
        if (k >= (ulong)far.Count) throw new InvalidDataException("a cluster argument past the far list");
        var at = far.Count - 1 - (int)k;
        var v = far[at];
        far.RemoveAt(at);
        far.Add(v);
        return v;
    }

    /// <summary>LLVM's signed operand: low bit is the sign.</summary>
    static long Signed(ulong v) => (v & 1) != 0 ? -(long)(v >> 1) : (long)(v >> 1);

    static ulong EncodeDistance(long d, bool phi) => !phi ? (uint)d : d >= 0 ? (ulong)d << 1 : (ulong)-d << 1 | 1;
}
