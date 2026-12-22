using static SCSKiller.Core.Planning.PsoDb;

namespace SCSKiller.Core.App;

/// <summary>What complete warms created since the last full one (<see cref="File"/> in the game's folder), so that a
/// recompile on the same driver, exe and plan settings, its cache intact, replays only the rest (ScsKiller.FullReplayReason).
/// An item is a pipeline, a state object or a plan item ('G' 'C' 'S' 'R' 'A' 'P'), keyed by the key of its last 'N' record
/// when it has one that counts (NvState.LastKeys: the NVAPI state is in NVIDIA's key, Planner.PlanInputs keys it so), else by
/// its own. D3D11 items
/// ('1' '2' '3') go on record only where the caller of <see cref="Created"/> says so (ScsKiller.D3D11OnRecord).</summary>
public static class CompiledItems
{
    public const string File = "compiled.keys";

    static ReadOnlySpan<byte> Magic => "SCSKCMP1"u8;

    static bool IsItem(char tag) => tag is 'G' or 'C' or 'S' or 'P' || IsStateObject(tag) || IsD3D11(tag);

    static bool IsD3D11(char tag) => tag is '1' or '2' or '3';

    /// <summary>The items of a warm's work dbs it created: all but those a <see cref="Recordings.FailedFile"/> names, and
    /// those before scskiller_warm's item <paramref name="from"/> (its --start: a resumed warm's last part) or from item
    /// <paramref name="to"/> on (a stopped warm's first unfinished one). <paramref name="psosOnly"/>: no state objects and no
    /// D3D11 items. <paramref name="d3d11"/>: the D3D11 items too.
    /// <paramref name="nvidia"/>, here and below: the GPU's driver keys on the NVAPI state (<see cref="NvState.LastKeys"/>).</summary>
    public static HashSet<string> Created(IReadOnlyList<string> dbs, IEnumerable<string> failed, long from = 0, long to = long.MaxValue, bool psosOnly = false,
        bool d3d11 = false, bool nvidia = true)
    {
        var notCreated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in failed.Where(System.IO.File.Exists))
            foreach (var k in System.IO.File.ReadAllBytes(f).Chunk(20).Where(c => c.Length == 20)) notCreated.Add(Convert.ToHexStringLower(k));
        var existing = dbs.Where(System.IO.File.Exists).ToList();
        var nv = NvState.LastKeys(existing.SelectMany(db => Read(db)), nvidia);
        // the proxy's item numbers: each record key once in file order, then the plan items ('P'), then those behind a
        // LateMark, then D3D11's; a db ends at a zero tag for it (a zero-filled tail)
        var (recs, plans, items11) = (new HashSet<string>(StringComparer.Ordinal), 0L, 0L);
        var late = new HashSet<string>(StringComparer.Ordinal);
        var behind = false;
        var items = new List<(string Key, long At, char Kind)>();
        foreach (var r in existing.SelectMany(db => Read(db).TakeWhile(r => r.Tag != '\0').Where(r => r.Tag != 'B')))
            if (r.Tag is 'N' or 'W' or 'D') continue;
            else if (r.Tag == LateMark) behind = true;
            else if (IsD3D11(r.Tag)) { if (d3d11 && !psosOnly) items.Add((r.Key, items11, '1')); items11++; }
            else if (r.Tag == 'P') items.Add((r.Key, plans++, 'P'));
            else if (behind) { if (!recs.Contains(r.Key) && late.Add(r.Key)) items.Add((r.Key, late.Count - 1, 'K')); }
            else if (recs.Add(r.Key) && IsItem(r.Tag) && !(psosOnly && IsStateObject(r.Tag))) items.Add((r.Key, recs.Count - 1, 'G'));
        return items.Where(x => (x.At + x.Kind switch { 'P' => recs.Count, 'K' => recs.Count + plans, '1' => recs.Count + plans + late.Count, _ => 0 }) is var at && at >= from && at < to && !notCreated.Contains(x.Key))
            .Select(x => nv.GetValueOrDefault(x.Key, x.Key)).ToHashSet();
    }

    public static HashSet<string>? Load(string path)
    {
        try
        {
            var b = System.IO.File.ReadAllBytes(path);
            if (b.Length < Magic.Length || !b.AsSpan(0, Magic.Length).SequenceEqual(Magic) || (b.Length - Magic.Length) % 20 != 0) return null;
            return b[Magic.Length..].Chunk(20).Select(Convert.ToHexStringLower).ToHashSet();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static byte[] Bytes(IEnumerable<string> keys)
    {
        using var m = new MemoryStream();
        m.Write(Magic);
        foreach (var k in keys.Order(StringComparer.Ordinal)) m.Write(Convert.FromHexString(k));
        return m.ToArray();
    }

    /// <summary>Rewrites a warm's work dbs (scskiller.db, then scskiller_gen.db) without the items <paramref name="compiled"/>
    /// holds, but those a kept item needs: the base and collections of a state object (the warm creates them first) and a
    /// plan item's template. Everything else stays. Returns how many items were left out. <paramref name="held"/> gets the
    /// keys of <paramref name="compiled"/> the dbs hold, left out or not. A compiled item whose record key <paramref name="again"/>
    /// holds stays, the keys it is on record by added to <paramref name="redone"/>.
    /// <paramref name="moved"/> gets the key of each item on record by earlier ones (<see cref="NvState.EarlierKeys"/>) -> those, for the
    /// caller to <see cref="Move"/>: the 'N' that tells an earlier one may be gone from the next download.
    /// <paramref name="oldSlots"/> gets the keys an item is on record by only from before its slot stopped counting
    /// (<paramref name="slotKeys"/>, <see cref="ThreadSlots.Keys"/>), held too: the item is compiled again, so they can go.</summary>
    public static long? LeaveOut(IReadOnlyList<string> dbs, IReadOnlySet<string> compiled, ISet<string>? held = null, IReadOnlySet<string>? again = null,
        ISet<string>? redone = null, IProgress<string>? log = null, Func<string, long?>? freeBytes = null, IDictionary<string, List<string>>? moved = null, bool nvidia = true,
        ILookup<string, string>? slotKeys = null, ISet<string>? oldSlots = null)
    {
        var nv = NvRecords(dbs);
        return LeaveOut(dbs, nv, Compiled(nv, compiled, held, again, redone, moved, nvidia, slotKeys, oldSlots), log, freeBytes, nvidia);
    }

    /// <summary>Puts each item on record by its key in place of its earlier ones, which would else count as in no plan once their
    /// 'N' is gone.</summary>
    public static void Move(HashSet<string> compiled, IDictionary<string, List<string>> moved)
    {
        compiled.ExceptWith(moved.Values.SelectMany(k => k));
        compiled.UnionWith(moved.Keys);
    }

    static List<Rec> NvRecords(IEnumerable<string> dbs) => [.. dbs.Where(System.IO.File.Exists).SelectMany(db => Read(db).Where(r => r.Tag == 'N'))];

    static Func<Rec, string, bool> Compiled(IEnumerable<Rec> records, IReadOnlySet<string> compiled, ISet<string>? held, IReadOnlySet<string>? again, ISet<string>? redone, IDictionary<string, List<string>>? moved, bool nvidia,
        ILookup<string, string>? slotKeys, ISet<string>? oldSlots)
    {
        var earlier = NvState.EarlierKeys(records, compiled, nvidia);
        return (r, key) =>
        {
            var by = OnRecord(compiled, earlier, key);
            held?.UnionWith(by);
            foreach (var k in OldSlots(compiled, slotKeys, r.Key).Except(by))
            {
                held?.Add(k);
                oldSlots?.Add(k);
            }
            if (by.Count == 0) return false;
            if (again?.Contains(r.Key) == true) { redone?.UnionWith(by); return false; }
            if (moved != null && earlier.TryGetValue(key, out var had)) moved[key] = had;
            return true;
        };
    }

    static IEnumerable<string> OldSlots(IReadOnlySet<string> compiled, ILookup<string, string>? slotKeys, string record) => slotKeys?[record].Where(compiled.Contains) ?? [];

    /// <summary>The keys <paramref name="compiled"/> holds an item by: its <paramref name="key"/> and those it had for the same
    /// state (<see cref="NvState.EarlierKeys"/>).</summary>
    static List<string> OnRecord(IReadOnlySet<string> compiled, Dictionary<string, List<string>> earlier, string key) =>
        [.. compiled.Contains(key) ? [key] : Array.Empty<string>(), .. earlier.TryGetValue(key, out var had) ? had : []];

    /// <summary>The records <see cref="LeaveOut(IReadOnlyList{string}, IReadOnlySet{string}, ISet{string}?, IReadOnlySet{string}?, ISet{string}?)"/>
    /// takes out of work dbs holding <paramref name="records"/>, in the proxy's order, and how many items that is.</summary>
    internal static (HashSet<string> Dropped, long Items) LeftOut(IReadOnlyList<Rec> records, IReadOnlySet<string> compiled, ISet<string> held, IReadOnlySet<string> again, ISet<string> redone,
        IDictionary<string, List<string>> moved, bool nvidia, ILookup<string, string>? slotKeys, ISet<string> oldSlots)
    {
        var (dropped, items) = Dropped(records, records, Compiled(records, compiled, held, again, redone, moved, nvidia, slotKeys, oldSlots), nvidia);
        return (dropped, items);
    }

    /// <summary>About what <see cref="LeaveOut(IReadOnlyList{string}, IReadOnlySet{string}, ISet{string}?, IReadOnlySet{string}?, ISet{string}?)"/>
    /// gives on the work dbs of <paramref name="recording"/> and <paramref name="planFile"/>, read before they are written: how many
    /// keys of <paramref name="compiled"/> they would hold, and of those how many <paramref name="again"/> compiles again.
    /// <paramref name="has"/>: a blob of the plan's the install holds, as Planner.Materialize drops what names none. Null for a
    /// plan with ray tracing collections to synthesize: their keys come from the libraries' bytes, so only the work dbs tell.
    /// Otherwise it may hold more than the work dbs do, never less. <paramref name="slotKeys"/>: as <see cref="LeaveOut(IReadOnlyList{string}, IReadOnlySet{string}, ISet{string}?, IReadOnlySet{string}?, ISet{string}?)"/>'s.</summary>
    public static (int Held, int Redone)? WouldHold(IEnumerable<Rec> recording, string planFile, IReadOnlySet<string> compiled, IReadOnlySet<string> again, Func<string, bool> has, bool nvidia = true, ILookup<string, string>? slotKeys = null)
    {
        var plan = Planning.Planner.PlanBody(planFile).Select(r => r.Tag == 'M' ? Planning.MiddlewarePacks.Unwrap(r).Entry : r).ToList();
        if (plan.Any(r => r.Tag is 'Y' or 'H')) return null;
        var blobs = new HashSet<string>();
        var records = new List<Rec>();
        foreach (var r in recording.Concat(plan))
            if (r.Tag == 'B') blobs.Add(Hex(r.Payload.AsSpan(0, 20)));
            else records.Add(r);
        blobs.UnionWith(Planning.Rehydrate.References(records).Where(has));   // what's pulled from the install
        bool Whole(Rec r) => Planning.Rehydrate.References([r]).IsSubsetOf(blobs);
        // a template stays while a kept item uses it, whatever its own stages lack
        var templates = records.Where(r => r.Tag == 'P' && Whole(r)).Select(r => ParseItem(r.Payload).Template).ToHashSet();
        var (nv, earlier) = (NvState.LastKeys(records, nvidia), NvState.EarlierKeys(records, compiled, nvidia));
        var (held, redone) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        var kept = new HashSet<string>(StringComparer.Ordinal);   // in file order: a state object goes with what it builds on
        foreach (var r in records.Where(r => IsItem(r.Tag)))
            if (r.Key is var own && (templates.Contains(own) || Whole(r)) && (!IsStateObject(r.Tag) || ParseStateObject(r).Depends.All(kept.Contains)))
            {
                kept.Add(own);
                var key = nv.GetValueOrDefault(own, own);
                var by = OnRecord(compiled, earlier, key);
                held.UnionWith(OldSlots(compiled, slotKeys, own));
                if (by.Count == 0) continue;
                held.UnionWith(by);
                if (again.Contains(own)) redone.UnionWith(by);
            }
        return (held.Count, redone.Count);
    }

    /// <summary>Rewrites a warm's work dbs to their ray tracing items (ScsKiller.CompileRtOnly): the state objects, the PSOs
    /// and plan items with a shader that traces rays inline (SFI0's RayQuery flag), and what they need. D3D11 items go too.
    /// Returns how many items were left out.</summary>
    public static long? KeepRayTracing(IReadOnlyList<string> dbs, IProgress<string>? log = null)
    {
        var existing = dbs.Where(System.IO.File.Exists).ToList();
        var rayQuery = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in existing.SelectMany(db => Read(db).Where(r => r.Tag == 'B')))
            if (r.Payload.Length > 20 && Carved.Dxbc.InlineRayTracing(r.Payload.AsSpan(20))) rayQuery.Add(Hex(r.Payload.AsSpan(0, 20)));
        // a PSO's stages that trace rays inline: a plan item on it traces them unless it replaces those stages
        var traced = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var r in existing.SelectMany(db => Read(db).Where(r => r.Tag is 'G' or 'C' or 'S')))
            try { if (Parse(r).Stages.Where(s => rayQuery.Contains(s.Value)).Select(s => s.Key).ToList() is { Count: > 0 } st) traced[r.Key] = st; }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or KeyNotFoundException or IndexOutOfRangeException) { }
        bool Traces(Rec r)
        {
            if (IsStateObject(r.Tag)) return true;
            if (r.Tag != 'P') return traced.ContainsKey(r.Key);
            try
            {
                var (template, _, stages) = ParseItem(r.Payload);
                return stages.Values.Any(rayQuery.Contains) || traced.TryGetValue(template, out var st) && st.Any(s => !stages.ContainsKey(s));
            }
            catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException) { return true; }   // kept as LeaveOut keeps one it can't parse
        }
        return LeaveOut(dbs, [], (r, _) => !Traces(r), log, null);
    }

    /// <summary>Rewrites the work dbs without the items <paramref name="drop"/> (the record, its key as <see cref="NvState.LastKeys"/>
    /// maps it) picks, but those a kept item needs. Every db's copy is written before one replaces its db. Null when the drive
    /// has no room for a copy (its db's length and a margin of a tenth, at least 1 GB, by <paramref name="freeBytes"/>, or a
    /// write that finds the disk full): the dbs stay as they were and the caller replays every item.</summary>
    static long? LeaveOut(IReadOnlyList<string> dbs, List<Rec> nvRecords, Func<Rec, string, bool> drop, IProgress<string>? log, Func<string, long?>? freeBytes, bool nvidia = true)
    {
        var existing = dbs.Where(System.IO.File.Exists).ToList();
        var (dropped, count) = Dropped(nvRecords, existing.SelectMany(db => Read(db)), drop, nvidia);
        if (dropped.Count == 0) return 0;
        var tmps = new List<string>();
        try
        {
            try
            {
                foreach (var db in existing)
                {
                    var length = new FileInfo(db).Length;
                    var need = length + Math.Max(1L << 30, length / 10);
                    if ((freeBytes ?? D3DSCache.FreeBytes)(db) is { } free && free < need)
                    {
                        log?.Report(FormattableString.Invariant($"{Path.GetFileName(db)}: no room to leave out what was compiled, {need >> 20:N0} MB needed and {free >> 20:N0} MB free: every pipeline is replayed"));
                        return null;
                    }
                    tmps.Add(db + ".tmp");
                    using var f = new BufferedStream(System.IO.File.Create(tmps[^1]), 1 << 20);
                    foreach (var r in Read(db))
                        if (!(IsItem(r.Tag) && dropped.Contains(r.Key))) Write(f, r.Tag, r.Payload);
                }
            }
            catch (IOException e) when (IoErrors.DiskFull(e))
            {
                log?.Report($"{Path.GetFileName(tmps[^1])}: no room to leave out what was compiled ({e.Message}): every pipeline is replayed");
                return null;
            }
            // outside the catch: once a db is replaced, a skip would replay a db without its left-out items
            for (var i = 0; i < existing.Count; i++) System.IO.File.Move(tmps[i], existing[i], true);
            return count;
        }
        finally { foreach (var tmp in tmps) System.IO.File.Delete(tmp); }
    }

    static (HashSet<string> Dropped, long Items) Dropped(IEnumerable<Rec> nvRecords, IEnumerable<Rec> records, Func<Rec, string, bool> drop, bool nvidia)
    {
        var items = new List<(string Key, bool Compiled, List<string> Needs)>();
        var nv = NvState.LastKeys(nvRecords, nvidia);
        foreach (var r in records)
            if (IsItem(r.Tag) && Needs(r) is var needs)
            {
                var done = drop(r, nv.GetValueOrDefault(r.Key, r.Key));
                items.Add((r.Key, needs != null && done, needs ?? []));
            }
        // what an item needs comes before it in the files: one pass from the end
        var needed = new HashSet<string>(StringComparer.Ordinal);
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        for (var i = items.Count - 1; i >= 0; i--)
            if (items[i].Compiled && !needed.Contains(items[i].Key)) dropped.Add(items[i].Key);
            else needed.UnionWith(items[i].Needs);
        return (dropped, items.Count(x => dropped.Contains(x.Key)));
    }

    /// <summary>The records an item is created on; null when it doesn't parse (it is then never left out).</summary>
    static List<string>? Needs(Rec r)
    {
        try { return r.Tag == 'P' ? [ParseItem(r.Payload).Template] : IsStateObject(r.Tag) ? ParseStateObject(r).Depends : []; }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException) { return null; }
    }
}
