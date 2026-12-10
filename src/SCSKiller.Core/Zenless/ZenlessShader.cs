using System.Buffers.Binary;
using SCSKiller.Core.Carved;
using SCSKiller.Core.StarRail;
using SCSKiller.Core.Unity;

namespace SCSKiller.Core.Zenless;

/// <summary>Zenless Zone Zero's Shader object (Unity 2019.4, HoYoverse's build): Unity's 2019.3+ tail, found by scanning for it
/// (the serialized form before it isn't parsed):
///   u32[] platforms, u32[][] offsets, u32[][] compressedLengths, u32[][] decompressedLengths, u8[] compressedBlob
/// one array per platform, each chunk LZ4 unless its two lengths match. Platform 4 is D3D11 (DXBC, SM 5); the build also
/// carries HoYoverse's platform 25, its DirectX 12 programs (DXIL SM 6, ray tracing libraries among them), which are left
/// out: their pipelines need the root signatures the game builds at run time. Only containers whose checksum holds.</summary>
public static class ZenlessShader
{
    const int D3D11 = 4;

    public static List<byte[]> Programs(byte[] obj, int platform = D3D11)
    {
        var result = new List<byte[]>();
        if (Tail(obj) is not var (platforms, offsets, compressed, decompressed, blobAt, blobLength)) return result;
        var k = Array.IndexOf(platforms, (uint)platform);
        if (k < 0) return result;
        for (var j = 0; j < offsets[k].Length; j++)
        {
            long off = offsets[k][j], cl = compressed[k][j], dl = decompressed[k][j];
            if (off + cl > blobLength || dl > 512 << 20) continue;
            var seg = obj.AsSpan((int)(blobAt + off), (int)cl);
            byte[] chunk;
            try { chunk = cl == dl ? seg.ToArray() : UnityFiles.Decompress(seg.ToArray(), (int)dl, 2); }
            catch (InvalidDataException) { continue; }
            foreach (var (_, c) in Dxbc.Containers(chunk))
                if (StarRailShader.Valid(c)) result.Add(c);
        }
        return result;
    }

    static (uint[] Platforms, uint[][] Offsets, uint[][] Compressed, uint[][] Decompressed, long BlobAt, long BlobLength)? Tail(byte[] o)
    {
        for (var at = 0; at + 8 <= o.Length; at += 4)
        {
            var n = BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan(at));
            if (n is < 1 or > 12) continue;
            if (TryTail(o, at) is { } t) return t;
        }
        return null;
    }

    static (uint[], uint[][], uint[][], uint[][], long, long)? TryTail(byte[] o, int at)
    {
        var p = (long)at;
        bool Fits(long n) => n >= 0 && p + n <= o.Length;
        uint U32()
        {
            if (!Fits(4)) throw new InvalidDataException();
            var v = BinaryPrimitives.ReadUInt32LittleEndian(o.AsSpan((int)p));
            p += 4;
            return v;
        }
        uint[] Array32(uint max)
        {
            var n = U32();
            if (n > max || !Fits(4L * n)) throw new InvalidDataException();
            var v = new uint[n];
            for (var i = 0; i < n; i++) v[i] = U32();
            return v;
        }
        try
        {
            var platforms = Array32(12);
            if (platforms.Length == 0 || platforms.Any(x => x > 40)) return null;
            var arrays = new uint[3][][];
            for (var a = 0; a < 3; a++)
            {
                if (U32() != platforms.Length) return null;
                arrays[a] = new uint[platforms.Length][];
                for (var k = 0; k < platforms.Length; k++) arrays[a][k] = Array32(65536);
            }
            var blobLength = U32();
            if (!Fits(blobLength)) return null;
            for (var k = 0; k < platforms.Length; k++)
            {
                if (arrays[0][k].Length != arrays[1][k].Length || arrays[1][k].Length != arrays[2][k].Length) return null;
                for (var j = 0; j < arrays[0][k].Length; j++)
                    if ((long)arrays[0][k][j] + arrays[1][k][j] > blobLength) return null;
            }
            return (platforms, arrays[0], arrays[1], arrays[2], p, blobLength);
        }
        catch (InvalidDataException) { return null; }
    }
}
