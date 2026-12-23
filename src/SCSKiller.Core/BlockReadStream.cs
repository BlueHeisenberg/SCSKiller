namespace SCSKiller.Core;

/// <summary>Reads decoded blocks in order. The producer can reuse its buffer once the current block has been read.</summary>
internal sealed class BlockReadStream(long length, Func<ReadOnlyMemory<byte>> readBlock, CancellationToken ct) : Stream
{
    ReadOnlyMemory<byte> pending;
    long position;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => position; set => throw new NotSupportedException(); }

    public override int Read(Span<byte> destination)
    {
        if (destination.IsEmpty || position == length) return 0;
        if (pending.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            pending = readBlock();
            if (pending.IsEmpty || pending.Length > length - position)
                throw new InvalidDataException("Decoded block disagrees with the stream length.");
        }
        int count = Math.Min(destination.Length, pending.Length);
        pending.Span[..count].CopyTo(destination);
        pending = pending[count..];
        position += count;
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
