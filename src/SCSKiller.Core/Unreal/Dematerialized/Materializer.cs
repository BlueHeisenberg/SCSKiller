using System.Buffers.Binary;
using SCSKiller.Core.Carved;

namespace SCSKiller.Core.Unreal.Dematerialized;

/// <summary>A block of the module being rebuilt; elements are <see cref="MBlock"/> and <see cref="MRecord"/>.</summary>
public sealed class MBlock(uint id, int width)
{
    public uint Id { get; } = id;
    public int Width { get; set; } = width;
    public List<object> Elements { get; set; } = [];
    public List<uint>? InfoIds { get; init; }
}

public enum Space { Type, Value, Meta, Kind }

/// <summary>Abs: the id; PlusOne: id + 1 (0 none); Rel: origin minus id (32-bit wrapping); Signed: origin minus id in
/// LLVM's signed form.</summary>
public enum Enc { Abs, PlusOne, Rel, Signed }

/// <summary>A reference operand: to a record (pulled or inline), or by its dematerialized index until the second pass.</summary>
public sealed record Ref(Space Space, Enc Enc, MRecord? Target, long Demat = -1);

public sealed class MRecord(uint code, List<ulong> ops)
{
    public uint Code { get; } = code;
    public List<ulong> Ops { get; set; } = ops;
    public Dictionary<int, Ref>? Refs { get; private set; }
    public long Final { get; set; } = -1;   // the type, value, node or kind id it gets in the second pass

    /// <summary>Set on a record a cluster template expanded: its produces-value flag, which a call uses.</summary>
    public bool? Produces { get; init; }

    /// <summary>A function instruction's operands as the second pass saw them: role (L literal, T type, A absolute, R
    /// relative, S signed relative), the id referred to, and whether that id is at or past the instruction's own.</summary>
    public (char Role, long Id, bool Fwd)[]? Class { get; set; }

    /// <summary>A function instruction's own value id (the next one when it produces none).</summary>
    public long Origin { get; set; } = -1;

    public void Set(int i, Ref r) => (Refs ??= [])[i] = r;
}

/// <summary>Rebuilds a dematerialized shader into the DXBC container the game hands D3D12: pulls the canonical
/// records it refers to, numbers the module the compiler's way, writes the DXIL bitstream and the container. Its stored
/// checksum tells whether the rebuild is byte-exact.</summary>
public sealed class Materializer(Cant cant)
{
    const uint Marker = 318372, KindMarker = 318373, KindNameText = 318374;
    const uint TypeBlock = 17, ConstantsBlock = 11, MetadataBlock = 15, AttachmentBlock = 16, SymbolBlock = 14, FunctionBlock = 12;
    const ulong Canon = 1UL << 31;

    ulong _typeTableStart = ulong.MaxValue, _valueTableStart = ulong.MaxValue, _metaBias = ulong.MaxValue, _kindBias = ulong.MaxValue;
    readonly Dictionary<int, MRecord> _types = [], _constants = [], _metadata = [], _kinds = [];
    readonly List<MRecord> _dTypes = [], _dValues = [], _dMeta = [], _dKinds = [];
    readonly List<int> _paramCounts = [];
    readonly List<(MBlock Block, List<MRecord> Params, List<MRecord> Values, int Base)> _functions = [];
    MBlock? _typeBlock, _constBlock, _metaEmitter;
    MRecord? _lastConstType;
    long _v0;   // where every body's values start: after the module-level ones
    ClusterTally? _tally;
    RebuildBudget? _budget;
    ulong _bodyBias = ulong.MaxValue;

    /// <summary>The container bytes (without the wrapper prefix and suffix).</summary>
    public static byte[] Container(ColumnShader s, Cant cant, Func<MBlock, Bitstream>? writer = null, ClusterTally? tally = null, RebuildBudget? budget = null)
    {
        try { return Build(s, cant, writer, tally, budget); }
        // a malformed module (a record shorter than its layout, a block where none is expected) is bad data, not a bug to crash on
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or InvalidCastException or KeyNotFoundException
            or OverflowException or InvalidOperationException or NullReferenceException)
        {
            throw new InvalidDataException($"a malformed shader module ({e.GetType().Name})", e);
        }
    }

    static byte[] Build(ColumnShader s, Cant cant, Func<MBlock, Bitstream>? writer, ClusterTally? tally, RebuildBudget? budget)
    {
        var m = new Materializer(cant) { _tally = tally, _budget = budget };
        var module = m.Convert(s.Module);
        m.First(module);
        m.Second(module);
        Insert(module, m._typeBlock!, m._dTypes.Count + m._types.Count);
        var bits = (writer ?? (x => Permutation.Write(x, budget)))(module).Write();
        budget?.ChargeBytes((ulong)(24 + bits.Length) * (ulong)s.Sections.Count(x => x.Bytes == null));
        return Assemble(s, Program(s, bits));
    }

    public static bool Matches(ColumnShader s, byte[] container) => Dxbc.Checksum(container).AsSpan().SequenceEqual(s.Checksum);

    MBlock Convert(ColumnBlock b) => new(b.Id, b.AbbrevWidth)
    {
        Elements = [.. b.Elements.Select(e => e switch
        {
            ColumnBlock c => (object)Convert(c),
            ColumnRecord r => new MRecord(r.Code, [.. r.Ops]),
            _ => e,
        })],
        InfoIds = b.InfoIds,
    };

    void First(MBlock module)
    {
        _typeBlock = module.Elements.OfType<MBlock>().FirstOrDefault(b => b.Id == TypeBlock) ?? throw new InvalidDataException("no type block");
        _constBlock = module.Elements.OfType<MBlock>().FirstOrDefault(b => b.Id == ConstantsBlock) ?? throw new InvalidDataException("no constants block");
        _metaEmitter = module.Elements.OfType<MBlock>().FirstOrDefault(b => b.Id == MetadataBlock) ?? throw new InvalidDataException("no metadata block");
        var globals = new List<MRecord>();
        foreach (var e in module.Elements)
            switch (e)
            {
                case MBlock { Id: TypeBlock } b: TypePass(b); break;
                case MBlock { Id: ConstantsBlock } b: ConstantsPass(b); break;
                case MBlock { Id: MetadataBlock } b when b.Elements.FirstOrDefault() is MRecord { Code: KindMarker }: KindPass(b); break;
                case MBlock { Id: MetadataBlock } b: MetadataPass(b); break;
                case MBlock { Id: SymbolBlock } b: SymbolPass(b, local: false); break;
                case MBlock { Id: FunctionBlock } b: FunctionPass(b); break;
                case MRecord { Code: 8 } r: FunctionRecord(r); break;
                case MRecord { Code: 7 or 9 } r:
                    r.Set(0, TypeRef(r.Ops[0]));
                    _dValues.Add(r);
                    if (r.Code == 7) globals.Add(r);
                    break;
                case MRecord { Code: 3 } r: r.Ops = Chars(r.Ops); break;
            }
        // initializers are checked against the last function body's value bias
        foreach (var g in globals.Where(g => g.Ops.Count > 2 && g.Ops[2] != 0))
        {
            var v = (uint)(g.Ops[2] - 1);
            g.Set(2, v >= _bodyBias && v < Canon ? new Ref(Space.Value, Enc.PlusOne, Constant((int)(v - _bodyBias))) : new Ref(Space.Value, Enc.PlusOne, null, v));
        }
    }

    /// <summary>A name or string record: one operand names a symbol-bucket entry (its characters); otherwise the last
    /// operand is an inline terminator.</summary>
    List<ulong> Chars(List<ulong> ops) => ops.Count == 1 ? Symbol(ops[0]) : [.. ops.Take(ops.Count - 1)];

    List<ulong> Symbol(ulong i) => i < (ulong)cant.Symbols.Count ? Name(cant.Symbols[(int)i]) : throw new InvalidDataException($"symbol {i} past the table");

    List<ulong> Name(string s)
    {
        _budget?.ChargeOperands((ulong)s.Length);
        return [.. s.Select(c => (ulong)c)];
    }

    void Biases(MRecord r)
    {
        if (r.Ops.Count < 3) throw new InvalidDataException("a bias marker with fewer than 3 operands");
        (_typeTableStart, _valueTableStart, _metaBias) = (r.Ops[0], r.Ops[1], r.Ops[2]);
    }

    Ref TypeRef(ulong op)
    {
        var v = (uint)op;
        return v >= _typeTableStart && v < Canon ? new Ref(Space.Type, Enc.Abs, Type((int)(v - _typeTableStart))) : new Ref(Space.Type, Enc.Abs, null, v);
    }

    Ref ValueAbs(ulong op, ulong bias)
    {
        var v = (uint)op;
        return v >= bias && v < Canon ? new Ref(Space.Value, Enc.Abs, Constant((int)(v - bias))) : new Ref(Space.Value, Enc.Abs, null, v);
    }

    Ref MetaRef(ulong op, bool nullable, MRecord self)
    {
        var v = (uint)op;
        if (!nullable) return v >= _metaBias && v < Canon ? new Ref(Space.Meta, Enc.Abs, Metadata((int)(v - _metaBias))) : new Ref(Space.Meta, Enc.Abs, null, v);
        if (v == uint.MaxValue) return new Ref(Space.Meta, Enc.PlusOne, self);
        if (v == 0) return new Ref(Space.Meta, Enc.PlusOne, null, -2);   // null stays 0
        var w = v - 1;
        return w >= _metaBias && w < Canon ? new Ref(Space.Meta, Enc.PlusOne, Metadata((int)(w - _metaBias))) : new Ref(Space.Meta, Enc.PlusOne, null, w);
    }

    static bool TypeDefining(uint code) => code is not (1 or 19);

    /// <summary>'T' type, 'L' literal, per operand of a type record.</summary>
    static char TypeRole(uint code, int i) => code switch
    {
        8 => i == 0 ? 'T' : 'L',
        11 or 12 => i == 1 ? 'T' : 'L',
        6 or 18 or 20 or 21 => i == 0 ? 'L' : 'T',
        _ => 'L',
    };

    void TypePass(MBlock b)
    {
        var old = b.Elements;
        b.Elements = [];
        MRecord? name = null;
        foreach (var e in old)
        {
            if (e is not MRecord r) { b.Elements.Add(e); continue; }
            if (r.Code == Marker) { Biases(r); continue; }
            if (r.Code == 19) { name = new MRecord(19, Chars(r.Ops)); continue; }
            if (r.Code == 1) continue;   // the entry count is put back after numbering
            for (var i = 0; i < r.Ops.Count; i++) if (TypeRole(r.Code, i) == 'T') r.Set(i, TypeRef(r.Ops[i]));
            if (name != null) { b.Elements.Add(name); name = null; }
            b.Elements.Add(r);
            _dTypes.Add(r);
        }
    }

    MRecord Type(int ci)
    {
        using var _ = Deeper();
        if (_types.TryGetValue(ci, out var t)) return t;
        if ((uint)ci >= (uint)cant.Types.Count) throw new InvalidDataException($"canonical type {ci} past the table");
        var c = cant.Types[ci];
        var r = _types[ci] = new MRecord(c.Code, [.. c.Operands(_budget)]);
        for (var i = 0; i < r.Ops.Count; i++)
            if (TypeRole(r.Code, i) == 'T') r.Set(i, new Ref(Space.Type, Enc.Abs, Type(Index(r.Ops[i]))));
        if (!string.IsNullOrEmpty(c.Name)) _typeBlock!.Elements.Add(new MRecord(19, Name(c.Name)));
        _typeBlock!.Elements.Add(r);
        return r;
    }

    static int Index(ulong v) => v < int.MaxValue ? (int)v : throw new InvalidDataException($"a canonical index of {v}");

    /// <summary>'T', 'V' (absolute value) or 'L' per operand of a constant record.</summary>
    static char ConstantRole(uint code, int i) => code switch
    {
        1 => 'T',
        16 or 13 or 7 => 'V',
        17 => i == 0 ? 'T' : 'V',
        15 => i == 2 ? 'T' : 'V',
        14 => i % 2 == 0 ? 'T' : 'V',
        20 or 12 => i == 0 || i % 2 == 1 ? 'T' : 'V',
        21 => i switch { 0 => 'T', 1 => 'V', _ => 'L' },
        11 => i switch { 1 => 'T', 2 => 'V', _ => 'L' },
        10 => i is 1 or 2 ? 'V' : 'L',
        _ => 'L',
    };

    void ConstantsPass(MBlock b)
    {
        var old = b.Elements;
        b.Elements = [];
        MRecord? setType = null;
        foreach (var e in old)
        {
            if (e is not MRecord r) { b.Elements.Add(e); continue; }
            if (r.Code == Marker) { Biases(r); continue; }
            if (r.Code == 1) { setType = r; continue; }
            for (var i = 0; i < r.Ops.Count; i++)
                switch (ConstantRole(r.Code, i))
                {
                    case 'T': r.Set(i, TypeRef(r.Ops[i])); break;
                    case 'V': r.Set(i, ValueAbs(r.Ops[i], _valueTableStart)); break;
                }
            if (setType != null)
            {
                _lastConstType = null;
                setType.Set(0, TypeRef(setType.Ops[0]));
                b.Elements.Add(setType);
                setType = null;
            }
            b.Elements.Add(r);
            _dValues.Add(r);
        }
    }

    MRecord Constant(int ci)
    {
        using var _ = Deeper();
        if (_constants.TryGetValue(ci, out var k)) return k;
        if ((uint)ci >= (uint)cant.Constants.Count) throw new InvalidDataException($"canonical constant {ci} past the table");
        var c = cant.Constants[ci];
        var r = _constants[ci] = new MRecord(c.Code, [.. c.Operands(_budget)]);
        var type = c.ConstantType == uint.MaxValue ? null : Type(Index(c.ConstantType));
        for (var i = 0; i < r.Ops.Count; i++)
            switch (ConstantRole(r.Code, i))
            {
                case 'T': r.Set(i, new Ref(Space.Type, Enc.Abs, Type(Index(r.Ops[i])))); break;
                case 'V': r.Set(i, new Ref(Space.Value, Enc.Abs, Constant(Index(r.Ops[i])))); break;
            }
        if (type != null && type != _lastConstType)
        {
            var set = new MRecord(1, [0]);
            set.Set(0, new Ref(Space.Type, Enc.Abs, type));
            _constBlock!.Elements.Add(set);
            _lastConstType = type;
        }
        _constBlock!.Elements.Add(r);
        return r;
    }

    /// <summary>'L', 'M' (metadata), 'N' (nullable metadata), 'T', 'V' per operand of a metadata record.</summary>
    static char MetaRole(uint code, int i, int n) => code switch
    {
        2 => i == 0 ? 'T' : 'V',
        3 or 5 => 'N',
        7 => i < 3 ? 'L' : i == 3 ? 'M' : 'N',
        10 => 'M',
        12 => i < 3 ? 'L' : 'N',
        32 => i == 0 ? 'L' : 'N',
        29 or 13 or 6 or 4 or 1 => 'L',
        _ when Debug.TryGetValue(code, out var p) => i < p.Length ? (p[i] == 'M' ? 'N' : 'L') : 'L',
        _ => throw new InvalidDataException($"metadata record {code} has no operand roles"),
    };

    // LLVM 3.7 debug-info layouts
    static readonly Dictionary<uint, string> Debug = new()
    {
        [31] = "LLMMLM", [30] = "LMMLMMLM", [28] = "LLMMMLMLL", [27] = "LMMMMLMLLMM", [26] = "LLMMM",
        [25] = "LMM", [24] = "LMMML", [23] = "LMML", [22] = "LMMLL", [21] = "LMMMMLMLLLMLLLLMMMM", [20] = "LLMMLMLMLMMMMM",
        [19] = "LLM", [18] = "LLMMLMMLLLLMLMMM", [17] = "LLMMLMMLLLLM", [16] = "LMM", [15] = "LLMLLL", [14] = "LLM",
    };

    static bool NodeProducing(uint code) => code is not (4 or 6 or 10);

    void SetMetaRefs(MRecord r, Func<char, ulong, Ref?> resolve)
    {
        for (var i = 0; i < r.Ops.Count; i++)
            if (resolve(MetaRole(r.Code, i, r.Ops.Count), r.Ops[i]) is { } x) r.Set(i, x);
    }

    void MetadataPass(MBlock b)
    {
        var old = b.Elements;
        b.Elements = [];
        MRecord? name = null;
        foreach (var e in old)
        {
            if (e is not MRecord r) { b.Elements.Add(e); continue; }
            if (r.Code == Marker) { Biases(r); continue; }
            if (r.Code == 4) { name = new MRecord(4, Chars(r.Ops)); continue; }
            SetMetaRefs(r, (role, op) => role switch
            {
                'M' => MetaRef(op, false, r),
                'N' => MetaRef(op, true, r),
                'T' => TypeRef(op),
                'V' => ValueAbs(op, _valueTableStart),
                _ => null,
            });
            if (name != null) { b.Elements.Add(name); name = null; }
            b.Elements.Add(r);
            if (NodeProducing(r.Code)) _dMeta.Add(r);
        }
    }

    MRecord Metadata(int ci)
    {
        using var _ = Deeper();
        if (_metadata.TryGetValue(ci, out var m)) return m;
        if ((uint)ci >= (uint)cant.Metadata.Count) throw new InvalidDataException($"canonical metadata {ci} past the table");
        var c = cant.Metadata[ci];
        var r = _metadata[ci] = new MRecord(c.Code, [.. c.Operands(_budget)]);
        SetMetaRefs(r, (role, op) => role switch
        {
            'M' => new Ref(Space.Meta, Enc.Abs, Metadata(Index(op))),
            'N' => op == 0 ? new Ref(Space.Meta, Enc.PlusOne, null, -2) : op == uint.MaxValue ? new Ref(Space.Meta, Enc.PlusOne, r) : new Ref(Space.Meta, Enc.PlusOne, Metadata(Index(op - 1))),
            'T' => new Ref(Space.Type, Enc.Abs, Type(Index(op))),
            'V' => new Ref(Space.Value, Enc.Abs, Constant(Index(op))),
            _ => null,
        });
        if (!string.IsNullOrEmpty(c.Name)) _metaEmitter!.Elements.Add(new MRecord(4, Name(c.Name)));
        _metaEmitter!.Elements.Add(r);
        return r;
    }

    void KindPass(MBlock b)
    {
        var old = b.Elements;
        b.Elements = [];
        foreach (var r in old.OfType<MRecord>())
            switch (r.Code)
            {
                case KindMarker: _kindBias = r.Ops.Count > 0 ? r.Ops[0] : throw new InvalidDataException("a kind marker without its bias"); break;
                case KindNameText:
                    var text = new string([.. (r.Ops.Count == 1 ? Symbol(r.Ops[0]) : r.Ops).Select(c => (char)c)]);
                    foreach (var name in text.Split('\n'))
                    {
                        var at = cant.Symbols.IndexOf(name);
                        if (at < 0) throw new InvalidDataException("a kind name not in the symbol table");
                        Kind(at);
                    }
                    break;
                default:
                    _metaEmitter!.Elements.Add(r);
                    _dKinds.Add(r);
                    break;
            }
    }

    MRecord Kind(int symbol)
    {
        if (_kinds.TryGetValue(symbol, out var k)) return k;
        var r = _kinds[symbol] = new MRecord(6, [0, .. Symbol((ulong)symbol)]);
        _metaEmitter!.Elements.Add(r);
        return r;
    }

    /// <summary>Module entries: two operands name a symbol-bucket entry, otherwise the last operand is a terminator. A
    /// function's own table is plain LLVM (value id, characters), its value ids renumbered in the second pass.</summary>
    void SymbolPass(MBlock b, bool local)
    {
        foreach (var r in b.Elements.OfType<MRecord>().Where(r => r.Code == 1 && r.Ops.Count > 0))
            if (local) r.Set(0, new Ref(Space.Value, Enc.Abs, null, (long)r.Ops[0]));
            else r.Ops = r.Ops.Count == 2 ? [r.Ops[0], .. Symbol(r.Ops[1])] : [.. r.Ops.Take(r.Ops.Count - 1)];
    }

    void FunctionRecord(MRecord r)
    {
        if (r.Ops.Count == 1)
        {
            var i = Index(r.Ops[0]);
            if (i >= cant.Functions.Count) throw new InvalidDataException($"canonical function {i} past the table");
            r.Ops = [.. cant.Functions[i].Operands(_budget)];
            if (r.Ops.Count == 0) throw new InvalidDataException("a canonical function without operands");
            r.Set(0, new Ref(Space.Type, Enc.Abs, Type(Index(r.Ops[0]))));
        }
        else r.Set(0, TypeRef(r.Ops[0]));
        if (r.Ops.Count > 2 && r.Ops[2] == 0) _paramCounts.Add(Params(Resolve(r.Refs![0])));
        _dValues.Add(r);
    }

    MRecord Resolve(Ref t) => t.Target ?? (t.Space switch
    {
        Space.Type when t.Demat >= 0 && t.Demat < _dTypes.Count => _dTypes[(int)t.Demat],
        Space.Meta when t.Demat >= 0 && t.Demat < _dMeta.Count => _dMeta[(int)t.Demat],
        Space.Kind when t.Demat >= 0 && t.Demat < _dKinds.Count => _dKinds[(int)t.Demat],
        _ => throw new InvalidDataException($"a {t.Space} reference to {t.Demat} past the module"),
    });

    static int Params(MRecord fnType) => fnType.Code == 21 ? fnType.Ops.Count - 2 : throw new InvalidDataException("a function whose type isn't a function type");

    /// <summary>Whether a call through this type makes a value: not VOID, a function type by its return type.</summary>
    bool Yields(MRecord t, int depth = 0) => depth < 64 && t.Code switch
    {
        2 => false,
        21 => t.Refs?.GetValueOrDefault(1) is { } ret && Yields(Resolve(ret), depth + 1),
        _ => true,
    };

    bool CanonicalYields(int ci, int depth = 0)
    {
        if (depth >= 64 || (uint)ci >= (uint)cant.Types.Count) return false;
        var t = cant.Types[ci];
        return t.Code switch
        {
            2 => false,
            21 => t.Operands(_budget) is { Length: > 1 } ops && CanonicalYields(Index(ops[1]), depth + 1),
            _ => true,
        };
    }

    /// <summary>Whether an instruction as stored makes a value; a call by its function type (operand 2), read from the type
    /// bucket without pulling it.</summary>
    bool MakesValue(MRecord r)
    {
        if (r.Code is not (22 or 34)) return Produces(r.Code, r.Ops.Count);
        if (r.Produces is { } p) return p;
        if (r.Ops.Count < 3) return false;
        var v = (uint)r.Ops[2];
        if (v >= _typeTableStart && v < Canon) return CanonicalYields(Index(v - _typeTableStart));
        return v < (uint)_dTypes.Count && Yields(_dTypes[(int)v]);
    }

    /// <summary>Per operand of a function record: 'R' relative, 'P' relative followed by a type when forward, 'A'
    /// absolute, 'T' type, 'S' signed relative, 'L' literal. Null for a code without known roles.</summary>
    static string? Roles(uint code, int n) => code switch
    {
        1 or 15 => "",
        2 => "PR" + new string('L', Math.Max(0, n - 2)),
        3 => "PTL",
        6 => "PP",
        7 => "PRP",
        9 or 28 => "PRL",
        10 => n == 0 ? "" : "P",
        11 => n > 1 ? "LLR" : "L",
        12 => "TRL" + string.Concat(Enumerable.Repeat("AL", Math.Max(0, (n - 3) / 2))),
        16 => "T" + string.Concat(Enumerable.Repeat("SL", Math.Max(0, (n - 1) / 2))),
        19 => "TTAL",
        20 => "P*",   // then T when exactly 3 operands follow, literals
        22 or 34 => "LLTR" + new string('R', Math.Max(0, n - 4)),
        24 => "PLR",
        26 => "P" + new string('L', Math.Max(0, n - 1)),
        27 => "PP" + new string('L', Math.Max(0, n - 2)),
        29 => "PRP",
        30 => new string('P', n),
        38 => "PR" + new string('L', Math.Max(0, n - 2)),
        43 => "LT" + new string('P', Math.Max(0, n - 2)),
        44 => "PP" + new string('L', Math.Max(0, n - 2)),
        46 => "PRR" + new string('L', Math.Max(0, n - 3)),
        _ => null,
    };

    static bool Produces(uint code, int n) => code switch
    {
        2 or 3 or 6 or 7 or 9 or 28 or 16 or 19 or 20 or 26 or 27 or 29 or 30 or 38 or 43 or 46 => true,
        10 => n > 0,
        _ => false,
    };

    void FunctionPass(MBlock b)
    {
        var n = _functions.Count;
        if (n >= _paramCounts.Count) throw new InvalidDataException("more function bodies than defined functions");
        var marker = b.Elements.LastOrDefault() as MRecord;
        if (marker is not { Code: Marker } || marker.Ops.Count < 2) throw new InvalidDataException("a function block without its marker last");
        var blobs = b.Elements.Count(e => e is ClusterBlob);
        if ((marker.Ops[1] & 1) != 0)
        {
            if (blobs != 1) throw new InvalidDataException($"a clustered function body with {blobs} cluster blobs");
            b.Elements = Clusters.Expand(b.Elements, cant, _typeTableStart, marker.Ops[0], MakesValue, _tally, _budget);
            if ((marker.Ops[1] >> 8 & 0xFF) is var w and > 0) b.Width = (int)w;
        }
        else if (blobs > 0) throw new InvalidDataException("a cluster blob in an unclustered function body");
        b.Elements.RemoveAt(b.Elements.Count - 1);
        var bias = _bodyBias = marker.Ops[0];
        var baseIndex = _dValues.Count;
        _budget?.ChargeOperands((ulong)_paramCounts[n]);
        var ps = Enumerable.Range(0, _paramCounts[n]).Select(_ => new MRecord(0, [])).ToList();
        var values = new List<MRecord>(ps);
        _functions.Add((b, ps, values, baseIndex));
        var phis = new List<(MRecord R, int I, long Origin)>();
        foreach (var e in b.Elements)
            switch (e)
            {
                case MBlock { Id: AttachmentBlock } a:
                    foreach (var r in a.Elements.OfType<MRecord>())
                        for (var i = r.Ops.Count % 2; i + 1 < r.Ops.Count; i += 2)
                        {
                            var k = (uint)r.Ops[i];
                            r.Set(i, k >= _kindBias && k < Canon ? new Ref(Space.Kind, Enc.Abs, Kind(Index(k - _kindBias))) : new Ref(Space.Kind, Enc.Abs, null, k));
                            r.Set(i + 1, MetaRef(r.Ops[i + 1], false, r));
                        }
                    break;
                case MBlock { Id: SymbolBlock } v: SymbolPass(v, local: true); break;
                case MRecord r:
                    long origin = baseIndex + values.Count;
                    var roles = Roles(r.Code, r.Ops.Count) ?? throw new InvalidDataException($"function record {r.Code} has no operand roles");
                    var p = 0;
                    for (var i = 0; i < r.Ops.Count; i++)
                    {
                        var role = p < roles.Length ? roles[p++] : 'L';
                        if (role == '*') role = r.Ops.Count - i == 3 ? 'T' : 'L';
                        var v = (uint)r.Ops[i];
                        switch (role)
                        {
                            case 'T': r.Set(i, TypeRef(r.Ops[i])); break;
                            case 'A': r.Set(i, v >= bias && v < Canon ? new Ref(Space.Value, Enc.Abs, Constant((int)(v - bias))) : new Ref(Space.Value, Enc.Abs, null, v)); break;
                            case 'S': phis.Add((r, i, origin)); break;
                            case 'R' or 'P':
                                if (v >= Canon)
                                {
                                    r.Set(i, new Ref(Space.Value, Enc.Rel, null, origin + (long)(0x1_0000_0000UL - v)));
                                    if (role == 'P' && i + 1 < r.Ops.Count) { i++; r.Set(i, TypeRef(r.Ops[i])); }
                                }
                                else r.Set(i, v >= bias ? new Ref(Space.Value, Enc.Rel, Constant((int)(v - bias))) : new Ref(Space.Value, Enc.Rel, null, origin - v));
                                break;
                        }
                    }
                    if (_tally != null && r.Produces is { } flag && r.Code is not (22 or 34) && flag != Produces(r.Code, r.Ops.Count)) _tally.ProducesDiffer++;
                    if (MakesValue(r)) values.Add(r);
                    break;
            }
        foreach (var (r, i, origin) in phis)
        {
            var op = r.Ops[i];
            var half = op >> 1;
            if (half >= bias && half < Canon) r.Set(i, new Ref(Space.Value, Enc.Signed, Constant((int)(half - bias))));
            else r.Set(i, new Ref(Space.Value, Enc.Signed, null, origin - ((op & 1) != 0 ? -(long)half : (long)half)));
        }
    }

    /// <summary>Canonical records pull their references depth first: a crafted chain is cut off before the stack runs out.</summary>
    IDisposable Deeper() => ++_depth > MaxPullDepth ? throw new InvalidDataException($"canonical references nested past {MaxPullDepth}") : new Exit(this);

    sealed class Exit(Materializer m) : IDisposable { public void Dispose() => m._depth--; }

    const int MaxPullDepth = 2000;
    int _depth;

    void Second(MBlock module)
    {
        long types = 0, values = 0, nodes = 0, kinds = 0;
        foreach (var r in _typeBlock!.Elements.OfType<MRecord>()) if (TypeDefining(r.Code)) r.Final = types++;
        foreach (var e in module.Elements)
            switch (e)
            {
                case MRecord { Code: 7 or 8 or 9 } r: r.Final = values++; break;
                case MBlock { Id: ConstantsBlock } c:
                    foreach (var r in c.Elements.OfType<MRecord>()) if (r.Code != 1) r.Final = values++;
                    break;
                case MBlock { Id: MetadataBlock } m:
                    foreach (var r in m.Elements.OfType<MRecord>().Where(r => r.Code == 6)) { r.Final = kinds; r.Ops[0] = (ulong)kinds++; }
                    foreach (var r in m.Elements.OfType<MRecord>().Where(r => r.Code != 6 && NodeProducing(r.Code))) r.Final = nodes++;
                    break;
            }
        foreach (var (_, ps, vs, _) in _functions)
        {
            var id = values;
            foreach (var v in vs) v.Final = id++;
        }
        _v0 = values;
        Rewrite(module, null);
    }

    MRecord Value(Ref t, (List<MRecord> Values, int Base)? body)
    {
        if (t.Target != null) return t.Target;
        if (t.Demat >= 0 && t.Demat < _dValues.Count && (body == null || t.Demat < body.Value.Base)) return _dValues[(int)t.Demat];
        if (body is { } b && t.Demat - b.Base is >= 0 and var k && k < b.Values.Count) return b.Values[(int)k];
        throw new InvalidDataException($"a value reference to {t.Demat} past the module");
    }

    void Rewrite(MBlock block, (List<MRecord> Values, int Base)? body)
    {
        var f0 = _functions.FirstOrDefault(x => x.Block == block);
        long next = f0.Block != null ? _v0 + f0.Params.Count : 0;   // a body's first instruction's origin follows its parameters
        foreach (var e in block.Elements)
        {
            if (e is MBlock child)
            {
                var f = _functions.FirstOrDefault(x => x.Block == child);
                Rewrite(child, f.Block != null ? (f.Values, f.Base) : body);
                continue;
            }
            var r = (MRecord)e;
            var origin = r.Final >= 0 && body != null ? r.Final : next;
            var classify = f0.Block != null && r.Code != 1;   // the permutation's input: every instruction
            if (classify) r.Class = new (char, long, bool)[r.Ops.Count];
            for (var i = 0; classify && i < r.Ops.Count; i++) r.Class![i] = ('L', 0, false);
            if (r.Refs != null)
                foreach (var (i, t) in r.Refs)
                {
                    var id = t.Space switch
                    {
                        Space.Value => Value(t, body).Final,
                        _ when t.Demat == -2 => -2,
                        _ => Resolve(t).Final,
                    };
                    r.Ops[i] = id == -2 ? 0 : Encode(t, id, origin);
                    if (classify)
                        r.Class![i] = (t.Space == Space.Type ? 'T' : t.Enc switch { Enc.Rel => 'R', Enc.Signed => 'S', _ => 'A' }, id, t.Space == Space.Value && id >= origin);
                }
            if (classify) r.Origin = origin;
            if (body != null && r.Final >= 0) next = r.Final + 1;
        }
    }

    static ulong Encode(Ref t, long id, long origin)
    {
        if (id < 0) throw new InvalidDataException("a reference to a record that got no id");
        return t.Enc switch
        {
            Enc.Abs => (ulong)id,
            Enc.PlusOne => (ulong)id + 1,
            Enc.Rel => (uint)(origin - id),
            _ => origin - id is var d && d >= 0 ? (ulong)d << 1 : ((ulong)-d << 1) | 1,
        };
    }

    static void Insert(MBlock module, MBlock types, int count)
    {
        types.Elements.Insert(0, new MRecord(1, [(ulong)count]));
        module.Elements.Insert(0, new MRecord(2, [.. "dxil-ms-dx".Select(c => (ulong)c)]));
    }

    /// <summary>Every record unabbreviated, no BLOCKINFO content: not the compiler's layout.</summary>
    public static Bitstream Unabbreviated(MBlock module)
    {
        BitBlock Block(MBlock b) => new(b.Id, b.Width, [.. b.Elements.Select(e => e is MBlock c ? (BitItem)Block(c) : new BitRecord(3, ((MRecord)e).Code, [.. ((MRecord)e).Ops]))]);
        return new Bitstream(0xdec04342, [Block(module)], 0);   // "BC" 0xC0DE
    }

    static byte[] Program(ColumnShader s, byte[] bits)
    {
        var p = new byte[24 + bits.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(p, s.ProgramVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2), s.ProgramType);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), (uint)(p.Length / 4));
        "DXIL"u8.CopyTo(p.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(12), s.DxilVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(16), checked((uint)s.BitcodeOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(20), (uint)bits.Length);
        bits.CopyTo(p, 24);
        return p;
    }

    static byte[] Assemble(ColumnShader s, byte[] dxil)
    {
        var sectionBytes = s.Sections.Select(x => x.Bytes ?? dxil).ToList();
        var head = 32 + 4 * sectionBytes.Count;
        var size = head + sectionBytes.Sum(p => 8L + p.Length);
        if (size > int.MaxValue) throw new InvalidDataException("a container past 2 GB");
        var c = new byte[size];
        "DXBC"u8.CopyTo(c);
        s.Checksum.CopyTo(c, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(24), (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(28), (uint)sectionBytes.Count);
        var at = head;
        for (var i = 0; i < sectionBytes.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(32 + 4 * i), (uint)at);
            BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(at), s.Sections[i].FourCC);
            BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(at + 4), (uint)sectionBytes[i].Length);
            sectionBytes[i].CopyTo(c, at + 8);
            at += 8 + sectionBytes[i].Length;
        }
        return c;
    }
}
