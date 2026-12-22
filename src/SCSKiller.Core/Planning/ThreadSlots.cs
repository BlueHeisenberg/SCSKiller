using static SCSKiller.Core.Planning.PsoDb;

namespace SCSKiller.Core.Planning;

/// <summary>The recorded shader-extension slots set for a thread that a compile takes. A recorder without
/// <see cref="NvState.KnownSlot"/> also took values for them that no shader declares, several per pipeline, so they count only
/// where a game's pipelines of one kind (graphics, compute, ray tracing) agree on one (<see cref="NvState.Agreed"/>). Else each is
/// none, its options kept, or left out where the pipeline has a record there whose slot counts: the last one is applied. NVIDIA
/// only: other drivers don't look at the state.
/// This PC's are judged among themselves from <see cref="OwnDecide"/> on, with the downloads' below it,
/// the downloads' always among themselves.</summary>
public sealed class ThreadSlots
{
    public const int OwnDecide = 50;

    // each record whose thread slots don't count -> whether it has another slot that does
    readonly Dictionary<string, bool> _own, _shared;

    readonly List<NvState> _gone;
    ILookup<string, string>? _keys;

    ThreadSlots(Dictionary<string, bool> own, Dictionary<string, bool> shared, List<NvState> gone) => (_own, _shared, _gone) = (own, shared, gone);

    /// <summary>Each record whose thread slots don't count -> the keys of those states: a compile that took one put the record's
    /// item on record by it. The union takes unknown options off a download's: both keys.</summary>
    public ILookup<string, string> Keys => _keys ??= _gone.Select(n => n.ToRec()).SelectMany(r => new[] { r.Key, App.Community.KnownOptions(r).Key }.Select(k => (NvState.Parse(r).Target, k)))
        .Distinct().ToLookup(x => x.Target, x => x.k, StringComparer.Ordinal);

    /// <summary>Null when every recorded slot counts.</summary>
    public static ThreadSlots? Of(string own, IReadOnlyList<string> downloads, bool nvidia)
    {
        if (!nvidia) return null;
        var ((mine, known), (theirs, knownShared)) = (Slots(File.Exists(own) ? Read(own) : []), Slots(downloads.Where(File.Exists).SelectMany(f => Read(f))));
        var (ownOut, sharedOut) = (new Dictionary<string, bool>(StringComparer.Ordinal), new Dictionary<string, bool>(StringComparer.Ordinal));
        var gone = new List<NvState>();
        foreach (var kind in Enum.GetValues<Kind>())
        {
            var (m, t) = (mine[kind].ToList(), theirs[kind].ToList());
            if (NvState.Agreed(m.Count >= OwnDecide ? m : m.Concat(t)) == null)
                foreach (var n in m)
                {
                    ownOut[n.Target] = known.Contains(n.Target);
                    gone.Add(n);
                }
            if (NvState.Agreed(t) == null)
                foreach (var n in t)
                {
                    sharedOut[n.Target] = knownShared.Contains(n.Target);
                    gone.Add(n);
                }
        }
        return gone.Count > 0 ? new(ownOut, sharedOut, gone) : null;
    }

    /// <summary>This PC's records as a compile takes them.</summary>
    public IEnumerable<Rec> Own(IEnumerable<Rec> records) => Taken(records, _own);

    /// <summary>The downloads' records as a compile takes them.</summary>
    public IEnumerable<Rec> Shared(IEnumerable<Rec> records) => Taken(records, _shared);

    static IEnumerable<Rec> Taken(IEnumerable<Rec> records, Dictionary<string, bool> left)
    {
        foreach (var r in records)
            if (r.Tag != 'N' || r.Payload.Length != NvState.Size || NvState.Parse(r) is var n && !(n.UnsureSlot && left.ContainsKey(n.Target))) yield return r;
            else if (!left[n.Target]) yield return (n with { Slot = uint.MaxValue, Space = 0 }).ToRec();
    }

    enum Kind { Graphics, Compute, RayTracing }

    static (ILookup<Kind, NvState> Unsure, HashSet<string> Known) Slots(IEnumerable<Rec> records)
    {
        var (kinds, states, known) = (new Dictionary<string, Kind>(StringComparer.Ordinal), new HashSet<NvState>(), new HashSet<string>(StringComparer.Ordinal));
        foreach (var r in records)
            if (r.Tag == 'N' && r.Payload.Length == NvState.Size)
            {
                if (NvState.Parse(r) is var n && n.UnsureSlot) states.Add(n);
                else if (!n.Wild) known.Add(n.Target);
            }
            else if (r.Tag == 'C' || r.Tag == 'S' && IsCompute(r)) kinds[r.Key] = Kind.Compute;
            else if (IsStateObject(r.Tag)) kinds[r.Key] = Kind.RayTracing;
        return (states.ToLookup(n => kinds.GetValueOrDefault(n.Target)), known);
    }

    static bool IsCompute(Rec r)
    {
        try { return StreamParts(r).Any(x => x.Type == (uint)Stage.Compute); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException or KeyNotFoundException) { return false; }
    }
}
