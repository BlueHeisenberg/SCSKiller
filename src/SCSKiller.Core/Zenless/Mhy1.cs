// Ported from AnimeStudio (https://github.com/Escartem/AnimeStudio): AnimeStudio/MhyFile.cs (the ZZZ path) and
// AnimeStudio/EndianBinaryReader.cs (ReadMhyInt, ReadMhyUInt, ReadMhyString).
// MIT License, Copyright (c) 2016 Radu and AnimeStudio contributors: see THIRD-PARTY-NOTICES.md.
using System.Buffers.Binary;
using System.Text;
using CUE4Parse.Compression;
using SCSKiller.Core.Genshin;
using SCSKiller.Core.Hoyo;
using SCSKiller.Core.Unity;
using static SCSKiller.Core.Zenless.Mhy1Tables;

namespace SCSKiller.Core.Zenless;

/// <summary>Zenless Zone Zero's asset blocks (ZenlessZoneZero_Data\StreamingAssets\Blocks\*.blk): mhy1 bundles back to back,
/// zero bytes between them. A bundle: "mhy1", u32 blocks-info size, the blocks info, then the blocks. The blocks info and each
/// block are scrambled on their first 128 bytes ("mhynewec" inside once descrambled); the blocks info holds, from byte 48, its
/// uncompressed size and then its compressed bytes (the directory first, then the blocks); a block's compressed bytes start
/// at 28. Oodle when the blocks info's compressed bytes start with 0x8C (for every block), LZ4 otherwise. Integers in the
/// tables are HoYoverse's byte-shuffled 6- and 7-byte forms; a node's path takes 0x105 bytes.</summary>
public static class Mhy1
{
    static ReadOnlySpan<byte> Magic => "mhy1"u8;

    public sealed class Bundle(long start, long end, bool oodle, IReadOnlyList<(long FileOffset, int Compressed, int Uncompressed)> blocks,
        IReadOnlyList<HoyoNode> nodes) : IHoyoBundle
    {
        public long Start => start;
        public long End => end;
        public IReadOnlyList<HoyoNode> Nodes => nodes;

        readonly long[] starts = Starts(blocks);
        readonly Dictionary<int, byte[]> cache = [];

        static long[] Starts(IReadOnlyList<(long, int, int Uncompressed)> blocks)
        {
            var s = new long[blocks.Count + 1];
            for (var i = 0; i < blocks.Count; i++) s[i + 1] = s[i] + blocks[i].Uncompressed;
            return s;
        }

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
            var (fo, cs, us) = blocks[i];
            var src = file.Read(fo, cs);
            if (src.Length != cs || cs < 0x1c) throw new InvalidDataException("blk: bad block");
            Descramble(src, 8);
            return cache[i] = Decompress(src.AsSpan(28), us, oodle);
        }
    }

    static byte[] Decompress(ReadOnlySpan<byte> src, int size, bool oodle)
    {
        if (!oodle) return UnityFiles.Decompress(src.ToArray(), size, 2);
        if (OodleHelper.Instance == null) throw new InvalidDataException(App.Codecs.NativeOodle ? App.Codecs.NoOodleDll : App.Codecs.NoNativeOodle);
        var d = new byte[size];
        if (OodleHelper.Instance.Decompress(src, d) != size) throw new InvalidDataException("blk: bad Oodle block");
        return d;
    }

    /// <summary>The bundle at <paramref name="pos"/>, its tables only; null when no mhy1 bundle starts there.</summary>
    public static Bundle? Open(SafeFileHandleReader file, long pos)
    {
        var head = file.Read(pos, 8);
        if (head.Length < 8 || !head.AsSpan(0, 4).SequenceEqual(Magic)) return null;
        var cbi = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
        if (cbi < 56 || cbi > 64 << 20) throw new InvalidDataException("blk: bad mhy1 header");
        var bi = file.Read(pos + 8, cbi);
        if (bi.Length != cbi) throw new InvalidDataException("blk: blocks info past the file's end");
        Descramble(bi, 28);
        var us = (int)MhyUInt(bi, 48);
        var oodle = bi[55] == 0x8C;
        var info = Decompress(bi.AsSpan(55), us, oodle);

        var p = 0;
        var nodeCount = MhyInt(info, p);
        p += 6;
        if (nodeCount < 0 || nodeCount > 1 << 20) throw new InvalidDataException("blk: bad node count");
        var nodes = new List<HoyoNode>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            var end = Array.IndexOf(info, (byte)0, p);
            if (end < 0 || p + 0x105 + 14 > info.Length) throw new InvalidDataException("blk: bad node");
            var name = Encoding.UTF8.GetString(info, p, end - p);
            p += 0x105 + 1;   // the path's field, the serialized-file flag
            var off = MhyInt(info, p);
            p += 6;
            var size = MhyUInt(info, p);
            p += 7;
            nodes.Add(new HoyoNode(name, off, size));
        }
        var blockCount = MhyInt(info, p);
        p += 6;
        if (blockCount < 0 || blockCount > 1 << 20 || p + 13L * blockCount > info.Length) throw new InvalidDataException("blk: bad block count");
        var blocks = new List<(long, int, int)>(blockCount);
        long fo = pos + 8 + cbi;
        for (var i = 0; i < blockCount; i++)
        {
            var cs = MhyInt(info, p);
            p += 6;
            var bus = (int)MhyUInt(info, p);
            p += 7;
            blocks.Add((fo, cs, bus));
            fo += cs;
        }
        return new Bundle(pos, fo, oodle, blocks, nodes);
    }

    /// <summary>Every bundle of a .blk in order (tables only), skipping the zero bytes between them.</summary>
    public static IEnumerable<Bundle> Bundles(SafeFileHandleReader file)
    {
        long pos = 0;
        while (pos < file.Length)
        {
            var peek = file.Read(pos, (int)Math.Min(64, file.Length - pos));
            var z = 0;
            while (z < peek.Length && peek[z] == 0) z++;
            if (z > 0) { pos += z; continue; }
            var b = Open(file, pos);
            if (b == null || b.End <= pos) yield break;
            yield return b;
            pos = b.End;
        }
    }

    static int MhyInt(byte[] b, int p) => b[p + 2] | b[p + 4] << 8 | b[p] << 16 | b[p + 5] << 24;
    static uint MhyUInt(byte[] b, int p) => (uint)(b[p + 1] | b[p + 6] << 8 | b[p + 3] << 16 | b[p + 2] << 24);

    static int GfMul(int a, int b) => a == 0 || b == 0 ? 0 : Blb3Tables.GF256Exp[(Blb3Tables.GF256Log[a] + Blb3Tables.GF256Log[b]) % 0xFF];

    static void Chunk(Span<byte> input)
    {
        Span<byte> v = stackalloc byte[16];
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 16; j++)
            {
                int k = ShiftRow[(2 - i) * 0x10 + j], idx = j % 8;
                v[j] = (byte)(Key[idx] ^ SBox[(j % 4 * 0x100) | GfMul(Mul[idx], input[k % 16])]);
            }
            v.CopyTo(input);
        }
    }

    /// <summary>In place on the first 128 bytes; <paramref name="entry"/> 28 for the blocks info, 8 for a block.</summary>
    static void Descramble(byte[] buf, int entry)
    {
        var size = Math.Min(buf.Length, 128);
        var rounded = (entry + 0xF) / 0x10 * 0x10;
        Chunk(buf.AsSpan(4, 16));
        if (!buf.AsSpan(4, 8).SequenceEqual("mhynewec"u8)) throw new InvalidDataException("blk: not an mhy1 block");
        if (size <= 35) return;
        Chunk(buf.AsSpan(20, 16));
        using (var aes = System.Security.Cryptography.Aes.Create())
        {
            aes.Key = buf[..16];
            var data = aes.EncryptEcb(buf.AsSpan(20, 16), System.Security.Cryptography.PaddingMode.None);
            data.CopyTo(buf, 20);
            for (var i = 0; i < 4; i++) buf[i] ^= data[i];
        }
        Rc4(buf.AsSpan(20 + rounded, size - (20 + rounded)), buf.AsSpan(20, 8).ToArray(), buf.AsSpan(28, 8).ToArray());
    }

    static void Rc4(Span<byte> data, byte[] key, byte[] op)
    {
        Span<byte> s = stackalloc byte[256], t = stackalloc byte[256];
        RC4Key.CopyTo(s);
        for (var n = 0; n < 256; n++) t[n] = key[n % key.Length];
        int i, j = 0;
        for (i = 0; i < 256; i++)
        {
            j = (j + s[i] + t[i]) % 256;
            (s[i], s[j]) = (s[j], s[i]);
        }
        i = j = 0;
        for (var it = 0; it < data.Length; it++)
        {
            i = (i + 1) % 256;
            j = (j + s[i]) % 256;
            (s[i], s[j]) = (s[j], s[i]);
            var k = s[(s[j] + s[i]) % 256];
            switch (op[i % op.Length] % 3)
            {
                case 0: data[it] ^= k; break;
                case 1: data[it] -= k; break;
                default: data[it] += k; break;
            }
        }
    }
}
