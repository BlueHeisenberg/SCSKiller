using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;

namespace SCSKiller.Core.Treyarch;

// Treyarch's FastFile delta wrapper (Atian Tools, decompressor_t78.cpp) and
// VCDIFF default code table (RFC 3284). Each target window has an xxHash32.
internal sealed class FastFileDelta : IDisposable
{
    internal const int HeaderSize = 2 * FastFile.HeaderSize + 40;
    const int MaxWindow = 256 << 20;
    const int InMemoryBase = 128 << 20;
    readonly BaseFile source;
    readonly Stream patch;
    readonly CancellationToken ct;
    long remaining;
    byte[] encoded = [], decoded = [];

    internal static string HeaderHash(ReadOnlySpan<byte> header) =>
        Convert.ToHexString(SHA256.HashData(header[..FastFile.HeaderSize]));

    internal static string? BaseHeaderHash(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize
            || FastFile.Describe(header.Slice(FastFile.HeaderSize, FastFile.HeaderSize)) is not { Unsupported: null })
            return null;
        var layout = header[(2 * FastFile.HeaderSize)..];
        return BinaryPrimitives.ReadUInt32LittleEndian(layout) == HeaderSize
            && BinaryPrimitives.ReadSingleLittleEndian(layout[8..]) == 1
            && BinaryPrimitives.ReadUInt32LittleEndian(layout[12..]) == 0
            ? HeaderHash(header[FastFile.HeaderSize..]) : null;
    }

    internal FastFileDelta(Stream basis, Stream patchSource, FastFile.Header expected, string basisHash, CancellationToken ct)
    {
        this.ct = ct;
        Span<byte> header = stackalloc byte[HeaderSize];
        patchSource.ReadExactly(header);
        if (FastFile.Describe(header) != expected || BaseHeaderHash(header) != basisHash)
            throw new InvalidDataException("Black Ops 4 delta no longer matches its base header.");
        remaining = expected.Size;
        patch = new ZLibStream(patchSource, CompressionMode.Decompress, leaveOpen: true);
        try
        {
            Span<byte> streamHeader = stackalloc byte[5];
            patch.ReadExactly(streamHeader);
            if (streamHeader[0] != 0xD6 || streamHeader[1] != 0xC3 || streamHeader[2] != 0xC4 || (streamHeader[4] & 0xF3) != 0)
                throw new InvalidDataException("Unsupported Black Ops 4 binary delta stream header.");
            source = StageBase(basis, ct);
        }
        catch
        {
            patch.Dispose();
            throw;
        }
    }

    static BaseFile StageBase(Stream basis, CancellationToken ct)
    {
        Stream storage = basis.Length <= InMemoryBase ? new MemoryStream((int)basis.Length)
            : new FileStream(Path.Combine(Path.GetTempPath(), $"scskiller-bo4-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20,
                FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        try
        {
            var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
            try
            {
                for (long left = basis.Length; left > 0;)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(left, buffer.Length);
                    basis.ReadExactly(buffer.AsSpan(0, count));
                    storage.Write(buffer.AsSpan(0, count));
                    left -= count;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            return new BaseFile(storage);
        }
        catch
        {
            storage.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try { source.Dispose(); }
        finally { patch.Dispose(); }
    }

    internal ReadOnlyMemory<byte> ReadWindow()
    {
        int flags = ReadByte(patch);
        if ((flags & ~15) != 0 || (flags & 3) == 3 || (flags & 8) == 0)
            throw new InvalidDataException($"Unsupported or unchecked binary delta window flags {flags:X2}.");
        int baseLength = 0, baseStart = 0;
        if ((flags & 3) != 0)
        {
            baseLength = ReadNumber(patch);
            baseStart = ReadNumber(patch);
            if ((flags & 4) != 0 && ReadNumber(patch) > baseStart)
                throw new InvalidDataException("Invalid relative base range.");
            if (baseStart > source.Length - baseLength)
                throw new InvalidDataException("Black Ops 4 delta refers beyond the base file.");
        }

        int windowLength = ReadNumber(patch);
        if (windowLength > MaxWindow)
            throw new InvalidDataException("Encoded Black Ops 4 delta window exceeds the decoder limit.");
        if (encoded.Length < windowLength) encoded = new byte[windowLength];
        patch.ReadExactly(encoded.AsSpan(0, windowLength));
        var data = new Cursor(encoded.AsSpan(0, windowLength));
        int decodedSize = data.Number();
        if (decodedSize is 0 or > MaxWindow || decodedSize > remaining || data.Byte() != 0)
            throw new InvalidDataException("Invalid or unsupported binary delta window header.");
        int literals = data.Number();
        int instructions = data.Number();
        int addresses = data.Number();
        if (decoded.Length < decodedSize) decoded = new byte[decodedSize];
        Span<byte> output = decoded.AsSpan(0, decodedSize);
        var decoder = new Window(source, baseStart, baseLength, output,
            data.Take(literals), data.Take(instructions), data.Take(addresses));
        decoder.Decode(ct);
        if (data.Remaining != 0)
            throw new InvalidDataException("Binary delta window length disagrees with its sections.");
        Span<byte> checksum = stackalloc byte[4];
        patch.ReadExactly(checksum);
        if (XxHash32.HashToUInt32(output) != BinaryPrimitives.ReadUInt32LittleEndian(checksum))
            throw new InvalidDataException("Reconstructed window failed its xxHash32 checksum.");
        remaining -= decodedSize;
        return decoded.AsMemory(0, decodedSize);
    }

    internal void ValidateEnd()
    {
        if (remaining != 0)
            throw new InvalidDataException("Binary delta windows do not reconstruct the declared length.");
        Span<byte> tail = stackalloc byte[1024];
        int count;
        while ((count = patch.Read(tail)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            if (tail[..count].IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidDataException("Binary delta has additional instructions beyond its declared target length.");
        }
    }

    static int ReadByte(Stream input)
    {
        int b = input.ReadByte();
        if (b < 0) throw new EndOfStreamException("Binary delta stream ended inside a field.");
        return b;
    }

    static int ReadNumber(Stream input)
    {
        int n = 0;
        while (true)
        {
            int b = ReadByte(input);
            if (n > (int.MaxValue >> 7)) throw new InvalidDataException("Binary delta number is too large.");
            n = (n << 7) | (b & 127);
            if ((b & 128) == 0) return n;
        }
    }

    ref struct Cursor(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> remaining = bytes;
        public readonly int Remaining => remaining.Length;
        public ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || n > remaining.Length)
                throw new InvalidDataException("Binary delta stream ended inside a field.");
            var field = remaining[..n];
            remaining = remaining[n..];
            return field;
        }
        public int Byte() => Take(1)[0];
        public int Number()
        {
            int n = 0;
            while (true)
            {
                int b = Byte();
                if (n > (int.MaxValue >> 7)) throw new InvalidDataException("Binary delta number is too large.");
                n = (n << 7) | (b & 127);
                if ((b & 128) == 0) return n;
            }
        }
    }

    enum Instruction { Run, Add, Copy }

    // COPY can access any byte in a large base range. Map the temporary base
    // file so Windows can reuse the underlying pages across these small reads.
    sealed unsafe class BaseFile : IDisposable
    {
        readonly ArraySegment<byte> buffered;
        readonly Stream storage;
        readonly MemoryMappedFile? mapping;
        readonly MemoryMappedViewAccessor? view;
        readonly byte* baseAddress;
        public long Length { get; }

        public BaseFile(Stream source)
        {
            storage = source;
            Length = source.Length;
            if (source is MemoryStream memory && memory.TryGetBuffer(out buffered)) return;
            if (source is not FileStream file)
                throw new InvalidOperationException("Expected a buffered or disk-backed base FastFile.");
            file.Flush();
            mapping = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read,
                HandleInheritability.None, leaveOpen: true);
            try
            {
                view = mapping.CreateViewAccessor(0, Length, MemoryMappedFileAccess.Read);
                byte* pointer = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                baseAddress = pointer + view.PointerOffset;
            }
            catch
            {
                view?.Dispose();
                mapping.Dispose();
                throw;
            }
        }

        public void Copy(int from, Span<byte> to)
        {
            if (from < 0 || from > Length - to.Length)
                throw new InvalidDataException("Binary delta COPY is outside the decoded base file.");
            var input = view == null
                ? buffered.AsSpan(from, to.Length)
                : new ReadOnlySpan<byte>(baseAddress + from, to.Length);
            input.CopyTo(to);
        }

        public void Dispose()
        {
            try
            {
                if (view == null) return;
                view.SafeMemoryMappedViewHandle.ReleasePointer();
                view.Dispose();
                mapping?.Dispose();
            }
            finally { storage.Dispose(); }
        }
    }

    ref struct Window(BaseFile source, int baseStart, int baseLength, Span<byte> destination, ReadOnlySpan<byte> literals,
        ReadOnlySpan<byte> instructions, ReadOnlySpan<byte> addresses)
    {
        readonly Span<byte> decoded = destination;
        Cursor data = new(literals), code = new(instructions), address = new(addresses);
        readonly int[] near = new int[4], same = new int[768];
        int position, nextNear;

        public void Decode(CancellationToken ct)
        {
            int count = 0;
            while (code.Remaining > 0)
            {
                if ((count++ & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                int opcode = code.Byte();
                switch (opcode)
                {
                    case 0:
                        Execute(Instruction.Run, code.Number());
                        break;
                    case 1:
                        Execute(Instruction.Add, code.Number());
                        break;
                    case < 19:
                        Execute(Instruction.Add, opcode - 1);
                        break;
                    case < 163:
                        int slot = opcode - 19;
                        int length = slot % 16;
                        Execute(Instruction.Copy, length == 0 ? code.Number() : length + 3, slot / 16);
                        break;
                    case < 235:
                        int pair = opcode - 163;
                        Execute(Instruction.Add, pair % 12 / 3 + 1);
                        Execute(Instruction.Copy, pair % 3 + 4, pair / 12);
                        break;
                    case < 247:
                        int samePair = opcode - 235;
                        Execute(Instruction.Add, samePair % 4 + 1);
                        Execute(Instruction.Copy, 4, samePair / 4 + 6);
                        break;
                    default:
                        Execute(Instruction.Copy, 4, opcode - 247);
                        Execute(Instruction.Add, 1);
                        break;
                }
            }
            if (position != decoded.Length || data.Remaining != 0 || address.Remaining != 0)
                throw new InvalidDataException("Binary delta instructions disagree with their declared lengths.");
        }

        void Execute(Instruction kind, int length, int mode = 0)
        {
            if (length > decoded.Length - position)
                throw new InvalidDataException("Binary delta instruction exceeds the target window.");
            var target = decoded.Slice(position, length);
            if (kind == Instruction.Run) target.Fill((byte)data.Byte());
            if (kind == Instruction.Add) data.Take(length).CopyTo(target);
            if (kind == Instruction.Copy)
            {
                int here = checked(baseLength + position);
                int from = mode switch
                {
                    0 => address.Number(),
                    1 => here - address.Number(),
                    < 6 => checked(near[mode - 2] + address.Number()),
                    _ => same[(mode - 6) * 256 + address.Byte()],
                };
                if (from < 0 || from >= here)
                    throw new InvalidDataException("Binary delta COPY refers to an uninitialized address.");
                near[nextNear] = from;
                nextNear = (nextNear + 1) % near.Length;
                same[from % same.Length] = from;
                if (from < baseLength)
                {
                    int count = Math.Min(length, baseLength - from);
                    source.Copy(checked(baseStart + from), target[..count]);
                    target = target[count..];
                    from += count;
                }
                int index = from - baseLength;
                int written = position + length - target.Length;
                while (!target.IsEmpty)
                {
                    int count = Math.Min(written - index, target.Length);
                    if (count <= 0) throw new InvalidDataException("Binary delta COPY has no bytes to repeat.");
                    decoded.Slice(index, count).CopyTo(target);
                    written += count;
                    target = target[count..];
                }
            }
            position += length;
        }
    }
}
