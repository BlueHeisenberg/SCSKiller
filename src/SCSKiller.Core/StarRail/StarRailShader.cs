using System.Buffers.Binary;
using SCSKiller.Core.Carved;

namespace SCSKiller.Core.StarRail;

/// <summary>Star Rail's Shader object (Unity 2019.4, HoYoverse's layout): instead of Unity's per-platform offsets / lengths
/// and one LZ4 blob, it ends with platforms[] then one ShaderPlatformInfos per platform:
///   u32[] SubProgramInfoOffsets, u32[] SubProgramInfoLengths, u8[] SubProgramInfoBlob, u8[] CompressDictionary (aligned),
///   u32[] SubProgramCodeOffsets, u32[] CodeCompressedLengths, u32[] CodeDecompressedLengths, u64[] CompressMask,
///   u8[] CompressedCodeBlob (aligned)
/// Sub-program k's code is the blob's [offset, offset + compressed) slice, LZ4 (with the dictionary, when there's one)
/// when bit k of the mask is set, else stored as is; it holds the program's DXBC container. Layout as AnimeStudio reads it
/// (Classes/Shader.cs, MIT); the code blob's compression was worked out against the game's files.
/// The tail is found by scanning for a platforms[] count followed by as many consistent platform infos: the serialized
/// form before it (passes, keywords) isn't parsed. Only containers whose checksum holds are returned.</summary>
public static class StarRailShader
{
    const int D3D11 = 4;   // ShaderCompilerPlatform.kShaderCompPlatformD3D11

    public sealed record PlatformInfo(int Platform, byte[] Dictionary, uint[] Offsets, uint[] Compressed, uint[] Decompressed, ulong[] Mask, byte[] Blob);

    /// <summary>The D3D11 DXBC containers of a Star Rail Shader object; empty when its tail isn't found.</summary>
    public static List<byte[]> Programs(byte[] obj)
    {
        var result = new List<byte[]>();
        if (Platforms(obj) is not { } infos) return result;
        foreach (var p in infos.Where(p => p.Platform == D3D11))
            for (var k = 0; k < p.Offsets.Length; k++)
            {
                var off = (int)p.Offsets[k];
                var len = (int)p.Compressed[k];
                if (off < 0 || len < 0 || off + len > p.Blob.Length) continue;
                var seg = p.Blob.AsSpan(off, len);
                var compressed = k / 64 < p.Mask.Length && ((p.Mask[k / 64] >> (k % 64)) & 1) != 0;
                byte[]? code;
                try { code = compressed ? Lz4.Decode(seg, (int)p.Decompressed[k], p.Dictionary) : seg.ToArray(); }
                catch (InvalidDataException) { continue; }
                foreach (var (_, c) in Dxbc.Containers(code))
                    if (Valid(c)) result.Add(c);
            }
        return result;
    }

    /// <summary>A container whose stored checksum matches its bytes (a carved one that isn't really one, or is cut short, fails).</summary>
    public static bool Valid(byte[] c) => c.Length > 32 && Dxbc.Checksum(c).AsSpan().SequenceEqual(c.AsSpan(4, 16));

    public static List<PlatformInfo>? Platforms(byte[] o)
    {
        for (var i = 0; i + 12 <= o.Length; i += 4)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(o.AsSpan(i)) is not (>= 1 and <= 8)) continue;
            if (TryParse(o, i) is { } r) return r;
        }
        return null;
    }

    static List<PlatformInfo>? TryParse(byte[] o, int at)
    {
        var p = at;
        bool Fits(long n) => n >= 0 && p + n <= o.Length;
        int I32() { if (!Fits(4)) throw new InvalidDataException(); var v = BinaryPrimitives.ReadInt32LittleEndian(o.AsSpan(p)); p += 4; return v; }
        uint[] U32s()
        {
            var n = I32();
            if (n < 0 || n > 1 << 20 || !Fits(4L * n)) throw new InvalidDataException();
            var v = new uint[n];
            for (var j = 0; j < n; j++) v[j] = BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(p + 4 * j));
            p += 4 * n;
            return v;
        }
        ulong[] U64s()
        {
            var n = I32();
            if (n < 0 || n > 1 << 20 || !Fits(8L * n)) throw new InvalidDataException();
            var v = new ulong[n];
            for (var j = 0; j < n; j++) v[j] = BinaryPrimitives.ReadUInt64LittleEndian(o.AsSpan(p + 8 * j));
            p += 8 * n;
            return v;
        }
        byte[] Bytes()
        {
            var n = I32();
            if (n < 0 || !Fits(n)) throw new InvalidDataException();
            var v = o.AsSpan(p, n).ToArray();
            p = (p + n + 3) & ~3;
            return v;
        }
        try
        {
            var platforms = U32s();
            if (platforms.Length is < 1 or > 8 || platforms.Any(x => x > 40)) return null;
            if (I32() != platforms.Length) return null;
            var infos = new List<PlatformInfo>();
            foreach (var plat in platforms)
            {
                var io = U32s();
                var il = U32s();
                if (io.Length != il.Length) return null;
                Bytes();                        // sub-program infos
                var dict = Bytes();
                var co = U32s();
                var cl = U32s();
                var dl = U32s();
                if (co.Length != cl.Length || cl.Length != dl.Length) return null;
                var mask = U64s();
                var blob = Bytes();
                for (var k = 0; k < co.Length; k++)
                    if ((long)co[k] + cl[k] > blob.Length) return null;
                infos.Add(new PlatformInfo((int)plat, dict, co, cl, dl, mask, blob));
            }
            return infos;
        }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>LZ4 block decoding, with an optional dictionary (the history before the output).</summary>
    static class Lz4
    {
        public static byte[] Decode(ReadOnlySpan<byte> src, int size, byte[] dict)
        {
            if (size < 0 || size > 256 << 20) throw new InvalidDataException();
            var d = dict.Length;
            var buf = new byte[d + size];
            dict.CopyTo(buf, 0);
            int i = 0, op = d, end = d + size;
            while (i < src.Length)
            {
                int token = src[i++];
                var lit = token >> 4;
                if (lit == 15)
                {
                    int x;
                    do { if (i >= src.Length) throw new InvalidDataException(); x = src[i++]; lit += x; } while (x == 255);
                }
                if (i + lit > src.Length || op + lit > end) throw new InvalidDataException();
                src.Slice(i, lit).CopyTo(buf.AsSpan(op));
                i += lit;
                op += lit;
                if (i >= src.Length) break;
                if (i + 2 > src.Length) throw new InvalidDataException();
                var off = src[i] | src[i + 1] << 8;
                i += 2;
                var ml = token & 15;
                if (ml == 15)
                {
                    int x;
                    do { if (i >= src.Length) throw new InvalidDataException(); x = src[i++]; ml += x; } while (x == 255);
                }
                ml += 4;
                if (off == 0 || off > op || op + ml > end) throw new InvalidDataException();
                for (var k = 0; k < ml; k++, op++) buf[op] = buf[op - off];
            }
            if (op != end) throw new InvalidDataException();
            return buf[d..];
        }
    }
}
