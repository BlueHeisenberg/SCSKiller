using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SCSKiller.Core.App;

namespace SCSKiller.Core.Unity;

/// <summary>The tables that unseal HoYoverse's bundles, and the unsealing: "Blb\x03" (Genshin Impact) and "mhy1" (Zenless
/// Zone Zero) in .blk files, and the "mr0k" blocks of "ENCR" bundles (Honkai: Star Rail) in .block files. Nothing is shipped: the tables come from AnimeStudio, the community tool that publishes
/// them, pinned to a commit and a SHA-256 like <see cref="FromSoft.SoulsKeys"/>, and are kept only locally, in
/// games\&lt;id&gt;\hoyo.keys, never in plans, logs or anything shared. Only the start of a bundle's
/// info and of each block is sealed.</summary>
public sealed class HoyoKeys
{
    /// <summary>AnimeStudio's AnimeStudio/Crypto/CryptoHelper.cs at commit 76234e9f (2026-11-14).</summary>
    public const string Url = "https://raw.githubusercontent.com/Escartem/AnimeStudio/76234e9f6f5a839504f41f9612719529fe2309a5/AnimeStudio/Crypto/CryptoHelper.cs";
    public const string UrlSha256 = "68d3169d9d0bce93c1a70b858ac0843136fb197a426cb040ab9e5f85f0b0688d";

    public const int Sealed = 128;

    static readonly (string Name, int Size)[] Names =
        [("Blb3AESSBox", 256), ("Blb3AESShift", 16), ("Blb3RC4Key", 256), ("Blb3SBox", 1024), ("Blb3ShiftRow", 48), ("Blb3Key", 8), ("Blb3Mul", 8),
         ("GISBox", 1024), ("GIMhyShiftRow", 48), ("GIMhyKey", 8), ("GIMhyMul", 8),
         ("Mr0kExpansionKey", 176), ("Mr0kInitVector", 16), ("Mr0kBlockKey", 1024)];

    /// <summary>The last step's tables: a substitution, three byte orders, and what each byte is multiplied by and XORed with.</summary>
    sealed record Scramble(byte[] Box, byte[] ShiftRow, byte[] Key, byte[] Mul);

    readonly byte[][] tables;
    readonly byte[] aesBox, aesShift, rc4, mr0kSchedule, mr0kVector, mr0kPad;
    readonly Scramble blb, mhy;

    HoyoKeys(byte[][] t)
    {
        (tables, aesBox, aesShift, rc4, blb, mhy) = (t, t[0], t[1], t[2], new(t[3], t[4], t[5], t[6]), new(t[7], t[8], t[9], t[10]));
        (mr0kSchedule, mr0kVector, mr0kPad) = (t[11], t[12], t[13]);
    }

    static HoyoKeys? Of(IEnumerable<byte[]?> tables)
    {
        var t = tables.ToArray();
        return t.Length == Names.Length && t.Zip(Names).All(p => p.First?.Length == p.Second.Size)
            && new[] { t[1], t[4], t[8] }.All(order => order!.All(b => b < 16)) ? new HoyoKeys(t!) : null;
    }

    /// <summary>The tables in the published C# source; null when one is missing or has another size.</summary>
    public static HoyoKeys? Parse(string source) => Of(Names.Select(t =>
        Regex.Match(source, $@"\b{t.Name}\s*=\s*new byte\[\d*\]\s*\{{([^}}]*)\}}") is { Success: true } m
            ? Regex.Matches(m.Groups[1].Value, "0x([0-9a-fA-F]{1,2})").Select(x => Convert.ToByte(x.Groups[1].Value, 16)).ToArray() : null));

    public static string KeyFile(string dataDir, Game g) => Path.Combine(new AppStore(dataDir).GameDir(g.Id), "hoyo.keys");

    /// <summary>The stored tables, else the pinned download's, stored; null when neither can be had (tried again at the next detect).</summary>
    public static HoyoKeys? Get(string dataDir, Game g, Func<string, byte[]?>? download = null, string pinned = UrlSha256, IProgress<string>? log = null)
    {
        var file = KeyFile(dataDir, g);
        try { if (File.Exists(file) && Of(File.ReadAllLines(file).Select(Convert.FromHexString)) is { } stored) return stored; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { }
        if (Download.Pinned(download, Url, pinned, log) is not { } got || Parse(Encoding.UTF8.GetString(got)) is not { } k) return null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllLines(file + ".tmp", k.tables.Select(Convert.ToHexString));
            File.Move(file + ".tmp", file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // not kept: downloaded again next time
        return k;
    }

    /// <summary>Unseals a Blb bundle's <paramref name="data"/> (its info or one block) in place; <paramref name="schedule"/> is
    /// <see cref="Schedule"/> of the bundle's 16-byte <paramref name="seed"/>.</summary>
    public void Unseal(ReadOnlySpan<byte> seed, byte[] schedule, Span<byte> data)
    {
        var b = data[..Math.Min(Sealed, data.Length)];
        for (var i = 0; i < Math.Min(16, b.Length); i++) b[i] ^= seed[i];
        if (b.Length < 16) return;
        Rounds(b[..16], schedule);
        if (b.Length > 16) Stream(b[16..], b[..8], b[8..16]);
        Unscramble(b[..16], blb);
    }

    /// <summary>Unseals an mhy1 bundle's info (<paramref name="entry"/> 28) or block (8) in place. It becomes 4 bytes, "mhynewec",
    /// 4 bytes, 16 more, then <paramref name="entry"/> bytes of header before the payload (from <see cref="MhyPayload"/>).</summary>
    public void UnsealMhy(Span<byte> data, int entry)
    {
        var b = data[..Math.Min(Sealed, data.Length)];
        if (b.Length < 20) throw new InvalidDataException("mhy1 data too short");
        Unscramble(b.Slice(4, 16), mhy);
        if (!b.Slice(4, 8).SequenceEqual("mhynewec"u8)) throw new InvalidDataException("mhy1 data that doesn't unseal");
        if (b.Length < 36) return;
        Unscramble(b.Slice(20, 16), mhy);
        using (var aes = Aes.Create())
        {
            aes.Key = b[..16].ToArray();
            aes.EncryptEcb(b.Slice(20, 16), PaddingMode.None).CopyTo(b[20..]);
        }
        for (var i = 0; i < 4; i++) b[i] ^= b[20 + i];
        var from = 20 + (entry + 15) / 16 * 16;
        if (b.Length > from) Stream(b[from..], b.Slice(20, 8), b.Slice(28, 8));
    }

    public static int MhyPayload(int entry) => 20 + entry;

    /// <summary>AES-128's key expansion but for two things: the key bytes are permuted first (stored row by row), and each
    /// substitution is XORed with its input.</summary>
    public byte[] Schedule(ReadOnlySpan<byte> seed)
    {
        var k = new byte[176];
        for (var i = 0; i < 16; i++) k[i] = seed[aesShift[i]];
        byte S(int at) => (byte)(aesBox[k[at]] ^ k[at]);
        var rcon = 1;
        for (var at = 16; at < 176; at += 16)
        {
            for (var row = 0; row < 4; row++)
                k[at + 4 * row] = (byte)(S(at - 16 + 4 * ((row + 1) % 4) + 3) ^ k[at - 16 + 4 * row] ^ (row == 0 ? rcon : 0));
            for (var col = 1; col < 4; col++)
                for (var row = 0; row < 4; row++)
                    k[at + 4 * row + col] = (byte)(k[at + 4 * row + col - 1] ^ k[at - 16 + 4 * row + col]);
            rcon = Double(rcon);
        }
        return k;
    }

    static int Double(int x) => (x << 1 ^ ((x & 0x80) != 0 ? 0x11B : 0)) & 0xFF;

    /// <summary>AES-128 encryption with that schedule and substitution.</summary>
    void Rounds(Span<byte> s, byte[] schedule)
    {
        Span<byte> t = stackalloc byte[16];
        for (var round = 0; round <= 10; round++)
        {
            if (round > 0)
            {
                for (var i = 0; i < 16; i++) t[i] = (byte)(aesBox[s[(i * 5) & 15]] ^ s[(i * 5) & 15]);   // substitute + shift rows
                if (round < 10)
                    for (var c = 0; c < 16; c += 4)
                    {
                        var all = t[c] ^ t[c + 1] ^ t[c + 2] ^ t[c + 3];
                        for (var i = 0; i < 4; i++) s[c + i] = (byte)(t[c + i] ^ all ^ Double(t[c + i] ^ t[c + (i + 1) % 4]));
                    }
                else t.CopyTo(s);
            }
            for (var c = 0; c < 4; c++)
                for (var row = 0; row < 4; row++) s[4 * c + row] ^= schedule[16 * round + 4 * row + c];
        }
    }

    /// <summary>The compressed bytes of a block that starts "mr0k"; another block as it is.</summary>
    public byte[] UnsealMr0k(byte[] data)
    {
        const int header = 0x14, from = 0x94, most = 0x400;
        if (!data.AsSpan().StartsWith("mr0k"u8)) return data;
        if (data.Length < from) throw new InvalidDataException("mr0k data too short");
        byte[] a = data[4..0x14], b = data[0x74..0x84], c = data[0x84..0x94];
        for (var i = 0; i < 16; i++) b[i] ^= mr0kVector[i];
        InverseAes(a);
        InverseAes(c);
        for (var i = 0; i < 16; i++) data[0x84 + i] = (byte)(a[i] ^ c[i]);
        var seed = BinaryPrimitives.ReadUInt64LittleEndian(b);
        seed = BinaryPrimitives.ReadUInt64LittleEndian(c) ^ seed ^ unchecked(seed + (ulong)data.Length - 20);
        for (int i = 0, n = Math.Min(16 * ((data.Length - from) >> 7), most); i < n; i++)
            data[from + i] ^= (byte)((byte)(seed >> 8 * (i & 7)) ^ mr0kPad[i]);
        return data[header..];
    }

    static readonly byte[] InverseBox = MakeInverseBox();

    static byte[] MakeInverseBox()
    {
        var inverse = new byte[256];
        for (var x = 0; x < 256; x++)
        {
            var y = 1;   // x^254, its inverse in the field (0 for 0)
            for (var i = 0; i < 254; i++) y = Multiply(y, x);
            inverse[(y ^ Turn(y, 1) ^ Turn(y, 2) ^ Turn(y, 3) ^ Turn(y, 4) ^ 0x63) & 0xFF] = (byte)x;
        }
        return inverse;
        static int Turn(int v, int by) => (v << by | v >> (8 - by)) & 0xFF;
    }

    /// <summary>AES-128 decryption (the equivalent inverse cipher) with the game's round keys, which no AES key expands to.</summary>
    void InverseAes(Span<byte> s)
    {
        Span<byte> t = stackalloc byte[16];
        for (var i = 0; i < 16; i++) s[i] ^= mr0kSchedule[i];
        for (var round = 1; round <= 10; round++)
        {
            for (var i = 0; i < 16; i++) t[i] = InverseBox[s[(i * 13) & 15]];   // shift rows back + substitute
            for (var c = 0; c < 16; c += 4)
                for (var i = 0; i < 4; i++)
                    s[c + i] = (byte)(mr0kSchedule[16 * round + c + i] ^ (round == 10 ? t[c + i]
                        : Multiply(t[c + i], 14) ^ Multiply(t[c + (i + 1) % 4], 11) ^ Multiply(t[c + (i + 2) % 4], 13) ^ Multiply(t[c + (i + 3) % 4], 9)));
        }
    }

    /// <summary>RC4 from a starting state of the game's own; <paramref name="apply"/> picks how each output byte is applied.</summary>
    void Stream(Span<byte> b, ReadOnlySpan<byte> key, ReadOnlySpan<byte> apply)
    {
        Span<byte> s = stackalloc byte[256];
        rc4.CopyTo(s);
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i & 7]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }
        for (int n = 0, i = 0, j = 0; n < b.Length; n++)
        {
            i = (i + 1) & 0xFF;
            j = (j + s[i]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
            var k = s[(s[i] + s[j]) & 0xFF];
            b[n] = (apply[i & 7] % 3) switch { 0 => (byte)(b[n] ^ k), 1 => (byte)(b[n] - k), _ => (byte)(b[n] + k) };
        }
    }

    static void Unscramble(Span<byte> b, Scramble by)
    {
        Span<byte> t = stackalloc byte[16];
        for (var pass = 2; pass >= 0; pass--)
        {
            for (var j = 0; j < 16; j++) t[j] = (byte)(by.Key[j & 7] ^ by.Box[(j & 3) << 8 | Multiply(by.Mul[j & 7], b[by.ShiftRow[16 * pass + j]])]);
            t.CopyTo(b);
        }
    }

    /// <summary>Multiplication in AES's field, GF(2^8).</summary>
    static int Multiply(int a, int b)
    {
        var p = 0;
        for (; b != 0; b >>= 1, a = Double(a)) if ((b & 1) != 0) p ^= a;
        return p;
    }
}
