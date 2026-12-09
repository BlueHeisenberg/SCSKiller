namespace SCSKiller.Core.Unreal.Dematerialized;

/// <summary>Puts a rebuilt module into the layout and numbering the engine's materializer writes (LLVM 3.7's
/// value enumeration as the engine runs it, quirks included) and tags every record with its abbreviation.</summary>
public sealed class Permutation
{
    sealed class PType(uint code, List<ulong> ops, List<ulong>? name)
    {
        public uint Code = code;
        public List<ulong> Ops = ops;
        public List<ulong>? Name = name;
        public int New = -1;
        public bool Visiting;
    }

    sealed class PValue(MRecord? record, int type, char kind)
    {
        public MRecord? Record = record;   // null for a parameter
        public int Type = type;
        public char Kind = kind;   // G global, F function, A alias, C constant
        public int Pos = -1, Uses;
        public bool OtSeen;
    }

    sealed class PNode(MRecord r)
    {
        public MRecord R = r;
        public int New = -1;
        public bool Visiting;
    }

    sealed class Body(MRecord fn, MBlock block, int fnType, int parameters)
    {
        public MRecord Fn = fn;
        public MBlock Block = block;
        public int FnType = fnType, Params = parameters;
        public long OldBase;
        public List<int> ResultTypes = [];
        public List<PValue> Constants = [];
        public Dictionary<PValue, int> Counts = [];
    }

    const uint Void = 2, Label = 5, Integer = 7, Pointer = 8, Array = 11, Vector = 12, MetadataType = 16, StructAnon = 18, StructName = 19,
        StructNamed = 20, Function = 21, Opaque = 6;

    readonly List<PType> _types = [];
    readonly List<PType> _typesOut = [];
    readonly List<PValue> _values = [];   // by old id below constant end
    readonly List<PValue> _valueOrder = [];
    readonly List<PNode> _nodes = [];
    readonly List<PNode> _nodeOrder = [];
    readonly List<(MRecord Name, MRecord Node)> _namedLists = [];
    readonly List<MRecord> _kindRecords = [];
    readonly List<Body> _functionBodies = [];
    long _moduleValues, _firstLocal;
    bool _hasString;
    int? _i1;

    RebuildBudget? _budget;

    public static Bitstream Write(MBlock module) => Write(module, null);

    public static Bitstream Write(MBlock module, RebuildBudget? budget) => new Permutation { _budget = budget }.Run(module);

    static IEnumerable<MRecord> Records(MBlock b) => b.Elements.OfType<MRecord>();

    static MBlock? Child(MBlock m, uint id, int nth = 0) => m.Elements.OfType<MBlock>().Where(b => b.Id == id).Skip(nth).FirstOrDefault();

    PType TypeAt(long id) => id >= 0 && id < _types.Count ? _types[(int)id] : throw new InvalidDataException($"type {id} past the type table");

    PValue ValueAt(long id) => id >= 0 && id < _values.Count ? _values[(int)id] : throw new InvalidDataException($"value {id} past the module values");

    PNode NodeAt(long id) => id >= 0 && id < _nodes.Count ? _nodes[(int)id] : throw new InvalidDataException($"metadata {id} past the nodes");

    static bool IsAlias(uint code) => code is 9 or 14;

    Bitstream Run(MBlock module)
    {
        var typeBlock = Child(module, 17) ?? throw new InvalidDataException("no type block");
        var constBlock = Child(module, 11) ?? throw new InvalidDataException("no constants block");
        if (!Records(module).Any(r => r.Code == 1)) throw new InvalidDataException("no VERSION record");
        List<ulong>? name = null;
        foreach (var r in Records(typeBlock))
            if (r.Code == StructName) name = r.Ops;
            else if (r.Code != 1) { _types.Add(new PType(r.Code, [.. r.Ops], name)); name = null; }
        var modRecords = Records(module).Where(r => r.Code is 7 or 8 || IsAlias(r.Code)).ToList();
        foreach (var r in modRecords) _values.Add(new PValue(r, 0, r.Code == 7 ? 'G' : r.Code == 8 ? 'F' : 'A'));
        _moduleValues = _values.Count;
        var current = -1;
        foreach (var r in Records(constBlock))
            if (r.Code == 1) current = (int)r.Ops[0];
            else _values.Add(new PValue(r, current, 'C'));
        _firstLocal = _values.Count;
        var nodeBlock = Child(module, 15);
        var kindBlock = Child(module, 15, 1);
        MRecord? pending = null;
        foreach (var r in nodeBlock == null ? [] : Records(nodeBlock))
            if (r.Code == 4) pending = r;
            else if (r.Code == 10 && pending != null) { _namedLists.Add((pending, r)); pending = null; }
            else if (r.Code == 6) _kindRecords.Add(r);
            else _nodes.Add(new PNode(r));
        if (kindBlock != null) _kindRecords.AddRange(Records(kindBlock).Where(r => r.Code == 6));
        var fnBlocks = module.Elements.OfType<MBlock>().Where(b => b.Id == 12).ToList();
        foreach (var f in modRecords.Where(r => r.Code == 8 && r.Ops.Count > 2 && r.Ops[2] == 0))
        {
            if (_functionBodies.Count >= fnBlocks.Count) throw new InvalidDataException("a defined function without its body");
            var ft = TypeAt((long)f.Ops[0]);
            _functionBodies.Add(new Body(f, fnBlocks[_functionBodies.Count], (int)f.Ops[0], ft.Code == Function ? ft.Ops.Count - 2 : throw new InvalidDataException("a function whose type isn't a function type")));
        }
        if (_functionBodies.Count != fnBlocks.Count) throw new InvalidDataException("function blocks and bodies differ in number");
        foreach (var v in _values.Take((int)_moduleValues))
            v.Type = v.Kind switch
            {
                'G' => (v.Record!.Ops[1] >> 2) == 0 ? PointerTo((int)v.Record.Ops[0]) : Plain(Pointer, [v.Record.Ops[0], v.Record.Ops[1] >> 2]),
                'F' => PointerTo((int)v.Record!.Ops[0]),
                _ => (int)v.Record!.Ops[0],
            };
        Plain(MetadataType, []);
        Plain(Void, []);
        foreach (var b in _functionBodies)
        {
            b.OldBase = _firstLocal + b.Params;
            foreach (var r in Instructions(b)) if (r.Class == null) throw new InvalidDataException("a body record the second pass didn't classify");
        }
        Enumerate();
        return Output(module, typeBlock, constBlock, nodeBlock, kindBlock);
    }

    static IEnumerable<MRecord> Instructions(Body b) => Records(b.Block).Where(r => r.Code != 1);

    int PointerTo(int pointee)
    {
        for (var i = _types.Count - 1; i >= 0; i--)
            if (_types[i] is { Code: Pointer, Ops: [var p, 0] } && (int)p == pointee) return i;
        _types.Add(new PType(Pointer, [(ulong)pointee, 0], null));
        return _types.Count - 1;
    }

    int Plain(uint code, List<ulong> ops)
    {
        for (var i = 0; i < _types.Count; i++)
            if (_types[i] is var t && t.Code == code && t.Name == null && code is not (StructNamed or Opaque) && t.Ops.SequenceEqual(ops)) return i;
        _types.Add(new PType(code, ops, null));
        return _types.Count - 1;
    }

    int I1() => _i1 ??= Plain(Integer, [1]);

    static IEnumerable<int> TypeOperands(PType t) => t.Code switch
    {
        Pointer => [0],
        Array or Vector => [1],
        StructAnon or StructNamed or Opaque or Function => Enumerable.Range(1, Math.Max(0, t.Ops.Count - 1)),
        _ => [],
    };

    /// <summary>'V' value, 'T' type, 'L' literal per operand of a constant, with the engine's cut-off: past
    /// operand 31 only an aggregate has roles.</summary>
    static char ConstRole(uint code, int i)
    {
        if (code == 7) return 'V';
        if (i >= 32) return 'L';
        return code switch
        {
            21 => i switch { 0 => 'T', 1 => 'V', _ => 'L' },
            17 => i == 0 ? 'T' : 'V',
            16 or 13 => 'V',
            15 => i == 2 ? 'T' : 'V',
            14 => i % 2 == 0 ? 'T' : 'V',
            20 or 12 => i == 0 || i % 2 == 1 ? 'T' : 'V',
            10 => i is 1 or 2 ? 'V' : 'L',
            11 => i switch { 1 => 'T', 2 => 'V', _ => 'L' },
            _ => 'L',
        };
    }

    /// <summary>The enumeration walks recurse: a crafted cycle or chain is cut off before the stack runs out.</summary>
    IDisposable Deeper() => ++_depth > MaxDepth ? throw new InvalidDataException($"references nested past {MaxDepth}") : new Exit(this);

    sealed class Exit(Permutation p) : IDisposable { public void Dispose() => p._depth--; }

    const int MaxDepth = 2000;
    int _depth;

    void E(int id)
    {
        using var _ = Deeper();
        var t = TypeAt(id);
        if (t.New >= 0 || t.Visiting) return;
        if (t.Code is StructNamed or Opaque) t.Visiting = true;
        foreach (var i in TypeOperands(t)) E((int)t.Ops[i]);
        if (t.New >= 0) return;
        t.New = _typesOut.Count;
        _typesOut.Add(t);
    }

    void V(PValue v)
    {
        using var _ = Deeper();
        if (v.Pos >= 0) { v.Uses++; return; }
        E(v.Type);
        if (v.Kind == 'C')
            for (var i = 0; i < v.Record!.Ops.Count; i++)
                if (ConstRole(v.Record.Code, i) == 'V') V(ValueAt((long)v.Record.Ops[i]));
        if (v.Pos >= 0) { v.Uses++; return; }
        v.Pos = _valueOrder.Count;
        v.Uses = 1;
        _valueOrder.Add(v);
    }

    void OT(PValue v)
    {
        using var _ = Deeper();
        E(v.Type);
        if (v.Kind != 'C' || v.Pos >= 0 || v.OtSeen) return;
        v.OtSeen = true;
        for (var i = 0; i < v.Record!.Ops.Count; i++)
            if (ConstRole(v.Record.Code, i) == 'V') OT(ValueAt((long)v.Record.Ops[i]));
    }

    void M(PNode m)
    {
        using var _ = Deeper();
        if (m.New >= 0 || m.Visiting) return;
        m.Visiting = true;
        var r = m.R;
        if (r.Code == 1) _hasString = true;
        switch (r.Code)
        {
            case 3 or 5: foreach (var o in r.Ops) if (o != 0) M(NodeAt((long)o - 1)); break;
            case 10: foreach (var o in r.Ops) M(NodeAt((long)o)); break;
            case 2: if (r.Ops.Count > 1) V(ValueAt((long)r.Ops[1])); break;
            case 1 or 4 or 6: break;
            default: throw new NotSupportedException($"metadata record {r.Code} (debug info isn't modelled)");
        }
        m.New = _nodeOrder.Count;
        _nodeOrder.Add(m);
    }

    void Enumerate()
    {
        foreach (var k in "GFA") foreach (var v in _values.Take((int)_moduleValues).Where(v => v.Kind == k)) V(v);
        var first = _valueOrder.Count;
        foreach (var g in _values.Take((int)_moduleValues).Where(v => v.Kind == 'G'))
            if (g.Record!.Ops.Count > 2 && g.Record.Ops[2] != 0) V(ValueAt((long)g.Record.Ops[2] - 1));
        foreach (var a in _values.Take((int)_moduleValues).Where(v => v.Kind == 'A'))
            if (a.Record!.Ops.Count > 1) V(ValueAt((long)a.Record.Ops[1]));
        var fns = _values.Take((int)_moduleValues).Where(v => v.Kind == 'F').ToList();
        foreach (var op in new[] { 13, 10, 14 })
            foreach (var f in fns)
                if (f.Record!.Ops.Count > op && f.Record.Ops[op] != 0) V(ValueAt((long)f.Record.Ops[op] - 1));
        if (_types.FindIndex(t => t.Code == MetadataType) is >= 0 and var md) E(md);
        foreach (var (_, node) in _namedLists) foreach (var o in node.Ops) M(NodeAt((long)o));
        foreach (var f in fns)
        {
            var ft = TypeAt((long)f.Record!.Ops[0]);
            foreach (var p in ft.Ops.Skip(2)) E((int)p);
            if (_functionBodies.FirstOrDefault(b => b.Fn == f.Record) is { } body) Walk(body);
        }
        SortConstants(_valueOrder, first, _valueOrder.Count, v => v.Uses);
        foreach (var b in _functionBodies)
        {
            b.Constants = [.. b.Constants.Where(c => c.Pos < 0)];
            SortConstants(b.Constants, 0, b.Constants.Count, c => b.Counts[c]);
        }
    }

    int LocalType(Body b, long id)
    {
        var k = id - _firstLocal;
        if (k < 0) return ValueAt(id).Type;
        var ft = TypeAt(b.FnType);
        if (k < b.Params) return (int)ft.Ops[2 + (int)k];
        k -= b.Params;
        return k < b.ResultTypes.Count ? b.ResultTypes[(int)k] : 0;   // a forward reference not reached yet: type 0 (engine quirk)
    }

    void Walk(Body b)
    {
        var attach = Child(b.Block, 16) is { } a ? Records(a).ToList() : [];
        var at = 0;
        var index = 0;
        foreach (var r in Instructions(b))
        {
            var c = r.Class!;
            var values = Enumerable.Range(0, c.Length).Where(i => c[i].Role is 'R' or 'S' or 'A').ToList();
            int TypeOfOperand(int i) => c[i].Fwd && i + 1 < c.Length && c[i + 1].Role == 'T' ? (int)c[i + 1].Id : LocalType(b, c[i].Id);
            int? result = r.Final >= 0 ? Result(r, c, values, TypeOfOperand) : null;   // the second pass gave value producers an id
            if (result is { } rt) b.ResultTypes.Add(rt);
            var isBranch = r.Code is 11 or 12;
            var label = isBranch ? Plain(Label, []) : -1;
            int? leadOperand = r.Code switch
            {
                29 when values.Count > 2 => values[2],
                12 => 1,
                44 when values.Count > 1 => values[1],
                11 when c.Length > 1 => 2,
                _ => null,
            };
            int? trailOperand = r.Code is 22 or 34 && c.Length > 3 ? 3 : null;
            void Use(int i)
            {
                var id = c[i].Id;
                if (id < _firstLocal) OT(ValueAt(id));
                else E(LocalType(b, id));
            }
            if (leadOperand is { } fo && values.Contains(fo)) Use(fo);
            if (isBranch) E(label);
            foreach (var i in values) if (i != leadOperand && i != trailOperand) Use(i);
            if (trailOperand is { } lo && values.Contains(lo)) Use(lo);
            E(result ?? Plain(Void, []));
            foreach (var i in values) if (c[i].Id >= _moduleValues && c[i].Id < _firstLocal) Collect(b, ValueAt(c[i].Id));
            for (; at < attach.Count && attach[at].Ops.Count % 2 == 1 && attach[at].Ops[0] == (ulong)index; at++)
                for (var k = 2; k < attach[at].Ops.Count; k += 2) M(NodeAt((long)attach[at].Ops[k]));
            index++;
        }
    }

    void Collect(Body b, PValue c)
    {
        using var _ = Deeper();
        if (b.Counts.TryGetValue(c, out var n)) { b.Counts[c] = n + 1; return; }
        for (var i = 0; i < c.Record!.Ops.Count; i++)
            if (ConstRole(c.Record.Code, i) == 'V' && (long)c.Record.Ops[i] is var id && id >= _moduleValues && id < _firstLocal) Collect(b, ValueAt(id));
        if (b.Counts.ContainsKey(c)) { b.Counts[c]++; return; }
        _budget?.ChargeOperands(1 + (ulong)c.Record!.Ops.Count);   // a body's own copy of the constant
        b.Counts[c] = 1;
        b.Constants.Add(c);
    }

    int Result(MRecord r, (char Role, long Id, bool Fwd)[] c, List<int> values, Func<int, int> typeOf)
    {
        int FirstValueType(int n) => values.Count > n ? typeOf(values[n]) : 0;
        int LastType() => Enumerable.Range(0, c.Length).LastOrDefault(i => c[i].Role == 'T', -1) is >= 0 and var i ? (int)c[i].Id : 0;
        switch (r.Code)
        {
            case 22 or 34:
                var ft = TypeAt(c.Length > 2 ? c[2].Id : 0);
                return ft.Code == Function && ft.Ops.Count > 1 ? (int)ft.Ops[1] : 0;
            case 43:
                var g = (int)r.Ops[1];
                var vs = values.Where(i => c[i].Role == 'R').ToList();
                for (var k = 2; k < vs.Count; k++) g = Step(g, IntegerValue(c[vs[k]].Id));
                var space = vs.Count > 0 && TypeAt(typeOf(vs[0])) is { Code: Pointer } pt && pt.Ops.Count > 1 ? pt.Ops[1] : 0;
                return space == 0 ? PointerTo(g) : Plain(Pointer, [(ulong)g, space]);
            case 26:
                var t = FirstValueType(0);
                foreach (var i in Enumerable.Range(0, c.Length).Where(i => i > (values.Count > 0 ? values[0] : 0) && c[i].Role == 'L'))
                    t = Step(t, (long)r.Ops[i]);
                return t;
            case 7 or 2 or 29 or 38 or 27: return FirstValueType(0);
            case 16 or 20 or 3: return LastType();
            case 6: return TypeAt(FirstValueType(0)) is { Code: Vector or Array } e ? (int)e.Ops[1] : 0;
            case 8: return Plain(Vector, [TypeAt(FirstValueType(2)).Ops[0], TypeAt(FirstValueType(0)).Ops[1]]);
            case 28 or 9:
                var vt = TypeAt(FirstValueType(0));
                return vt.Code == Vector ? Plain(Vector, [vt.Ops[0], (ulong)I1()]) : I1();
            case 46: return Plain(StructAnon, [0, (ulong)FirstValueType(1), (ulong)I1()]);
            case 19: return PointerTo((int)c[0].Id);
            default: return 0;   // engine quirk: any other value producer gets type 0
        }
    }

    int Step(int type, long index)
    {
        var t = TypeAt(type);
        return t.Code switch
        {
            StructAnon or StructNamed when index >= 0 && 1 + index < t.Ops.Count => (int)t.Ops[1 + (int)index],
            Array or Vector => (int)t.Ops[1],
            _ => type,
        };
    }

    long IntegerValue(long id)
    {
        if (id < _moduleValues || id >= _firstLocal) return 0;
        var r = ValueAt(id).Record!;
        if (r.Code != 4 || r.Ops.Count == 0) return 0;
        var v = r.Ops[0];
        return (v & 1) != 0 ? -(long)(v >> 1) : (long)(v >> 1);
    }

    bool IsInteger(PValue v)
    {
        var t = TypeAt(v.Type);
        return t.Code == Integer || t.Code == Vector && t.Ops.Count > 1 && TypeAt((long)t.Ops[1]).Code == Integer;
    }

    void SortConstants(List<PValue> list, int start, int end, Func<PValue, int> uses)
    {
        if (end - start < 2) return;
        var range = list.GetRange(start, end - start).Select((v, i) => (v, i))
            .OrderBy(x => Math.Max(TypeAt(x.v.Type).New, 0)).ThenByDescending(x => uses(x.v)).ThenBy(x => x.i).Select(x => x.v).ToList();
        // integers first, by a two-ended swap partition that isn't stable
        for (int lo = 0, hi = range.Count; lo < hi;)
        {
            if (IsInteger(range[lo])) lo++;
            else if (IsInteger(range[--hi])) { (range[lo], range[hi]) = (range[hi], range[lo]); lo++; }
        }
        for (var i = 0; i < range.Count; i++) list[start + i] = range[i];
        if (ReferenceEquals(list, _valueOrder)) for (var i = start; i < end; i++) list[i].Pos = i;
    }

    int TB => Bits(_types.Count + 1);

    static int Bits(long x) => x <= 1 ? 0 : 64 - System.Numerics.BitOperations.LeadingZeroCount((ulong)(x - 1));

    int NewType(long old) => TypeAt(old).New >= 0 ? TypeAt(old).New : throw new InvalidDataException("a type without a new id");

    long NewModuleValue(long old) => ValueAt(old).Pos >= 0 ? ValueAt(old).Pos : throw new InvalidDataException("a module value without a new id");

    static readonly AbbrevOp Arr = new(AbbrevKind.Array, 0), C6 = new(AbbrevKind.Char6, 0);
    static AbbrevOp Lit(ulong v) => new(AbbrevKind.Literal, v);
    static AbbrevOp Fx(int w) => new(AbbrevKind.Fixed, (ulong)w);
    static AbbrevOp Vb(int w) => new(AbbrevKind.Vbr, (ulong)w);

    static bool Char6(IEnumerable<ulong> s) => s.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_');
    static bool Seven(IEnumerable<ulong> s) => s.All(c => c < 128);

    static BitRecord Rec(uint id, uint code, IEnumerable<ulong> ops) => new(id, code, [.. ops]);

    Bitstream Output(MBlock module, MBlock typeBlock, MBlock constBlock, MBlock? nodeBlock, MBlock? kindBlock)
    {
        // types never reached follow in their current order
        foreach (var t in _types.Where(t => t.New < 0)) { t.New = _typesOut.Count; _typesOut.Add(t); }
        foreach (var n in _nodes.Where(n => n.New < 0)) { n.New = _nodeOrder.Count; _nodeOrder.Add(n); }
        var m = _valueOrder.Count;
        var tb = TB;
        var items = new List<BitItem>();
        items.AddRange(Records(module).Where(r => r.Code == 1).Select(r => Rec(3, 1, r.Ops)));
        if (Child(module, 0) is { } info)
        {
            var bi = new List<BitItem>();
            foreach (var id in info.InfoIds ?? [])
            {
                bi.Add(Rec(3, 1, [id]));
                foreach (var ab in id switch { 14 => SymbolAbbrevs, 11 => ConstAbbrevs(tb), 12 => FunctionAbbrevs(tb), _ => [] }) bi.Add(new DefineAbbrev(ab));
            }
            items.Add(new BitBlock(0, info.Width, bi));
        }
        foreach (var id in new uint[] { 10, 9 })
            if (Child(module, id) is { } pa) items.Add(Plain(pa));
        items.Add(Types(typeBlock, tb));
        items.AddRange(Records(module).Where(r => r.Code is 2 or 3).OrderBy(r => r.Code).Select(r => Rec(3, r.Code, r.Ops)));
        items.AddRange(Records(module).Where(r => r.Code is not (1 or 2 or 3 or 7 or 8) && !IsAlias(r.Code)).Select(r => Rec(3, r.Code, r.Ops)));
        var globals = Records(module).Where(r => r.Code == 7).ToList();
        if (globals.Count > 0)
        {
            var g = globals.Max(r => (long)NewType((long)r.Ops[0]));
            var align = globals.Select(r => r.Ops.Count > 4 ? r.Ops[4] : 0).Concat(Records(module).Where(r => r.Code == 8).Select(r => r.Ops.Count > 5 ? r.Ops[5] : 0)).Max();
            items.Add(new DefineAbbrev(new Abbrev([Lit(7), Fx(Bits(g + 1)), Vb(6), Vb(6), Fx(5), align == 0 ? Lit(0) : Fx(Bits((long)align + 1)), Lit(0)])));
            foreach (var r in globals)
            {
                var ops = r.Ops.ToList();
                ops[0] = (ulong)NewType((long)ops[0]);
                if (ops.Count > 2 && ops[2] != 0) ops[2] = (ulong)NewModuleValue((long)ops[2] - 1) + 1;
                items.Add(Rec(ops.Count == 6 ? 4u : 3u, 7, ops));
            }
        }
        foreach (var r in Records(module).Where(r => r.Code == 8))
        {
            var ops = r.Ops.ToList();
            ops[0] = (ulong)NewType((long)ops[0]);
            foreach (var i in new[] { 10, 13, 14 }) if (ops.Count > i && ops[i] != 0) ops[i] = (ulong)NewModuleValue((long)ops[i] - 1) + 1;
            items.Add(Rec(3, 8, ops));
        }
        foreach (var r in Records(module).Where(r => IsAlias(r.Code)))
        {
            var ops = r.Ops.ToList();
            ops[0] = (ulong)NewType((long)ops[0]);
            if (ops.Count > 1) ops[1] = (ulong)NewModuleValue((long)ops[1]);
            items.Add(Rec(3, r.Code, ops));
        }
        var constItems = new List<BitItem>
        {
            new DefineAbbrev(new Abbrev([Lit(7), Arr, Fx(Bits(m + 1))])), new DefineAbbrev(new Abbrev([Lit(8), Arr, Fx(8)])),
            new DefineAbbrev(new Abbrev([Lit(9), Arr, Fx(7)])), new DefineAbbrev(new Abbrev([Lit(9), Arr, C6])),
        };
        Constants(constItems, _valueOrder.Skip(_valueOrder.Count(v => v.Kind != 'C')).ToList(), old => NewModuleValue(old), module: true);
        items.Add(new BitBlock(11, constBlock.Width, constItems));
        if (nodeBlock != null)
        {
            var md = new List<BitItem>();
            uint next = 4, stringId = 0, nameId = 0;
            if (_hasString) { md.Add(new DefineAbbrev(new Abbrev([Lit(1), Arr, Fx(8)]))); stringId = next++; }
            if (_namedLists.Count > 0) { md.Add(new DefineAbbrev(new Abbrev([Lit(4), Arr, Fx(8)]))); nameId = next++; }
            foreach (var n in _nodeOrder)
            {
                var r = n.R;
                var ops = r.Ops.ToList();
                switch (r.Code)
                {
                    case 3 or 5: for (var i = 0; i < ops.Count; i++) if (ops[i] != 0) ops[i] = (ulong)NodeAt((long)ops[i] - 1).New + 1; break;
                    case 2: ops[0] = (ulong)NewType((long)ops[0]); ops[1] = (ulong)NewModuleValue((long)ops[1]); break;
                }
                md.Add(Rec(r.Code == 1 && _hasString ? stringId : 3, r.Code, ops));
            }
            foreach (var (nm, node) in _namedLists)
            {
                md.Add(Rec(nameId != 0 ? nameId : 3, 4, nm.Ops));
                md.Add(Rec(3, 10, node.Ops.Select(o => (ulong)NodeAt((long)o).New)));
            }
            if (md.Count > 0) items.Add(new BitBlock(15, nodeBlock.Width, md));
        }
        if (_kindRecords.Count > 0) items.Add(new BitBlock(15, (kindBlock ?? nodeBlock)!.Width, [.. _kindRecords.Select(k => Rec(3, 6, k.Ops))]));
        if (Child(module, 14) is { Elements.Count: > 0 } vst) items.Add(Symbols(vst, old => NewModuleValue(old)));
        var bi2 = 0;
        foreach (var b in _functionBodies) items.Add(FunctionBlock(b, m, tb, bi2++));
        foreach (var other in module.Elements.OfType<MBlock>().Where(b => b.Id is not (0 or 8 or 9 or 10 or 11 or 12 or 14 or 15 or 17))) items.Add(Plain(other));
        return new Bitstream(0xdec04342, [new BitBlock(8, module.Width, items)], 0);
    }

    static readonly Abbrev[] SymbolAbbrevs =
    [
        new([Fx(3), Vb(8), Arr, Fx(8)]), new([Lit(1), Vb(8), Arr, Fx(7)]), new([Lit(1), Vb(8), Arr, C6]), new([Lit(2), Vb(8), Arr, C6]),
    ];

    static Abbrev[] ConstAbbrevs(int tb) => [new([Lit(1), Fx(tb)]), new([Lit(4), Vb(8)]), new([Lit(11), Fx(4), Fx(tb), Vb(8)]), new([Lit(2)])];

    static Abbrev[] FunctionAbbrevs(int tb) =>
    [
        new([Lit(20), Vb(6), Fx(tb), Vb(4), Fx(1)]), new([Lit(2), Vb(6), Vb(6), Fx(4)]), new([Lit(2), Vb(6), Vb(6), Fx(4), Fx(7)]),
        new([Lit(3), Vb(6), Fx(tb), Fx(4)]), new([Lit(10)]), new([Lit(10), Vb(6)]), new([Lit(15)]), new([Lit(43), Fx(1), Fx(tb), Arr, Vb(6)]),
    ];

    static BitBlock Plain(MBlock b) => new(b.Id, b.Width, [.. b.Elements.Select(e => e is MBlock c ? (BitItem)Plain(c) : Rec(3, ((MRecord)e).Code, ((MRecord)e).Ops))]);

    BitBlock Types(MBlock typeBlock, int tb)
    {
        var items = new List<BitItem>
        {
            new DefineAbbrev(new Abbrev([Lit(8), Fx(tb), Lit(0)])), new DefineAbbrev(new Abbrev([Lit(21), Fx(1), Arr, Fx(tb)])),
            new DefineAbbrev(new Abbrev([Lit(18), Fx(1), Arr, Fx(tb)])), new DefineAbbrev(new Abbrev([Lit(19), Arr, C6])),
            new DefineAbbrev(new Abbrev([Lit(20), Fx(1), Arr, Fx(tb)])), new DefineAbbrev(new Abbrev([Lit(11), Vb(8), Fx(tb)])),
            Rec(3, 1, [(ulong)_typesOut.Count]),
        };
        foreach (var t in _typesOut)
        {
            if (t.Name != null) items.Add(Rec(Char6(t.Name) ? 7u : 3u, StructName, t.Name));
            var ops = t.Ops.ToList();
            foreach (var i in TypeOperands(t)) ops[i] = (ulong)NewType((long)ops[i]);
            uint id = t.Code switch
            {
                Pointer when ops.Count == 2 && ops[1] == 0 => 4,
                Function => 5,
                StructAnon => 6,
                StructNamed => 8,
                Array => 9,
                _ => 3,
            };
            items.Add(Rec(id, t.Code, ops));
        }
        return new BitBlock(17, typeBlock.Width, items);
    }

    /// <summary>A constants block's records: a SETTYPE whenever the type changes (always before the first), then each
    /// constant with its operands renumbered.</summary>
    void Constants(List<BitItem> items, List<PValue> list, Func<long, long> newValue, bool module)
    {
        var prev = -1;
        foreach (var c in list)
        {
            var nt = NewType(c.Type);
            if (nt != prev) { items.Add(Rec(4, 1, [(ulong)nt])); prev = nt; }
            var r = c.Record!;
            var ops = r.Ops.ToList();
            for (var i = 0; i < ops.Count; i++)
                switch (ConstRole(r.Code, i))
                {
                    case 'T': ops[i] = (ulong)NewType((long)ops[i]); break;
                    case 'V': ops[i] = (ulong)newValue((long)ops[i]); break;
                }
            uint id = r.Code switch
            {
                4 => 5,
                11 when ops.Count == 3 => 6,
                7 when module => 8,
                8 when module => 9,
                9 when module && Char6(ops) => 11,
                9 when module && Seven(ops) => 10,
                _ => 3,
            };
            items.Add(Rec(id, r.Code, ops));
        }
    }

    BitBlock Symbols(MBlock vst, Func<long, long> newValue) => new(14, vst.Width, [.. Records(vst).Select(r =>
    {
        var ops = r.Ops.ToList();
        if (r.Code == 1 && ops.Count > 0) ops[0] = (ulong)newValue((long)ops[0]);
        var name = ops.Skip(1).ToList();
        uint id = r.Code switch
        {
            _ when ops.Count == 0 => 3,
            1 => Char6(name) ? 6u : Seven(name) ? 5u : 4u,
            2 => Char6(name) ? 7u : 4u,
            _ => 3,
        };
        return (BitItem)Rec(id, r.Code, ops);
    })]);

    BitBlock FunctionBlock(Body b, int m, int tb, int n)
    {
        var consts = b.Constants;
        var newBase = (long)m + b.Params + consts.Count;
        var local = consts.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => (long)m + b.Params + x.i);
        long NewValue(long old)
        {
            if (old < _moduleValues) return NewModuleValue(old);
            if (old < _firstLocal)
            {
                var v = ValueAt(old);
                return local.TryGetValue(v, out var l) ? l : v.Pos >= 0 ? v.Pos : throw new InvalidDataException("a constant with no id in its body");
            }
            if (old < b.OldBase) return m + (old - _firstLocal);
            return old + (newBase - b.OldBase);
        }
        var items = new List<BitItem>();
        if (Records(b.Block).FirstOrDefault() is { Code: 1 } declare) items.Add(Rec(3, 1, declare.Ops));
        if (Child(b.Block, 11) is { } cb && consts.Count > 0)
        {
            var ci = new List<BitItem>();
            Constants(ci, consts, NewValue, module: false);
            items.Add(new BitBlock(11, cb.Width, ci));
        }
        var I = newBase;
        foreach (var r in Instructions(b))
        {
            var c = r.Class!;
            var ops = r.Ops.ToList();
            for (var i = 0; i < c.Length; i++)
            {
                var (role, id, _) = c[i];
                switch (role)
                {
                    case 'T': ops[i] = (ulong)NewType(id); break;
                    case 'A': ops[i] = (ulong)NewValue(id); break;
                    case 'R' when id < b.OldBase: ops[i] = (uint)(I - NewValue(id)); break;
                    case 'S' when id < b.OldBase:
                        var d = (int)(I - NewValue(id));
                        ops[i] = d >= 0 ? (ulong)d << 1 : ((ulong)(-(long)d) << 1) | 1;
                        break;
                }
            }
            var fwd = c.Length > 0 && c[0].Role is 'R' or 'S' or 'A' && c[0].Fwd;
            uint tag = r.Code switch
            {
                20 when !fwd && ops.Count == 4 => 4,
                2 when !fwd && ops.Count == 3 => 5,
                2 when !fwd && ops.Count == 4 => 6,
                3 when !fwd && ops.Count == 3 => 7,
                10 when ops.Count == 0 => 8,
                10 when ops.Count == 1 && !fwd => 9,
                15 => 10,
                43 => 11,
                _ => 3,
            };
            items.Add(Rec(tag, r.Code, ops));
            if (r.Origin >= 0 && r.Final >= 0) I++;
        }
        foreach (var child in b.Block.Elements.OfType<MBlock>().Where(x => x.Id != 11))
            items.Add(child.Id switch
            {
                16 => new BitBlock(16, child.Width, [.. Records(child).Select(r =>
                {
                    var ops = r.Ops.ToList();
                    for (var i = ops.Count % 2 == 1 ? 2 : 1; i < ops.Count; i += 2) ops[i] = (ulong)NodeAt((long)ops[i]).New;
                    return (BitItem)Rec(3, r.Code, ops);
                })]),
                14 => Symbols(child, NewValue),
                _ => Plain(child),
            });
        return new BitBlock(12, b.Block.Width, items);
    }
}
