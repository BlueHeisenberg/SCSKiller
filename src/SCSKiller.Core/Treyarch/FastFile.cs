using System.Buffers.Binary;
using System.Text;
using CUE4Parse.Compression;
using CUE4Parse.UE4.Exceptions;
using SCSKiller.Core.App;

namespace SCSKiller.Core.Treyarch;

/// <summary>Black Ops 4 retail FastFiles contain a 0x840-byte header and a stream of independently compressed blocks.
/// Layout reference: Atian Tools, fastfile_data_tre.hpp (XFileBO4_0x27F and DBStreamHeader).
/// The installed base assets use Oodle. See <see cref="FastFileDelta"/> for binary patches.</summary>
internal static class FastFile
{
    internal const int HeaderSize = 0x840;
    const int MaxBlock = 64 << 20;
    const int Page = 8 << 20;
    const byte Stored = 0, DeltaZlib = 6, OodleKraken = 8;

    internal readonly record struct Header(string Name, long Size, byte Codec, bool Encrypted)
    {
        public bool IsDelta => !Encrypted && Codec == DeltaZlib;
        public string? Unsupported => Encrypted ? "encrypted FastFile"
            : Codec == DeltaZlib ? "binary delta FastFile"
            : Codec is not (Stored or OodleKraken) ? $"unknown FastFile compression {Codec}"
            : null;
    }

    internal static ReadOnlySpan<byte> Magic => "TAff0000"u8;

    internal static Header? Describe(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize || !bytes.StartsWith(Magic) || U32(bytes, 8) != 0x27F) return null;
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(bytes[0x490..]);
        if (size is 0 or > long.MaxValue) return null;
        var name = bytes.Slice(0x6F0, 64);
        int end = name.IndexOf((byte)0);
        return new(Encoding.ASCII.GetString(end < 0 ? name : name[..end]), (long)size, bytes[13], bytes[15] != 0);
    }

    internal static Stream Open(Stream source, Header expected, CancellationToken ct)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        source.ReadExactly(header);
        if (Describe(header) != expected || expected.Unsupported != null)
            throw new InvalidDataException("FastFile header changed or is unsupported.");
        if (expected.Codec == OodleKraken) Codecs.Load(zlib: false);

        byte[] packed = [], decoded = [];
        long remaining = expected.Size;
        return new BlockReadStream(expected.Size, ReadBlock, ct);

        ReadOnlyMemory<byte> ReadBlock()
        {
            Span<byte> block = stackalloc byte[16];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long start = source.Position;
                source.ReadExactly(block);
                uint stored = U32(block, 0), size = U32(block, 4), padded = U32(block, 8);
                if (U32(block, 12) != start)
                    throw new InvalidDataException("FastFile block position disagrees with its header.");
                if (size == 0)
                {
                    Skip(source, (Page - source.Position % Page) % Page);
                    continue;
                }
                if (stored is 0 or > MaxBlock || size > MaxBlock || size > remaining || stored > padded
                    || padded > source.Length - source.Position)
                    throw new InvalidDataException("FastFile block size is outside the stream.");

                int n = (int)size, input = (int)stored;
                if (decoded.Length < n) decoded = new byte[n];
                if (expected.Codec == Stored)
                {
                    if (n != input) throw new InvalidDataException("Stored FastFile block length disagrees with its header.");
                    source.ReadExactly(decoded.AsSpan(0, n));
                }
                else
                {
                    if (packed.Length < input) packed = new byte[input];
                    source.ReadExactly(packed.AsSpan(0, input));
                    DecodeOodle(packed, input, decoded, n);
                }
                Skip(source, padded - stored);
                remaining -= n;
                return decoded.AsMemory(0, n);
            }
        }
    }

    static void DecodeOodle(byte[] source, int size, byte[] destination, int expected)
    {
        try
        {
            if (OodleHelper.Instance is { } native)
            {
                if (native.Decompress(source.AsSpan(0, size), destination.AsSpan(0, expected)) != expected)
                    throw new InvalidDataException("Oodle block didn't decompress to its declared size.");
            }
            else Compression.Decompress(source, 0, size, destination, 0, expected, CompressionMethod.Oodle);
        }
        catch (Exception e) when (e is ParserException or ArgumentException)
        {
            throw new InvalidDataException("Could not decompress a FastFile Oodle block.", e);
        }
    }

    static void Skip(Stream source, long count)
    {
        if (count > source.Length - source.Position) throw new EndOfStreamException();
        Span<byte> buffer = stackalloc byte[4096];
        while (count > 0)
        {
            int take = (int)Math.Min(count, buffer.Length);
            source.ReadExactly(buffer[..take]);
            count -= take;
        }
    }

    static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
}
