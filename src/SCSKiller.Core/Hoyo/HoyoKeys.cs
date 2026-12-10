using System.Text.Json;
using SCSKiller.Core.App;

namespace SCSKiller.Core.Hoyo;

/// <summary>The HoYoverse asset keys: the game-specific tables of Genshin Impact's Blb3, Honkai: Star Rail's Mr0k and Zenless
/// Zone Zero's mhy1 ciphers. None ships with SCSKiller: they are read from &lt;data&gt;\hoyoverse-keys.json, which the game
/// page's "Set HoYoverse keys" writes (<see cref="Save"/>, from the key file the user picks) or the user puts there, and
/// "Remove HoYoverse keys", shown only while that file is there, deletes. One file serves the three games: keys set from one game's page also open the others. Each section is optional, and a section whose tables don't have their lengths is left
/// out. Without a game's section its encrypted asset files aren't read: only its loose files are, and the log says why.
/// Wrong or outdated keys don't open the files (each format checks its own header once decrypted), so the reader reports them
/// as unreadable. The file is read again whenever its size or write time changes.
/// <code>
/// {
///   "blb3": { "rc4Key": "hex", "sBox": "hex", "shiftRow": "hex", "key": "hex", "mul": "hex" },
///   "mr0k": { "blockKey": "hex", "expansionKey": "hex", "initVector": "hex" },
///   "mhy1": { "rc4Key": "hex", "sBox": "hex", "shiftRow": "hex", "key": "hex", "mul": "hex" }
/// }
/// </code>
/// Hex may hold spaces and line breaks.</summary>
public static class HoyoKeys
{
    public const string FileName = "hoyoverse-keys.json";

    /// <summary>Genshin Impact's Blb3 tables (and Zenless Zone Zero's mhy1, which has the same shape).</summary>
    public sealed record Scramble(byte[] RC4Key, byte[] SBox, byte[] ShiftRow, byte[] Key, byte[] Mul);

    /// <summary>Honkai: Star Rail's Mr0k tables.</summary>
    public sealed record Mr0k(byte[] BlockKey, byte[] ExpansionKey, byte[] InitVector);

    sealed record Set(Scramble? Blb3, Mr0k? Mr0k, Scramble? Mhy1, string Stamp, string Note);

    public const string Blb3Section = "blb3", Mr0kSection = "mr0k", Mhy1Section = "mhy1";

    /// <summary>The section a HoYoverse game's asset files need, by its exe; null for any other game.</summary>
    public static string? SectionOf(Game game) => Path.GetFileName(game.ExePath).ToLowerInvariant() switch
    {
        "genshinimpact.exe" or "yuanshen.exe" => Blb3Section,
        "starrail.exe" => Mr0kSection,
        "zenlesszonezero.exe" => Mhy1Section,
        _ => null,
    };

    /// <summary>Whether the key file holds a usable <paramref name="section"/> (reads it again if it changed).</summary>
    public static bool Has(string section)
    {
        var set = Refresh();
        return section switch { Blb3Section => set.Blb3 != null, Mr0kSection => set.Mr0k != null, Mhy1Section => set.Mhy1 != null, _ => false };
    }

    /// <summary>Whether there is a key file to remove.</summary>
    public static bool Exists => File.Exists(FilePath);

    /// <summary>The game page's note when a HoYoverse game's section is missing (EngineInfo.KeyMissing).</summary>
    public const string KeysForFullCoverage = "needs the HoYoverse keys for full coverage";

    static readonly Lock gate = new();
    static string? dir;
    static volatile Set current = new(null, null, null, "", "");

    /// <summary>Where the keys are looked for: the data folder (set by the readers' constructors).</summary>
    public static void Use(string? dataDir)
    {
        lock (gate) dir = dataDir ?? AppStore.DefaultDir;
        Refresh();
    }

    public static string FilePath => Path.Combine(dir ?? AppStore.DefaultDir, FileName);

    /// <summary>The keys as last read (no file access: the decryptors read these per block). <see cref="Stamp"/>, which the
    /// readers ask for before indexing or reading, reads the file again when it changed.</summary>
    public static Scramble? Blb3 => current.Blb3;
    public static Mr0k? Mr0kKeys => current.Mr0k;
    public static Scramble? Mhy1 => current.Mhy1;

    /// <summary>The key file's size and write time ("none" without it), after reading it again if it changed: part of the
    /// readers' index stamps, so adding, changing or removing it indexes the games again.</summary>
    public static string Stamp => Refresh().Stamp;

    /// <summary>What was wrong with the file, if anything (a missing file is not wrong).</summary>
    public static string Note => current.Note;

    /// <summary>The line the readers log when a game's section isn't there.</summary>
    public static string Missing(string game, string section) =>
        $"{game}: no '{section}' keys in {FilePath}{(Note.Length > 0 ? $" ({Note})" : "")}: its encrypted asset files are skipped, only loose files are read";

    public static void Reload() => Refresh();

    static Set Refresh()
    {
        var path = FilePath;
        var info = new FileInfo(path);
        var stamp = info.Exists ? $"{info.Length}|{info.LastWriteTimeUtc.Ticks}" : "none";
        var set = current;
        if (set.Stamp == stamp) return set;
        lock (gate)
        {
            if (current.Stamp == stamp) return current;
            return current = info.Exists ? Read(path, stamp) : new Set(null, null, null, stamp, "");
        }
    }

    static Set Read(string path, string stamp)
    {
        try { return Parse(File.ReadAllBytes(path)) with { Stamp = stamp }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new Set(null, null, null, stamp, $"unreadable: {e.Message}"); }
    }

    static Set Parse(byte[] json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var notes = new List<string>();
            var blb3 = ScrambleOf(doc.RootElement, "blb3", notes);
            var mhy1 = ScrambleOf(doc.RootElement, "mhy1", notes);
            Mr0k? mr0k = null;
            if (Section(doc.RootElement, "mr0k") is { } m
                && Hex(m, "blockKey", 1024, "mr0k", notes) is { } bk && Hex(m, "expansionKey", 176, "mr0k", notes) is { } ek
                && Hex(m, "initVector", 16, "mr0k", notes) is { } iv)
                mr0k = new Mr0k(bk, ek, iv);
            return new Set(blb3, mr0k, mhy1, "", string.Join("; ", notes));
        }
        catch (JsonException e) { return new Set(null, null, null, "", $"not a key file: {e.Message}"); }
    }

    /// <summary>Stores the keys in <paramref name="json"/> (a key file's text): its usable sections replace the stored ones,
    /// the stored others stay, so a file with one game's keys doesn't drop the other games'. Returns the previous file's bytes
    /// (null: there was none), for <see cref="Restore"/> when the new keys don't open the game; or why nothing was stored.</summary>
    public static (bool Stored, byte[]? Previous, string? Why) Save(string json)
    {
        var given = Parse(System.Text.Encoding.UTF8.GetBytes(json));
        if (given is { Blb3: null, Mr0k: null, Mhy1: null })
            return (false, null, given.Note.Length > 0 ? given.Note : "no blb3, mr0k or mhy1 keys in it");
        lock (gate)
        {
            var path = FilePath;
            var previous = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var old = previous != null ? Parse(previous) : new Set(null, null, null, "", "");
            var (blb3, mr0k, mhy1) = (given.Blb3 ?? old.Blb3, given.Mr0k ?? old.Mr0k, given.Mhy1 ?? old.Mhy1);
            static string H(byte[] b) => Convert.ToHexString(b);
            var doc = new Dictionary<string, Dictionary<string, string>>();
            if (blb3 != null) doc[Blb3Section] = ScrambleJson(blb3);
            if (mr0k != null) doc[Mr0kSection] = new() { ["blockKey"] = H(mr0k.BlockKey), ["expansionKey"] = H(mr0k.ExpansionKey), ["initVector"] = H(mr0k.InitVector) };
            if (mhy1 != null) doc[Mhy1Section] = ScrambleJson(mhy1);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AppStore.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(doc, new JsonSerializerOptions { WriteIndented = true }), ownerOnly: true);
            current = current with { Stamp = "" };   // read again
            return (true, previous, given.Note.Length > 0 ? given.Note : null);
        }
        static Dictionary<string, string> ScrambleJson(Scramble k) => new()
        {
            ["rc4Key"] = Convert.ToHexString(k.RC4Key), ["sBox"] = Convert.ToHexString(k.SBox), ["shiftRow"] = Convert.ToHexString(k.ShiftRow),
            ["key"] = Convert.ToHexString(k.Key), ["mul"] = Convert.ToHexString(k.Mul),
        };
    }

    /// <summary>Puts back the key file <see cref="Save"/> replaced (null: deletes it).</summary>
    public static void Restore(byte[]? previous)
    {
        lock (gate)
        {
            if (previous != null) AppStore.WriteAtomic(FilePath, previous, ownerOnly: true);
            else File.Delete(FilePath);
            current = current with { Stamp = "" };
        }
    }

    /// <summary>Deletes the key file: no HoYoverse game's asset files open until keys are set again.</summary>
    public static void Remove() => Restore(null);

    static Scramble? ScrambleOf(JsonElement root, string name, List<string> notes) =>
        Section(root, name) is { } s
        && Hex(s, "rc4Key", 256, name, notes) is { } rc4 && Hex(s, "sBox", 1024, name, notes) is { } sbox
        && Hex(s, "shiftRow", 48, name, notes) is { } shift && Hex(s, "key", 8, name, notes) is { } key
        && Hex(s, "mul", 8, name, notes) is { } mul
            ? new Scramble(rc4, sbox, shift, key, mul) : null;

    static JsonElement? Section(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.Object ? s : null;

    static byte[]? Hex(JsonElement section, string name, int length, string sectionName, List<string> notes)
    {
        if (!section.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) { notes.Add($"{sectionName}.{name} missing"); return null; }
        var text = string.Concat(v.GetString()!.Where(c => !char.IsWhiteSpace(c)));
        byte[] bytes;
        try { bytes = Convert.FromHexString(text); }
        catch (FormatException) { notes.Add($"{sectionName}.{name} isn't hex"); return null; }
        if (bytes.Length != length) { notes.Add($"{sectionName}.{name} is {bytes.Length} bytes, not {length}"); return null; }
        return bytes;
    }
}
