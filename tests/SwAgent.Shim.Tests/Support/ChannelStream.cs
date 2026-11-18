using System.Threading.Channels;

namespace SwAgent.Shim.Tests.Support;

/// <summary>
/// One end of an in-memory duplex pipe: what one end writes, the other reads, in order. Disposing
/// an end (or <see cref="CloseOutput"/>) ends the other end's reads; <see cref="Break"/> makes them
/// throw <see cref="IOException"/>, as a broken pipe does.
/// </summary>
internal sealed class ChannelStream : Stream
{
    private readonly Channel<byte[]> _incoming;
    private readonly Channel<byte[]> _outgoing;
    private byte[] _current = [];
    private int _offset;

    private ChannelStream(Channel<byte[]> incoming, Channel<byte[]> outgoing)
    {
        _incoming = incoming;
        _outgoing = outgoing;
    }

    /// <summary>Two connected ends.</summary>
    /// <returns>The ends.</returns>
    public static (ChannelStream A, ChannelStream B) CreatePair()
    {
        var aToB = Channel.CreateUnbounded<byte[]>();
        var bToA = Channel.CreateUnbounded<byte[]>();
        return (new ChannelStream(bToA, aToB), new ChannelStream(aToB, bToA));
    }

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Ends the other end's reads, as closing a pipe does.</summary>
    public void CloseOutput() => _outgoing.Writer.TryComplete();

    /// <summary>Makes the other end's writes fail, as writing to a closed pipe does (this end's reads end).</summary>
    public void CloseInput() => _incoming.Writer.TryComplete();

    /// <summary>Makes the other end's reads fail.</summary>
    public void Break() => _outgoing.Writer.TryComplete(new IOException("The pipe is broken."));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_offset >= _current.Length)
        {
            try
            {
                if (!await _incoming.Reader.WaitToReadAsync(cancellationToken))
                    return 0;
            }
            catch (ChannelClosedException ex) when (ex.InnerException is IOException io)
            {
                throw io;
            }
            if (_incoming.Reader.TryRead(out var next))
            {
                _current = next;
                _offset = 0;
            }
        }
        var count = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, count).CopyTo(buffer);
        _offset += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Write(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
            return;
        if (!_outgoing.Writer.TryWrite(buffer.ToArray()))
            throw new IOException("The other end is closed.");
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            CloseOutput();
        base.Dispose(disposing);
    }
}
