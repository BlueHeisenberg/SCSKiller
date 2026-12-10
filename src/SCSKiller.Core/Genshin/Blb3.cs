// Ported from AnimeStudio (https://github.com/Escartem/AnimeStudio): AnimeStudio/BlbFile.cs and AnimeStudio/Crypto/BlbUtils.cs.
// MIT License, Copyright (c) 2016 Radu and AnimeStudio contributors: see THIRD-PARTY-NOTICES.md.
using System.Buffers.Binary;
using System.Text;
using CUE4Parse.Compression;
using SCSKiller.Core.Unity;
using static SCSKiller.Core.Genshin.Blb3Tables;

namespace SCSKiller.Core.Genshin;

/// <summary>Genshin Impact's asset blocks (StreamingAssets\AssetBundles\blocks\NN\*.blk): each .blk is Blb3 bundles back to
/// back. A bundle: "Blb\x03", u32 header size, u32, 16 bytes of key material, then the encrypted header (block and node
/// tables), then the blocks (none, LZ4 or Oodle), each encrypted on its first 128 bytes. A node is a Unity file: a
/// SerializedFile (format 17, Unity 2017.4) or its .resS.
/// Read only what's asked: <see cref="Bundle.Read"/> decodes just the blocks a range spans.</summary>
public static class Blb3
{
    public static ReadOnlySpan<byte> Magic => "Blb\x03"u8;

    public sealed record Node(string Path, long Offset, long Size);

    /// <param name="FileOffset">where the block's bytes start in the .blk</param>
    /// <param name="Codec">0 none, 2/3 LZ4, 6/7/9 Oodle</param>
    public sealed record Block(long FileOffset, int Compressed, int Uncompressed, int Codec);

    /// <summary>One bundle's tables. <paramref name="End"/>: the .blk offset right after its last block (the next bundle's).</summary>
    public sealed class Bundle(long start, long end, byte[] key, int blockSize, IReadOnlyList<Block> blocks, IReadOnlyList<Node> nodes)
    {
        public long Start => start;
        public long End => end;
        public IReadOnlyList<Node> Nodes => nodes;

        readonly Dictionary<int, byte[]> cache = [];   // decoded blocks, while this bundle is read

        /// <summary>Bytes [offset, offset + count) of the bundle's uncompressed data (short at its end).</summary>
        public byte[] Read(SafeFileHandleReader file, long offset, int count)
        {
            var result = new byte[count];
            var done = 0;
            while (done < count)
            {
                var at = offset + done;
                var i = (int)(at / blockSize);
                if (i >= blocks.Count) return result[..done];
                var data = Decoded(file, i);
                var inBlock = (int)(at - (long)i * blockSize);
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
            if (src.Length != b.Compressed) throw new InvalidDataException("blk: a block past the file's end");
            switch (b.Codec)
            {
                case 0:
                    Decrypt(key, src);
                    d = src;
                    break;
                case 2 or 3:
                    Decrypt(key, src);
                    d = UnityFiles.Decompress(src, b.Uncompressed, 2);
                    break;
                case 6 or 7 or 9:
                    if (src.Length > 6) Decrypt(key, src);
                    if (OodleHelper.Instance == null) throw new InvalidDataException(App.Codecs.NativeOodle ? App.Codecs.NoOodleDll : App.Codecs.NoNativeOodle);
                    d = new byte[b.Uncompressed];
                    if (OodleHelper.Instance.Decompress(src, d) != b.Uncompressed) throw new InvalidDataException("blk: bad Oodle block");
                    break;
                default: throw new InvalidDataException($"blk: compression {b.Codec}");
            }
            return cache[i] = d;
        }
    }

    /// <summary>The bundle at <paramref name="pos"/>, its tables only; null when no Blb3 bundle starts there.</summary>
    public static Bundle? Open(SafeFileHandleReader file, long pos)
    {
        var head = file.Read(pos, 28);
        if (head.Length < 28 || !head.AsSpan(0, 4).SequenceEqual(Magic)) return null;
        var size = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
        if (size <= 0 || size > 64 << 20) throw new InvalidDataException("blk: bad header size");
        var key = head[12..28];
        var h = file.Read(pos + 28, size);
        if (h.Length != size) throw new InvalidDataException("blk: header past the file's end");
        Decrypt(key, h);

        var r = 0;
        int I32() { var v = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(r)); r += 4; return v; }
        long I64() { var v = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(r)); r += 8; return v; }
        I32();                         // total size
        var last = I32();              // the last block's uncompressed size
        r += 4;
        I32(); I32();                  // blob offset, size
        int codec = h[r++], blockSize = 1 << h[r++];
        r = (r + 3) & ~3;
        int blockCount = I32(), nodeCount = I32();
        long at = r; var blocksAt = at + I64();
        at = r; var nodesAt = at + I64();
        at = r; I64();                 // flags (which nodes are serialized files): not needed, every node is tried
        if (blockCount < 0 || nodeCount < 0 || blockCount > 1 << 20 || nodeCount > 1 << 20) throw new InvalidDataException("blk: bad table sizes");

        r = (int)blocksAt;
        var blocks = new List<Block>(blockCount);
        long fo = pos + 28 + size;
        uint prev = 0;
        for (var i = 0; i < blockCount; i++)
        {
            var cum = (uint)I32();
            var cs = (int)(cum - prev);
            prev = cum;
            var us = i == blockCount - 1 ? last : blockSize;
            blocks.Add(new Block(fo, cs, us, i == 0 ? codec : cs == us ? 0 : codec));
            fo += cs;
        }
        r = (int)nodesAt;
        var nodes = new List<Node>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            long off = I32(), sz = I32();
            at = r;
            var nameAt = (int)(at + I64());
            var end = Array.IndexOf(h, (byte)0, nameAt);
            nodes.Add(new Node(Encoding.UTF8.GetString(h, nameAt, (end < 0 ? h.Length : end) - nameAt), off, sz));
        }
        return new Bundle(pos, fo, key, blockSize, blocks, nodes);
    }

    /// <summary>Every bundle of a .blk in order (tables only).</summary>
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

    /// <summary>In place, on the first 128 bytes: XOR with the key, a modified AES round on the first 16, a modified RC4 on
    /// the rest, then the first 16 descrambled.</summary>
    public static void Decrypt(byte[] key, Span<byte> buffer)
    {
        buffer = buffer[..Math.Min(128, buffer.Length)];
        var count = Math.Min(buffer.Length, key.Length);
        for (var i = 0; i < count; i++) buffer[i] ^= key[i];
        if (buffer.Length < 16) return;
        Aes.Encrypt(buffer[..16].ToArray(), key).CopyTo(buffer);
        if (buffer.Length > 16) Rc4(buffer);
        Descramble(buffer[..16]);
    }

    static int GfMul(int a, int b) => a == 0 || b == 0 ? 0 : GF256Exp[(GF256Log[a] + GF256Log[b]) % 0xFF];

    static void Descramble(Span<byte> buf)
    {
        Span<byte> v = stackalloc byte[buf.Length];
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < buf.Length; j++)
            {
                int k = ShiftRow[(2 - i) * 0x10 + j], idx = j % 8;
                v[j] = (byte)(Key[idx] ^ SBox[(j % 4 * 0x100) | GfMul(Mul[idx], buf[k % buf.Length])]);
            }
            v.CopyTo(buf);
        }
    }

    static void Rc4(Span<byte> buf)
    {
        Span<byte> s = stackalloc byte[256], t = stackalloc byte[256];
        RC4Key.CopyTo(s);
        for (var n = 0; n < 256; n += 2)
        {
            t[n] = buf[n & 6];
            t[n + 1] = buf[(n + 1) & 7];
        }
        int i, j = 0;
        for (i = 0; i < 256; i++)
        {
            j = (j + s[i] + t[i]) % 256;
            (s[i], s[j]) = (s[j], s[i]);
        }
        i = j = 0;
        for (var it = 0; it < buf.Length - 0x10; it++)
        {
            i = (i + 1) % 256;
            j = (j + s[i]) % 256;
            (s[i], s[j]) = (s[j], s[i]);
            var k = s[(s[j] + s[i]) % 256];
            ref var b = ref buf[it + 0x10];
            switch (buf[(i % 8) + 8] % 3)
            {
                case 0: b ^= k; break;
                case 1: b -= k; break;
                default: b += k; break;
            }
        }
    }

    /// <summary>HoYoverse's AES variant: its own S-box (XORed in, not substituted), key schedule and key byte order.</summary>
    static class Aes
    {
        static readonly byte[] ShiftRowsTable = [0, 5, 10, 15, 4, 9, 14, 3, 8, 13, 2, 7, 12, 1, 6, 11];
        static readonly byte[] Power = [0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1b, 0x36];
        static readonly byte[] G2 = Enumerable.Range(0, 256).Select(a => (byte)Xt(a)).ToArray();
        static readonly byte[] G3 = Enumerable.Range(0, 256).Select(a => (byte)(Xt(a) ^ a)).ToArray();

        static int Xt(int a) => (a & 0x80) != 0 ? ((a << 1) ^ 0x1b) & 0xff : a << 1;

        static byte[] Expand(byte[] key)
        {
            var S = AESSBox;
            var k = new byte[176];
            for (var i = 0; i < 16; i++) k[i] = key[AESShift[i]];
            var o = 0x1f;
            for (var round = 0; round < 10; round++)
            {
                var a = S[k[o - 0x14]];
                var b = S[k[o - 0x10]];
                var c = (byte)(S[k[o - 0x18]] ^ k[o - 0x18] ^ Power[round] ^ k[o - 0x1f]);
                var d = S[k[o - 0x1c]];
                k[o - 0xf] = c;
                var t = (byte)(a ^ k[o - 0x14] ^ k[o - 0x1b]); k[o - 0xb] = t;
                a = (byte)(b ^ k[o - 0x10] ^ k[o - 0x17]); k[o - 7] = a;
                b = (byte)(d ^ k[o - 0x1c] ^ k[o - 0x13]); k[o - 3] = b;
                c = (byte)(c ^ k[o - 0x1e]); k[o - 0xe] = c;
                t = (byte)(t ^ k[o - 0x1a]); k[o - 10] = t;
                a = (byte)(a ^ k[o - 0x16]); k[o - 6] = a;
                b = (byte)(b ^ k[o - 0x12]); k[o - 2] = b;
                c = (byte)(c ^ k[o - 0x1d]); k[o - 0xd] = c;
                t = (byte)(t ^ k[o - 0x19]); k[o - 9] = t;
                a = (byte)(a ^ k[o - 0x15]); k[o - 5] = a;
                b = (byte)(b ^ k[o - 0x11]); k[o - 1] = b;
                k[o - 0xc] = (byte)(c ^ k[o - 0x1c]);
                k[o - 8] = (byte)(t ^ k[o - 0x18]);
                k[o - 4] = (byte)(a ^ k[o - 0x14]);
                k[o] = (byte)(b ^ k[o - 0x10]);
                o += 0x10;
            }
            return k;
        }

        public static byte[] Encrypt(byte[] m, byte[] key)
        {
            var keys = Expand(key);
            var c = m[..16];
            XorRoundKey(c, keys, 0);
            for (var i = 0; i < 9; i++)
            {
                SubBytes(c); ShiftRows(c); MixCols(c); XorRoundKey(c, keys, i + 1);
            }
            SubBytes(c); ShiftRows(c); XorRoundKey(c, keys, 10);
            return c;
        }

        static void SubBytes(byte[] a)
        {
            for (var i = 0; i < a.Length; i++) a[i] ^= AESSBox[a[i]];
        }

        static void XorRoundKey(byte[] s, byte[] keys, int round)
        {
            for (var i = 0; i < 4; i++)
                for (var j = 0; j < 4; j++)
                    s[i * 4 + j] ^= keys[i + j * 4 + round * 16];
        }

        static void ShiftRows(byte[] s)
        {
            var t = (byte[])s.Clone();
            for (var i = 0; i < 16; i++) s[i] = t[ShiftRowsTable[i]];
        }

        static void MixCols(byte[] s)
        {
            for (var off = 0; off < 16; off += 4)
            {
                byte a0 = s[off], a1 = s[off + 1], a2 = s[off + 2], a3 = s[off + 3];
                s[off] = (byte)(G2[a0] ^ G3[a1] ^ a2 ^ a3);
                s[off + 1] = (byte)(G2[a1] ^ G3[a2] ^ a3 ^ a0);
                s[off + 2] = (byte)(G2[a2] ^ G3[a3] ^ a0 ^ a1);
                s[off + 3] = (byte)(G2[a3] ^ G3[a0] ^ a1 ^ a2);
            }
        }
    }
}

/// <summary>Random-access reads of one file (shared read, the game may be running), short at its end.</summary>
public sealed class SafeFileHandleReader : IDisposable
{
    readonly Microsoft.Win32.SafeHandles.SafeFileHandle handle;
    public long Length { get; }

    public SafeFileHandleReader(string path)
    {
        handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Length = RandomAccess.GetLength(handle);
    }

    public byte[] Read(long offset, int count)
    {
        var b = new byte[Math.Max(0, Math.Min(count, Length - offset))];
        var n = 0;
        while (n < b.Length)
        {
            var r = RandomAccess.Read(handle, b.AsSpan(n), offset + n);
            if (r <= 0) break;
            n += r;
        }
        return n == b.Length ? b : b[..n];
    }

    public void Dispose() => handle.Dispose();
}
