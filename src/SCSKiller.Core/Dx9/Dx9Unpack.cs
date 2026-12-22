using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SCSKiller.Core.Dx9;

/// <summary>The compressed containers DirectX 9 engines keep their shaders in, found by their own headers anywhere in a file
/// and decoded for <see cref="Dx9Carver"/>, so no engine needs a reader of its archive format:
///   - zip entries (deflate): Torque, Ogre, CryEngine 2 and many others' .zip/.pak/.pk3 archives, by local file header;
///   - zlib streams: MT Framework's .arc entries, Gamebryo's .bsa, and most in-house archives;
///   - Unreal Engine 3 compressed chunks (zlib or LZO blocks): cooked packages and their shader caches;
///   - XNA's compressed .xnb content (LZX), when it is an effect (<see cref="DecodeXnb"/>, a whole file);
///   - Valve's LZMA blocks ("LZMA", sizes, properties): Source's .vcs shader files, loose or inside a .vpk (stored raw there).
/// A container is named "&lt;kind&gt;@&lt;offset&gt;" (<see cref="Id"/>), which <see cref="Decode"/> takes to read it again; an
/// Unreal Engine 3 chunk that decodes to more than <see cref="MaxOutput"/> is read in parts, "ue3@&lt;offset&gt;#&lt;part&gt;".</summary>
public static class Dx9Unpack
{
    public const string Zip = "zip", Zlib = "zlib", Ue3 = "ue3", Lzma = "lzma", Xnb = "xnb";
    /// <summary>An <see cref="Lzma"/> block of a Source shader of many combinations (<see cref="SourceShaders.ManyCombos"/>).</summary>
    public const string LzmaMany = "lzma-many";

    /// <summary>A container that decodes to more than this is left out (a shader archive is far smaller), but an Unreal Engine
    /// 3 chunk, read in parts of <see cref="PartBytes"/> (a fully compressed package is one chunk: a map's can be bigger).</summary>
    public const int MaxOutput = 256 << 20;

    /// <summary>What a part of a big Unreal Engine 3 chunk decodes to, and past it the blocks a program that starts in it may
    /// run into (<see cref="Dx9Bytecode.MaxBytes"/>), which the next part reads again.</summary>
    internal static int PartBytes = 64 << 20;

    /// <summary>Why a container whose header and sizes check is left unread (<see cref="FileState.Unread"/>).</summary>
    public const string Ue3Codec = "Unreal Engine 3 chunks compressed in a format SCSKiller can't decode";

    /// <summary>Under this many decoded bytes a stream holds no program worth the carve.</summary>
    const int MinOutput = 64;

    const uint ZipTag = 0x04034b50, Ue3Tag = 0x9E2A83C1, LzmaTag = 0x414D5A4C;

    public static string Id(string kind, long offset, int part = -1) => part < 0 ? $"{kind}@{offset}" : $"{kind}@{offset}#{part}";

    /// <summary>The kind, offset and part (-1: the container whole) of <see cref="Id"/>'s name.</summary>
    public static (string Kind, long Offset, int Part)? ParseId(string id)
    {
        if (id.IndexOf('@') is not (var at and > 0)) return null;
        var rest = id.AsSpan(at + 1);
        var part = -1;
        if (rest.IndexOf('#') is var hash and >= 0)
        {
            if (!int.TryParse(rest[(hash + 1)..], out part) || part < 0) return null;
            rest = rest[..hash];
        }
        return long.TryParse(rest, out var off) ? (id[..at], off, part) : null;
    }

    /// <summary>Entries of an archive that never hold shaders, by extension: their bytes aren't decoded.</summary>
    internal static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dds", ".tga", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".psd", ".ktx", ".wav", ".ogg", ".mp3", ".wma", ".xma",
        ".bik", ".bk2", ".avi", ".wmv", ".mp4", ".ttf", ".otf", ".fsb", ".bnk", ".wem", ".xwb", ".xsb", ".flac", ".txt", ".lua", ".xml",
    };

    static readonly SearchValues<byte> Leads = SearchValues.Create([(byte)'P', 0xC1, (byte)'L', 0x78]);

    /// <summary>What one file's scan keeps across its windows: the containers decoded (by offset), the end of the furthest one
    /// (a zlib header inside it is its data, not a stream), the decoded bytes left in the budget, and the containers whose
    /// header and sizes check but whose bytes don't decode, by why (false starts that only look like a header aren't counted).
    /// OverBudget: the budget ran out with the file still being read.</summary>
    public sealed class FileState(long budget)
    {
        public readonly HashSet<long> Seen = [];
        public long CoveredTo;
        public long Budget = budget;
        public readonly Dictionary<string, int> Unread = [];
        public bool OverBudget;
    }

    /// <summary>Finds the containers that start in <paramref name="window"/> (at <paramref name="windowStart"/> in the file),
    /// decodes each through <paramref name="h"/> (it may run past the window) and calls <paramref name="found"/> with its id
    /// and bytes, in file order.</summary>
    public static void Scan(SafeFileHandle h, long fileLength, ReadOnlySpan<byte> window, long windowStart, FileState state,
        Action<string, byte[]> found, CancellationToken ct = default)
    {
        for (var i = 0; i + 8 <= window.Length;)
        {
            if (state.Budget <= 0) { state.OverBudget = true; break; }
            var next = window[i..].IndexOfAny(Leads);
            if (next < 0) break;
            i += next;
            var at = windowStart + i;
            if (i + 8 > window.Length) break;
            ct.ThrowIfCancellationRequested();
            var kind = Kind(window[i..]);
            if (kind == null || state.Seen.Contains(at) || kind == Zlib && at < state.CoveredTo) { i++; continue; }
            state.Seen.Add(at);
            // a big Unreal Engine 3 chunk comes in parts, each its own container
            for (int part = 0, parts = 1; part < parts; part++)
            {
                if (state.Budget <= 0) { state.OverBudget = true; break; }
                byte[]? bytes;
                long end;
                string? why = null;
                try { bytes = kind == Ue3 ? DecodeUe3(h, fileLength, at, part, out end, out why, out parts) : Decode(h, fileLength, kind, at, out end); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { (bytes, end, why) = (null, 0, null); }
                if (bytes == null)
                {
                    if (why != null) state.Unread[why] = state.Unread.GetValueOrDefault(why) + 1;
                    break;
                }
                state.Budget -= bytes.Length;
                state.CoveredTo = Math.Max(state.CoveredTo, end);
                found(Id(kind, at, parts > 1 ? part : -1), bytes);
            }
            i++;
        }
    }

    /// <summary>The kind of container whose header starts <paramref name="b"/>, null for none.</summary>
    static string? Kind(ReadOnlySpan<byte> b)
    {
        var tag = BinaryPrimitives.ReadUInt32LittleEndian(b);
        if (tag == ZipTag) return Zip;
        if (tag == Ue3Tag) return Ue3;
        if (tag == LzmaTag) return Lzma;
        if (b[0] != 0x78 || b[1] is not (0x01 or 0x5E or 0x9C or 0xDA)) return null;
        // the first deflate block's type: 3 is invalid, 0 (stored) has its length and its complement after the header byte
        var type = (b[2] >> 1) & 3;
        if (type == 3) return null;
        if (type == 0 && BinaryPrimitives.ReadUInt16LittleEndian(b[3..]) != (ushort)~BinaryPrimitives.ReadUInt16LittleEndian(b[5..])) return null;
        return Zlib;
    }

    /// <summary>The bytes of the container <paramref name="id"/> names (<see cref="Id"/>); null when it no longer decodes.</summary>
    public static byte[]? Decode(SafeFileHandle h, string id)
    {
        if (ParseId(id) is not var (kind, off, part)) return null;
        try { return kind == Ue3 ? DecodeUe3(h, RandomAccess.GetLength(h), off, Math.Max(part, 0), out _, out _, out _) : part < 0 ? Decode(h, RandomAccess.GetLength(h), kind, off, out _) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <param name="end">where the container's bytes end in the file (zlib: at least that far, the inflater reads ahead)</param>
    static byte[]? Decode(SafeFileHandle h, long fileLength, string kind, long off, out long end)
    {
        end = off;
        return kind switch
        {
            Zip => DecodeZip(h, fileLength, off, out end),
            Zlib => DecodeZlib(h, fileLength, off, out end),
            Ue3 => DecodeUe3(h, fileLength, off, 0, out end, out _, out _),
            Lzma or LzmaMany => DecodeLzma(h, fileLength, off, out end),
            Xnb => DecodeXnb(h, fileLength, out _),
            _ => null,
        };
    }

    static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    static ushort U16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);

    static byte[]? Read(SafeFileHandle h, long off, long count, long fileLength)
    {
        if (count < 0 || count > MaxOutput || off < 0 || off + count > fileLength) return null;
        var b = new byte[count];
        return RandomAccess.Read(h, b, off) == count ? b : null;
    }

    /// <summary>A zip local file header and its deflated data (stored entries are the raw carve's). Zip64, encrypted and media
    /// entries are left out.</summary>
    static byte[]? DecodeZip(SafeFileHandle h, long fileLength, long off, out long end)
    {
        end = off;
        if (Read(h, off, 30, fileLength) is not { } hd || U32(hd, 0) != ZipTag) return null;
        int flags = U16(hd, 6), method = U16(hd, 8), nameLen = U16(hd, 26), extraLen = U16(hd, 28);
        long comp = U32(hd, 18), size = U32(hd, 22);
        if (method != 8 || (flags & 1) != 0 || comp == uint.MaxValue || size == uint.MaxValue) return null;
        if (Read(h, off + 30, nameLen, fileLength) is not { } name || Media.Contains(Path.GetExtension(Encoding.UTF8.GetString(name).TrimEnd('\0')))) return null;
        var data = off + 30 + nameLen + extraLen;
        var sized = comp > 0 || (flags & 8) == 0;   // with a data descriptor the sizes come after the data
        if (!sized) comp = Math.Min(fileLength - data, MaxOutput);
        if (size > MaxOutput || comp <= 0 || data + comp > fileLength) return null;
        using var s = new DeflateStream(new HandleStream(h, data, comp), CompressionMode.Decompress);
        var (bytes, clean) = ReadAll(s, sized && size > 0 ? (int)size : MaxOutput);
        if (clean && sized) end = data + comp;
        return bytes;
    }

    static byte[]? DecodeZlib(SafeFileHandle h, long fileLength, long off, out long end)
    {
        end = off;
        var input = new HandleStream(h, off, Math.Min(fileLength - off, MaxOutput));
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        var (bytes, clean) = ReadAll(z, MaxOutput);
        // DeflateStream reads its input 8 KB at a time: the stream ended at most that far before where its reads got to
        if (clean) end = Math.Max(off + 2, off + input.Position - 8192);
        return bytes;
    }

    /// <summary>Unreal Engine 3's compressed chunk (FArchive::SerializeCompressed): the package tag, the block size, the
    /// compressed and uncompressed sizes, one (compressed, uncompressed) pair per block, then the blocks, each zlib or LZO
    /// (LZX is the Xbox 360's and doesn't decode). Every size must add up. Each block decodes alone, so a chunk that decodes
    /// to more than <see cref="MaxOutput"/> is read in <paramref name="parts"/> of <see cref="PartBytes"/>, each with the
    /// blocks a program starting in it may run into. <paramref name="why"/>: a chunk whose sizes add up but whose blocks
    /// don't decode.</summary>
    static byte[]? DecodeUe3(SafeFileHandle h, long fileLength, long off, int part, out long end, out string? why, out int parts)
    {
        (end, why, parts) = (off, null, 0);
        if (Read(h, off, 16, fileLength) is not { } hd || U32(hd, 0) != Ue3Tag) return null;
        long block = U32(hd, 4), comp = U32(hd, 8), size = U32(hd, 12);
        if (block < 0x4000 || block > 0x400000 || (block & (block - 1)) != 0 || size == 0 || comp == 0 || comp > fileLength - off) return null;
        var n = (int)((size + block - 1) / block);
        if (Read(h, off + 16, 8L * n, fileLength) is not { } table) return null;
        long sumComp = 0, sumSize = 0;
        for (var i = 0; i < n; i++)
        {
            long c = U32(table, 8 * i), u = U32(table, 8 * i + 4);
            if (c == 0 || u == 0 || u > block) return null;
            sumComp += c;
            sumSize += u;
        }
        if (sumComp != comp || sumSize != size) return null;
        var start = off + 16 + 8L * n;
        if (start + comp > fileLength) return null;
        // the blocks of this part, and past them those a program starting in it may run into
        var per = (int)Math.Max(1, PartBytes / block);
        var over = (int)((Dx9Bytecode.MaxBytes + block - 1) / block);
        parts = size <= MaxOutput ? 1 : (n + per - 1) / per;
        if (part >= parts) return null;
        int first = parts == 1 ? 0 : part * per, last = parts == 1 ? n : Math.Min(n, (part + 1) * per + over);
        long data = start, length = 0;
        for (var i = 0; i < first; i++) data += U32(table, 8 * i);
        for (var i = first; i < last; i++) length += U32(table, 8 * i + 4);
        var output = new byte[length];
        var o = 0;
        for (var i = first; i < last; i++)
        {
            int c = (int)U32(table, 8 * i), u = (int)U32(table, 8 * i + 4);
            if (Read(h, data, c, fileLength) is not { } src) return null;
            data += c;
            try
            {
                if (src.Length >= 2 && src[0] == 0x78 && (src[0] << 8 | src[1]) % 31 == 0)
                {
                    using var z = new ZLibStream(new MemoryStream(src), CompressionMode.Decompress);
                    z.ReadExactly(output, o, u);
                }
                else if (Lzo1x.Decompress(src, output.AsSpan(o, u)) != u) { why = Ue3Codec; return null; }
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { why = Ue3Codec; return null; }
            o += u;
        }
        end = start + comp;
        return output;
    }

    /// <summary>Valve's LZMA block (tier1's lzma_header_t): "LZMA", the decoded size, the encoded size, the 5 property bytes,
    /// then the raw LZMA stream.</summary>
    static byte[]? DecodeLzma(SafeFileHandle h, long fileLength, long off, out long end)
    {
        end = off;
        if (Read(h, off, 17, fileLength) is not { } hd || U32(hd, 0) != LzmaTag) return null;
        long size = U32(hd, 4), comp = U32(hd, 8);
        if (size < MinOutput || size > MaxOutput || comp < 5 || comp > fileLength - off - 17 || hd[12] >= 9 * 5 * 5) return null;
        if (Read(h, off + 17, comp, fileLength) is not { } src) return null;
        try
        {
            var lzma = new SevenZip.Compression.LZMA.Decoder();
            lzma.SetDecoderProperties(hd[12..17]);
            using var o = new MemoryStream((int)size);
            lzma.Code(new MemoryStream(src), o, comp, size, null);
            if (o.Length != size) return null;
            end = off + 17 + comp;
            return o.GetBuffer()[..(int)size];
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { return null; }   // the decoder's own errors on bad data
    }

    /// <summary>An .xnb file of XNA's with LZX content (flag 0x80): "XNB", platform, version, flags, the file's size, the
    /// content's, then frames, each a big-endian u16 packed length for 32 KB, or 0xFF, u16 size, u16 packed. Null when it is
    /// another kind of file, holds no effect (its first frame names its reader), or doesn't decode (<paramref name="why"/>).</summary>
    internal static byte[]? DecodeXnb(SafeFileHandle h, long fileLength, out string? why)
    {
        why = null;
        if (Read(h, 0, 14, fileLength) is not { } hd || !hd.AsSpan(0, 3).SequenceEqual("XNB"u8) || (hd[5] & 0xC0) != 0x80) return null;
        long size = U32(hd, 10);
        if (size is 0 or > MaxOutput || Read(h, 0, fileLength, fileLength) is not { } b) return null;
        try
        {
            var output = new byte[size];
            var lzx = new Lzx();
            int at = 14, o = 0;
            while (o < size)
            {
                int whole = 0x8000, packed;
                if (at + 5 > b.Length) throw new InvalidDataException("cut");
                if (b[at] == 0xFF) { whole = b[at + 1] << 8 | b[at + 2]; packed = b[at + 3] << 8 | b[at + 4]; at += 5; }
                else { packed = b[at] << 8 | b[at + 1]; at += 2; }
                whole = (int)Math.Min(whole, size - o);
                if (packed == 0 || whole == 0 || packed > b.Length - at) throw new InvalidDataException("bad frame");
                lzx.Frame(b, at, packed, output, o, whole);
                at += packed;
                if (o == 0 && output.AsSpan(0, Math.Min(whole, 4096)).IndexOf("EffectReader"u8) < 0) return null;
                o += whole;
            }
            return output;
        }
        catch (Exception e) when (e is InvalidDataException or IndexOutOfRangeException) { why = "an XNA effect SCSKiller can't decode"; return null; }
    }

    /// <summary>Up to <paramref name="cap"/> bytes of a decoder; what it gave before failing (clean false) when that is
    /// enough to carve, else null.</summary>
    static (byte[]? Bytes, bool Clean) ReadAll(Stream s, int cap)
    {
        var buf = new byte[Math.Min(cap, 64 << 10)];
        var n = 0;
        var clean = true;
        try
        {
            while (n < cap)
            {
                if (n == buf.Length) Array.Resize(ref buf, (int)Math.Min(cap, 2L * buf.Length));
                var r = s.Read(buf, n, buf.Length - n);
                if (r == 0) break;
                n += r;
            }
        }
        catch (InvalidDataException) { clean = false; }
        return (n >= MinOutput ? buf[..n] : null, clean);
    }

    /// <summary>A file's bytes from <paramref name="start"/>, at most <paramref name="length"/>, read through a handle at
    /// positions of its own, so readers in parallel never share one.</summary>
    sealed class HandleStream(SafeFileHandle h, long start, long length) : Stream
    {
        long pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => pos; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var n = (int)Math.Min(buffer.Length, length - pos);
            if (n <= 0) return 0;
            n = RandomAccess.Read(h, buffer[..n], start + pos);
            pos += n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
