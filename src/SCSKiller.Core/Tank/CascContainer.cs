using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace SCSKiller.Core.Tank;

// Format reference: CascLib/src/CascStructs.h (FILE_INDEX_HEADER_V2 and BLTE_ENCODED_HEADER).
// Battle.net's local v7 index. Each bucket's newest generation maps encoded keys
// to spans in data.NNN. Old generations and unindexed archive space can hold retired assets.
internal static class CascContainer
{
    internal const string Dir = @"data\casc\data";
    internal const string RetailExe = @"_retail_\Overwatch.exe";
    internal readonly record struct Entry(long Offset, int Length, ulong Key, byte Ninth);

    internal static bool IsRetail(Game game) =>
        game.Id == "battlenet:prometheus" && File.Exists(Path.Combine(game.InstallDir, RetailExe));

    internal static FileInfo[] Indexes(string root)
    {
        var dir = new DirectoryInfo(Path.Combine(root, Dir));
        return !dir.Exists ? [] : dir.EnumerateFiles("*.idx").Where(f => f.Name.Length == 14
                && f.Name[..10].All(char.IsAsciiHexDigit) && f.Name[0] == '0')
            .GroupBy(f => f.Name[..2], StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(f => f.Name, StringComparer.OrdinalIgnoreCase)!)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string Stamp(IEnumerable<FileInfo> indexes) =>
        string.Join("|", indexes.Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));

    internal static Dictionary<string, List<Entry>> Read(FileInfo[] indexes, CancellationToken ct)
    {
        var archives = new Dictionary<long, List<Entry>>();
        foreach (var index in indexes)
        {
            using var h = StaticContainer.Open(index.FullName);
            var length = RandomAccess.GetLength(h);
            var header = new byte[40];
            if (length < 40 || RandomAccess.Read(h, header, 0) != 40
                || BinaryPrimitives.ReadInt32LittleEndian(header) != 16 || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8)) != 7
                || header[10] != Convert.ToByte(index.Name[..2], 16) || !header.AsSpan(11, 4).SequenceEqual(new byte[] { 0, 4, 5, 9 })
                || header[15] is 0 or > 32)
                throw new InvalidDataException($"Unsupported CASC index header in {index.Name}");
            int bits = header[15], size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32));
            if (size <= 0 || size % 18 != 0 || size > length - 40 || size > 32 << 20)
                throw new InvalidDataException($"Invalid CASC entry table in {index.Name}");
            var table = new byte[size];
            if (RandomAccess.Read(h, table, 40) != size) throw new EndOfStreamException(index.Name);
            for (int i = 0; i < size; i += 18)
            {
                if (i % (4096 * 18) == 0) ct.ThrowIfCancellationRequested();
                var entry = table.AsSpan(i, 18);
                long address = ((long)entry[9] << 32) | BinaryPrimitives.ReadUInt32BigEndian(entry[10..]);
                int bytes = BinaryPrimitives.ReadInt32LittleEndian(entry[14..]);
                if (bytes <= 38) continue; // the 30-byte envelope alone contains no asset
                var segment = address >> bits;
                if (!archives.TryGetValue(segment, out var entries)) archives[segment] = entries = [];
                entries.Add(new(address & ((1L << bits) - 1), bytes, BinaryPrimitives.ReadUInt64BigEndian(entry), entry[8]));
            }
        }
        return archives.ToDictionary(pair => Path.Combine(indexes[0].DirectoryName!, $"data.{pair.Key:D3}"), pair => pair.Value);
    }

    internal static IEnumerable<StaticContainer.Blob> Blobs(SafeFileHandle h, long length, List<Entry> entries, CancellationToken ct)
    {
        entries.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        byte[] envelope = new byte[30];
        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (e.Offset > length - e.Length || RandomAccess.Read(h, envelope, e.Offset) != 30
                || BinaryPrimitives.ReadUInt64LittleEndian(envelope.AsSpan(8)) != e.Key || envelope[7] != e.Ninth
                || BinaryPrimitives.ReadInt32LittleEndian(envelope.AsSpan(16)) != e.Length)
                throw new InvalidDataException("CASC index and archive disagree; retry after Battle.net finishes updating");
            if (StaticContainer.BlobAt(h, e.Offset + 30, e.Offset + e.Length) is { } blob && blob.Length == e.Length - 30)
                yield return blob;
        }
    }
}
