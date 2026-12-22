using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SCSKiller.Core.Games;

namespace SCSKiller.Core.Dx9;

/// <summary>Digital Extremes' Evolution Engine packs (The Darkness II): each Cache.Windows\&lt;name&gt;.cache has its table of
/// contents beside it, &lt;name&gt;.toc. The table is the magic 0x1867C64E, a version (16, Warframe's later ones 20), then
/// 96-byte entries: the offset in the .cache (-1 for a folder), a FILETIME (0: a deleted copy), the stored and the whole
/// size, a reserved field, the parent folder's index and a 64-byte name. An entry stored at its whole size is raw; a smaller
/// one is blocks, each a 4-byte header (big-endian 16-bit stored and whole size) and its LZF bytes, or stored raw when both
/// sizes match. A block whose first byte is above 0x7F is Oodle's (8-byte header), which isn't decoded: its bytes stay zero.
/// As LotusLib reads them (Compression::decompressEE); measured on The Darkness II's packs: the programs' CTAB comments
/// sit in LZF literal runs, in B.Font, B.Misc and B.Script.</summary>
public static class EvolutionCache
{
    const uint Magic = 0x1867C64E;
    const int Header = 8, EntrySize = 96, NameSize = 64;
    /// <summary>A table bigger than this isn't read (The Darkness II's biggest is 2.6 MB).</summary>
    const long MaxToc = 64L << 20;
    /// <summary>LotusLib's limit on one block's stored bytes.</summary>
    const int MaxBlock = 0x40000;

    public readonly record struct Entry(long Offset, int Stored, int Size, string Name)
    {
        public bool Raw => Stored == Size;
    }

    /// <summary>The table of contents of the pack <paramref name="cachePath"/>, null when it isn't one.</summary>
    public static string? TocOf(string cachePath)
    {
        if (!Path.GetExtension(cachePath).Equals(".cache", StringComparison.OrdinalIgnoreCase) || Path.GetDirectoryName(cachePath) is not { } dir) return null;
        var toc = GameFiles.Find(dir, Path.GetFileNameWithoutExtension(cachePath) + ".toc");
        try
        {
            using var h = File.OpenHandle(toc, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[Header];
            return RandomAccess.Read(h, head, 0) == Header && BinaryPrimitives.ReadUInt32LittleEndian(head) == Magic
                && BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) is 16 or 20 ? toc : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The files of the table <paramref name="toc"/> whose bytes lie in a pack <paramref name="cacheLength"/> long, in
    /// pack order; folders, deleted copies and entries past the pack or bigger than <see cref="Dx9Unpack.MaxOutput"/> left out.</summary>
    public static List<Entry> Entries(string toc, long cacheLength)
    {
        var b = File.ReadAllBytes(toc);
        var list = new List<Entry>();
        if (b.Length > MaxToc || b.Length < Header || BinaryPrimitives.ReadUInt32LittleEndian(b) != Magic) return list;
        for (var at = Header; at + EntrySize <= b.Length; at += EntrySize)
        {
            var e = b.AsSpan(at, EntrySize);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(e), stamp = BinaryPrimitives.ReadInt64LittleEndian(e[8..]);
            int stored = BinaryPrimitives.ReadInt32LittleEndian(e[16..]), size = BinaryPrimitives.ReadInt32LittleEndian(e[20..]);
            if (offset < 0 || stamp == 0 || stored <= 0 || size <= 0 || stored > size || size > Dx9Unpack.MaxOutput || offset + stored > cacheLength) continue;
            var name = e.Slice(32, NameSize);
            var end = name.IndexOf((byte)0);
            list.Add(new Entry(offset, stored, size, Encoding.Latin1.GetString(end < 0 ? name : name[..end])));
        }
        list.Sort((x, y) => x.Offset.CompareTo(y.Offset));
        return list;
    }

    /// <summary>"ee|&lt;offset&gt;|&lt;stored&gt;|&lt;size&gt;": a compressed entry, as the reader's container id.</summary>
    public static string Id(Entry e) => $"ee|{e.Offset}|{e.Stored}|{e.Size}";

    public static Entry? ParseId(string id)
    {
        if (!id.StartsWith("ee|", StringComparison.Ordinal)) return null;
        var p = id[3..].Split('|');
        return p.Length == 3 && long.TryParse(p[0], out var off) && int.TryParse(p[1], out var stored) && int.TryParse(p[2], out var size)
            && off >= 0 && stored > 0 && stored < size && size <= Dx9Unpack.MaxOutput ? new Entry(off, stored, size, "") : null;
    }

    /// <summary>An entry's bytes: raw, or decoded block by block. A compressed entry whose blocks stop making sense ends there
    /// (the bytes decoded so far); null when nothing could be read.</summary>
    public static byte[]? Read(SafeFileHandle h, Entry e)
    {
        var src = new byte[e.Stored];
        if (RandomAccess.Read(h, src, e.Offset) != src.Length) return null;
        if (e.Raw) return src;
        var dst = new byte[e.Size];
        int ip = 0, op = 0;
        while (op < e.Size && ip < src.Length)
        {
            int stored, whole;
            var oodle = src[ip] > 0x7F;
            if (oodle)
            {
                if (ip + 8 > src.Length) break;
                stored = (int)((BinaryPrimitives.ReadUInt32BigEndian(src.AsSpan(ip)) >> 2) & 0xFFFFFF);
                whole = (int)((BinaryPrimitives.ReadUInt32BigEndian(src.AsSpan(ip + 4)) >> 5) & 0xFFFFFF);
                ip += 8;
            }
            else
            {
                if (ip + 4 > src.Length) break;
                stored = BinaryPrimitives.ReadUInt16BigEndian(src.AsSpan(ip));
                whole = BinaryPrimitives.ReadUInt16BigEndian(src.AsSpan(ip + 2));
                ip += 4;
            }
            if (stored <= 0 || whole <= 0 || stored > MaxBlock || ip + stored > src.Length || op + whole > e.Size) break;
            if (!oodle)
            {
                if (stored == whole) src.AsSpan(ip, stored).CopyTo(dst.AsSpan(op));
                else if (Lzf(src.AsSpan(ip, stored), dst.AsSpan(op, whole)) != whole) break;
            }
            ip += stored;
            op += whole;
        }
        return op == 0 ? null : op == e.Size ? dst : dst[..op];
    }

    /// <summary>liblzf's lzf_decompress: a control byte under 32 is a run of that many plus one literal bytes; else its top 3
    /// bits are a length (7: plus the next byte) of a copy of length + 2 bytes from ((its low 5 bits) &lt;&lt; 8) + the byte after
    /// that + 1 back. Returns the bytes written, or -1 on bad input.</summary>
    public static int Lzf(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int ip = 0, op = 0;
        while (ip < src.Length)
        {
            int ctrl = src[ip++];
            if (ctrl < 32)
            {
                var n = ctrl + 1;
                if (op + n > dst.Length || ip + n > src.Length) return -1;
                src.Slice(ip, n).CopyTo(dst[op..]);
                ip += n;
                op += n;
                continue;
            }
            var len = ctrl >> 5;
            var back = (ctrl & 0x1F) << 8;
            if (ip >= src.Length) return -1;
            if (len == 7)
            {
                len += src[ip++];
                if (ip >= src.Length) return -1;
            }
            back += src[ip++] + 1;
            len += 2;
            if (op + len > dst.Length || back > op) return -1;
            for (var k = 0; k < len; k++, op++) dst[op] = dst[op - back];   // overlapping copies repeat the run
        }
        return op;
    }
}
