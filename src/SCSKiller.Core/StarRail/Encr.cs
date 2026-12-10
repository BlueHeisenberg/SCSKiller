// Ported from AnimeStudio (https://github.com/Escartem/AnimeStudio): AnimeStudio/BundleFile.cs (the ENCR path),
// AnimeStudio/Crypto/Mr0kUtils.cs and AnimeStudio/Crypto/AES.cs.
// MIT License, Copyright (c) 2016 Radu and AnimeStudio contributors: see THIRD-PARTY-NOTICES.md.
using System.Buffers.Binary;
using System.Text;
using CUE4Parse.Compression;
using SCSKiller.Core.Genshin;
using SCSKiller.Core.Hoyo;
using SCSKiller.Core.Unity;

namespace SCSKiller.Core.StarRail;

/// <summary>Honkai: Star Rail's asset blocks (StarRail_Data\StreamingAssets\Asb\Windows\&lt;md5&gt;.block): ENCR bundles back to
/// back. An ENCR bundle is a UnityFS bundle (big-endian header, blocks info and directory combined right after it) with
/// "ENCR\0" for its signature, no Unity version strings, no data hash in the blocks info, and LZ4 (5) or Oodle (7) blocks
/// that may be Mr0k-encrypted (they start with "mr0k"). A node is a Unity 2019.4 file: a SerializedFile or its .resS.</summary>
public static class Encr
{
    public sealed record Block(long FileOffset, int Compressed, int Uncompressed, int Codec);

    public sealed class Bundle(long start, long end, IReadOnlyList<Block> blocks, IReadOnlyList<HoyoNode> nodes) : IHoyoBundle
    {
        public long Start => start;
        public long End => end;
        public IReadOnlyList<HoyoNode> Nodes => nodes;

        readonly long[] starts = Starts(blocks);
        readonly Dictionary<int, byte[]> cache = [];

        static long[] Starts(IReadOnlyList<Block> blocks)
        {
            var s = new long[blocks.Count + 1];
            for (var i = 0; i < blocks.Count; i++) s[i + 1] = s[i] + blocks[i].Uncompressed;
            return s;
        }

        /// <summary>Bytes [offset, offset + count) of the bundle's uncompressed data (short at its end).</summary>
        public byte[] Read(SafeFileHandleReader file, long offset, int count)
        {
            var result = new byte[count];
            var done = 0;
            while (done < count)
            {
                var at = offset + done;
                var i = Array.BinarySearch(starts, at);
                if (i < 0) i = ~i - 1;
                if (i < 0 || i >= blocks.Count) return result[..done];
                var data = Decoded(file, i);
                var inBlock = (int)(at - starts[i]);
                if (inBlock >= data.Length) return result[..done];
                var n = Math.Min(count - done, data.Length - inBlock);
                data.AsSpan(inBlock, n).CopyTo(result.AsSpan(done));
                done += n;
            }
            return result;
        }

        byte[] Decoded(SafeFileHandleReader file, int i)
        {
            if (cache.TryGetValue(i, out var d)) return d;
            if (cache.Count >= 16) cache.Clear();
            var b = blocks[i];
            var src = file.Read(b.FileOffset, b.Compressed);
            if (src.Length != b.Compressed) throw new InvalidDataException("block: a block past the file's end");
            return cache[i] = Decode(b.Codec, src, b.Uncompressed);
        }
    }

    static byte[] Decode(int codec, byte[] src, int uncompressed)
    {
        switch (codec)
        {
            case 0: return src;
            case 2 or 3 or 5:
                if (codec == 5 && Mr0k.Is(src)) src = Mr0k.Decrypt(src);
                return UnityFiles.Decompress(src, uncompressed, 2);
            case 6 or 7 or 9:
                if (codec == 7 && Mr0k.Is(src)) src = Mr0k.Decrypt(src);
                if (OodleHelper.Instance == null) throw new InvalidDataException(App.Codecs.NativeOodle ? App.Codecs.NoOodleDll : App.Codecs.NoNativeOodle);
                var d = new byte[uncompressed];
                if (OodleHelper.Instance.Decompress(src, d) != uncompressed) throw new InvalidDataException("block: bad Oodle block");
                return d;
            default: throw new InvalidDataException($"block: compression {codec}");
        }
    }

    static ReadOnlySpan<byte> Signature => "ENCR\0"u8;

    /// <summary>The bundle at <paramref name="pos"/>, its tables only; null when no ENCR bundle starts there.</summary>
    public static Bundle? Open(SafeFileHandleReader file, long pos)
    {
        var head = file.Read(pos, 25);
        if (head.Length < 25 || !head.AsSpan(0, 5).SequenceEqual(Signature)) return null;
        var size = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(5));
        var cbi = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(13));
        var ubi = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(17));
        var flags = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(21));
        if (size <= 25 || cbi <= 0 || ubi <= 0 || cbi > 64 << 20 || ubi > 64 << 20 || pos + size > file.Length) throw new InvalidDataException("block: bad ENCR header");
        if ((flags & 0x80) != 0) throw new InvalidDataException("block: blocks info at the end isn't supported");
        var raw = file.Read(pos + 25, cbi);
        if (raw.Length != cbi) throw new InvalidDataException("block: blocks info past the file's end");
        var bi = Decode(flags & 0x3f, raw, ubi);

        var r = 0;
        int I32() { var v = BinaryPrimitives.ReadInt32BigEndian(bi.AsSpan(r)); r += 4; return v; }
        long I64() { var v = BinaryPrimitives.ReadInt64BigEndian(bi.AsSpan(r)); r += 8; return v; }
        var blockCount = I32();
        if (blockCount < 0 || blockCount > 1 << 20) throw new InvalidDataException("block: bad block count");
        var blocks = new List<Block>(blockCount);
        long fo = pos + 25 + cbi;
        for (var i = 0; i < blockCount; i++)
        {
            int us = I32(), cs = I32();
            var fl = BinaryPrimitives.ReadUInt16BigEndian(bi.AsSpan(r));
            r += 2;
            blocks.Add(new Block(fo, cs, us, fl & 0x3f));
            fo += cs;
        }
        var nodeCount = I32();
        if (nodeCount < 0 || nodeCount > 1 << 20) throw new InvalidDataException("block: bad node count");
        var nodes = new List<HoyoNode>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            long off = I64(), sz = I64();
            r += 4;   // flags
            var end = Array.IndexOf(bi, (byte)0, r);
            if (end < 0) end = bi.Length;
            nodes.Add(new HoyoNode(Encoding.UTF8.GetString(bi, r, end - r), off, sz));
            r = end + 1;
        }
        return new Bundle(pos, pos + size, blocks, nodes);
    }

    /// <summary>Every bundle of a .block in order (tables only).</summary>
    public static IEnumerable<Bundle> Bundles(SafeFileHandleReader file)
    {
        long pos = 0;
        while (pos < file.Length)
        {
            var b = Open(file, pos);
            if (b == null || b.End <= pos) yield break;
            yield return b;
            pos = b.End;
        }
    }
}

/// <summary>Mr0k, HoYoverse's block encryption (Star Rail's keys): AES-128 decrypts two key blocks, their seed XORs up to
/// 1 KB of the payload with the block key; the plain data starts 0x14 bytes in.</summary>
public static class Mr0k
{
    public static bool Is(ReadOnlySpan<byte> data) => data.Length >= 0x94 && data[..4].SequenceEqual("mr0k"u8);

    public static byte[] Decrypt(byte[] input)
    {
        var data = (byte[])input.Clone();
        var key1 = data.AsSpan(4, 0x10).ToArray();
        var key2 = data.AsSpan(0x74, 0x10).ToArray();
        var key3 = data.AsSpan(0x84, 0x10).ToArray();
        var encrypted = Math.Min(0x10 * ((data.Length - 0x94) >> 7), 0x400);
        for (var i = 0; i < Mr0kTables.InitVector.Length; i++) key2[i] ^= Mr0kTables.InitVector[i];
        Aes.Decrypt(key1, Mr0kTables.ExpansionKey);
        Aes.Decrypt(key3, Mr0kTables.ExpansionKey);
        for (var i = 0; i < 0x10; i++) key1[i] ^= key3[i];
        key1.CopyTo(data, 0x84);
        var seed1 = BinaryPrimitives.ReadUInt64LittleEndian(key2);
        var seed2 = BinaryPrimitives.ReadUInt64LittleEndian(key3);
        var seed = seed2 ^ seed1 ^ (seed1 + (uint)data.Length - 20);
        Span<byte> s = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(s, seed);
        var block = Mr0kTables.BlockKey;
        for (var i = 0; i < encrypted; i++) data[0x94 + i] ^= (byte)(s[i % 8] ^ block[i % block.Length]);
        return data[0x14..];
    }

    /// <summary>Standard AES-128 decryption of one block with an already expanded key (176 bytes).</summary>
    static class Aes
    {
        static readonly byte[] SBox = BuildSBox();
        static readonly byte[] InvSBox = Invert(SBox);
        static readonly byte[] ShiftRowsInv = [0x00, 0x0D, 0x0A, 0x07, 0x04, 0x01, 0x0E, 0x0B, 0x08, 0x05, 0x02, 0x0F, 0x0C, 0x09, 0x06, 0x03];
        static readonly byte[] G9 = Table(9), G11 = Table(11), G13 = Table(13), G14 = Table(14);

        static int Xt(int a) => (a & 0x80) != 0 ? ((a << 1) ^ 0x1b) & 0xff : a << 1;

        static byte Mul(int a, int b)
        {
            var r = 0;
            for (; b != 0; b >>= 1, a = Xt(a))
                if ((b & 1) != 0) r ^= a;
            return (byte)r;
        }

        static byte[] Table(int k) => Enumerable.Range(0, 256).Select(a => Mul(a, k)).ToArray();

        static byte[] BuildSBox()
        {
            var s = new byte[256];
            for (var x = 0; x < 256; x++)
            {
                var inv = 0;
                if (x != 0)
                    for (var y = 1; y < 256; y++)
                        if (Mul(x, y) == 1) { inv = y; break; }
                var b = inv;
                var r = b ^ Rot(b, 1) ^ Rot(b, 2) ^ Rot(b, 3) ^ Rot(b, 4) ^ 0x63;
                s[x] = (byte)r;
            }
            return s;
            static int Rot(int v, int n) => ((v << n) | (v >> (8 - n))) & 0xff;
        }

        static byte[] Invert(byte[] s)
        {
            var inv = new byte[256];
            for (var i = 0; i < 256; i++) inv[s[i]] = (byte)i;
            return inv;
        }

        public static void Decrypt(byte[] m, byte[] keys)
        {
            var c = m[..16];
            Xor(c, keys, 0);
            for (var i = 0; i < 9; i++)
            {
                Sub(c); Shift(c); MixCols(c); Xor(c, keys, i + 1);
            }
            Sub(c); Shift(c); Xor(c, keys, 10);
            c.CopyTo(m, 0);
        }

        static void Xor(byte[] s, byte[] keys, int round)
        {
            for (var i = 0; i < 16; i++) s[i] ^= keys[i + round * 16];
        }

        static void Sub(byte[] s)
        {
            for (var i = 0; i < 16; i++) s[i] = InvSBox[s[i]];
        }

        static void Shift(byte[] s)
        {
            var t = (byte[])s.Clone();
            for (var i = 0; i < 16; i++) s[i] = t[ShiftRowsInv[i]];
        }

        static void MixCols(byte[] s)
        {
            for (var o = 0; o < 16; o += 4)
            {
                byte a0 = s[o], a1 = s[o + 1], a2 = s[o + 2], a3 = s[o + 3];
                s[o] = (byte)(G14[a0] ^ G9[a3] ^ G13[a2] ^ G11[a1]);
                s[o + 1] = (byte)(G14[a1] ^ G9[a0] ^ G13[a3] ^ G11[a2]);
                s[o + 2] = (byte)(G14[a2] ^ G9[a1] ^ G13[a0] ^ G11[a3]);
                s[o + 3] = (byte)(G14[a3] ^ G9[a2] ^ G13[a1] ^ G11[a0]);
            }
        }
    }
}
