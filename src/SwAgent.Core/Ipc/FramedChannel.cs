using System.Buffers.Binary;

namespace SwAgent.Core.Ipc;

/// <summary>
/// Length-prefixed message framing on the private worker pipe (SPEC/01 §5.1): each frame is a
/// 4-byte little-endian length, then that many bytes of UTF-8 JSON (<see cref="IpcSerializer"/>).
/// A frame larger than the limit (64 MiB) is a protocol error.
/// </summary>
/// <remarks>
/// Sends may come from several threads (the worker's STA thread and its heartbeat thread); they
/// are serialised so frames never interleave. Receives are for a single reader.
/// </remarks>
public sealed class FramedChannel : IAsyncDisposable, IDisposable
{
    /// <summary>The largest frame payload allowed: 64 MiB.</summary>
    public const int MaxFrameBytes = 64 * 1024 * 1024;

    private const int HeaderBytes = 4;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly int _maxFrameBytes;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly byte[] _header = new byte[HeaderBytes];

    /// <summary>Frames messages on <paramref name="stream"/>.</summary>
    /// <param name="stream">A connected duplex stream (the pipe).</param>
    /// <param name="leaveOpen">Whether disposing this leaves the stream open.</param>
    /// <param name="maxFrameBytes">The frame limit; <see cref="MaxFrameBytes"/> unless a test needs a smaller one.</param>
    public FramedChannel(Stream stream, bool leaveOpen = false, int maxFrameBytes = MaxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFrameBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxFrameBytes, MaxFrameBytes);
        _stream = stream;
        _leaveOpen = leaveOpen;
        _maxFrameBytes = maxFrameBytes;
    }

    /// <summary>Sends one message as one frame.</summary>
    /// <param name="message">The message.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>A task that completes when the frame is written and flushed.</returns>
    /// <exception cref="IpcProtocolException">The message is larger than the frame limit; nothing was written.</exception>
    public async Task SendAsync(IpcMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var payload = IpcSerializer.Serialize(message);
        if (payload.Length > _maxFrameBytes)
            throw new IpcProtocolException($"A {payload.Length}-byte message exceeds the {_maxFrameBytes}-byte frame limit.");

        var header = new byte[HeaderBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Receives the next message.</summary>
    /// <param name="cancellationToken">Cancels the receive.</param>
    /// <returns>The message, or null when the stream ended cleanly between frames.</returns>
    /// <exception cref="IpcProtocolException">An empty or oversized frame, a frame cut short, or JSON that is not a message.</exception>
    public async Task<IpcMessage?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        var read = await _stream.ReadAtLeastAsync(_header, HeaderBytes, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0)
            return null;
        if (read < HeaderBytes)
            throw new IpcProtocolException($"The stream ended inside a frame header ({read} of {HeaderBytes} bytes).");

        var length = BinaryPrimitives.ReadUInt32LittleEndian(_header);
        if (length == 0)
            throw new IpcProtocolException("An empty frame.");
        if (length > (uint)_maxFrameBytes)
            throw new IpcProtocolException($"A {length}-byte frame exceeds the {_maxFrameBytes}-byte frame limit.");

        var payload = new byte[length];
        try
        {
            await _stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new IpcProtocolException($"The stream ended inside a {length}-byte frame.", ex);
        }
        return IpcSerializer.Deserialize(payload);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (!_leaveOpen)
            await _stream.DisposeAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (!_leaveOpen)
            _stream.Dispose();
        _sendLock.Dispose();
    }
}
