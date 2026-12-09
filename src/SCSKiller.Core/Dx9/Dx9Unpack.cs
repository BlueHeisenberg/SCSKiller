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
///   - Valve's LZMA blocks ("LZMA", sizes, properties): Source's .vcs shader files, loose or inside a .vpk (stored raw there).
/// A container is named "&lt;kind&gt;@&lt;offset&gt;" (<see cref="Id"/>), which <see cref="Decode"/> takes to read it again.</summary>
public static class Dx9Unpack
{
    public const string Zip = "zip", Zlib = "zlib", Ue3 = "ue3", Lzma = "lzma";

    /// <summary>A container that decodes to more than this is left out (a shader archive is far smaller).</summary>
    public const int MaxOutput = 256 << 20;

    /// <summary>Under this many decoded bytes a stream holds no program worth the carve.</summary>
    const int MinOutput = 64;

    const uint ZipTag = 0x04034b50, Ue3Tag = 0x9E2A83C1, LzmaTag = 0x414D5A4C;

    public static string Id(string kind, long offset) => $"{kind}@{offset}";

    public static (string Kind, long Offset)? ParseId(string id) =>
        id.IndexOf('@') is var at and > 0 && long.TryParse(id.AsSpan(at + 1), out var off) ? (id[..at], off) : null;

    /// <summary>Entries of an archive that never hold shaders, by extension: their bytes aren't decoded.</summary>
    internal static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dds", ".tga", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".psd", ".ktx", ".wav", ".ogg", ".mp3", ".wma", ".xma",
        ".bik", ".bk2", ".avi", ".wmv", ".mp4", ".ttf", ".otf", ".fsb", ".bnk", ".wem", ".xwb", ".xsb", ".flac", ".txt", ".lua", ".xml",
    };

    static readonly SearchValues<byte> Leads = SearchValues.Create([(byte)'P', 0xC1, (byte)'L', 0x78]);

    /// <summary>What one file's scan keeps across its windows: the containers decoded (by offset), the end of the furthest one
    /// (a zlib header inside it is its data, not a stream), and the decoded bytes left in the budget.</summary>
    public sealed class FileState(long budget)
    {
        public readonly HashSet<long> Seen = [];
        public long CoveredTo;
        public long Budget = budget;
    }

    /// <summary>Finds the containers that start in <paramref name="window"/> (at <paramref name="windowStart"/> in the file),
    /// decodes each through <paramref name="h"/> (it may run past the window) and calls <paramref name="found"/> with its id
    /// and bytes, in file order.</summary>
    public static void Scan(SafeFileHandle h, long fileLength, ReadOnlySpan<byte> window, long windowStart, FileState state,
        Action<string, byte[]> found, CancellationToken ct = default)
    {
        for (var i = 0; i + 8 <= window.Length && state.Budget > 0;)
        {
            var next = window[i..].IndexOfAny(Leads);
            if (next < 0) break;
            i += next;
            var at = windowStart + i;
            if (i + 8 > window.Length) break;
            ct.ThrowIfCancellationRequested();
            var kind = Kind(window[i..]);
            if (kind == null || state.Seen.Contains(at) || kind == Zlib && at < state.CoveredTo) { i++; continue; }
            state.Seen.Add(at);
            byte[]? bytes;
            long end;
            try { bytes = Decode(h, fileLength, kind, at, out end); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { bytes = null; end = 0; }
            if (bytes != null)
            {
                state.Budget -= bytes.Length;
                state.CoveredTo = Math.Max(state.CoveredTo, end);
                found(Id(kind, at), bytes);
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
        if (ParseId(id) is not var (kind, off)) return null;
        try { return Decode(h, RandomAccess.GetLength(h), kind, off, out _); }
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
            Ue3 => DecodeUe3(h, fileLength, off, out end),
            Lzma => DecodeLzma(h, fileLength, off, out end),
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
    /// (LZX is the Xbox 360's and doesn't decode). Every size must add up.</summary>
    static byte[]? DecodeUe3(SafeFileHandle h, long fileLength, long off, out long end)
    {
        end = off;
        if (Read(h, off, 16, fileLength) is not { } hd || U32(hd, 0) != Ue3Tag) return null;
        long block = U32(hd, 4), comp = U32(hd, 8), size = U32(hd, 12);
        if (block < 0x4000 || block > 0x400000 || (block & (block - 1)) != 0 || size is 0 or > MaxOutput || comp == 0 || comp > fileLength - off) return null;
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
        var data = off + 16 + 8L * n;
        if (data + comp > fileLength) return null;
        var output = new byte[size];
        var o = 0;
        for (var i = 0; i < n; i++)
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
                else if (Lzo1x.Decompress(src, output.AsSpan(o, u)) != u) return null;
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { return null; }
            o += u;
        }
        end = data;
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
