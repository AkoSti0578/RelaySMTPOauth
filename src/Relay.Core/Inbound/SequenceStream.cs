using System.Buffers;

namespace Relay.Core.Inbound;

/// <summary>Read-only stream over a <see cref="ReadOnlySequence{T}"/> (avoids copying large messages).</summary>
internal sealed class SequenceStream : Stream
{
    private ReadOnlySequence<byte> _remaining;

    public SequenceStream(ReadOnlySequence<byte> sequence)
    {
        _remaining = sequence;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var length = (int)Math.Min(buffer.Length, _remaining.Length);
        if (length == 0)
        {
            return 0;
        }

        _remaining.Slice(0, length).CopyTo(buffer);
        _remaining = _remaining.Slice(length);
        return length;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
