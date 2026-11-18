using System.Buffers.Binary;

namespace SwAgent.Core.Ipc;

/// <summary>
/// Length-prefixed message framing on the private worker pipe (SPEC/01 §5.1): each frame is a
/// 4-byte little-endian length, then that many bytes of UTF-8 JSON (<see cref="IpcSerializer"/>).
/// A frame larger than the limit (64 MiB) is a protocol error.
/// </summary>
/// <remarks>
/// <para>Sends may come from several threads (the worker's STA thread and its heartbeat thread);
/// they are serialised so frames never interleave. A send honours its cancellation token only while
/// it waits for its turn; once it starts writing, the whole frame is written in one call, so a
/// cancellation can never leave half a frame on the pipe.</para>
/// <para>Receives are for a single reader. A receive that is cancelled, or fails in any way, faults
/// the channel: the stream position inside the frame is unknown, so every later call throws
/// <see cref="IpcChannelFaultedException"/>. The same holds for a send whose write fails. A faulted
/// channel is finished: close the pipe (on the worker pipe, the bridge kills the worker).</para>
/// <para>Disposing closes the stream; a send or receive in flight then fails, and later calls
/// throw <see cref="ObjectDisposedException"/>.</para>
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
    private Exception? _fault;
    private int _disposed;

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

    /// <summary>Whether a failed or cancelled operation has ended the channel.</summary>
    public bool IsFaulted => Volatile.Read(ref _fault) is not null;

    /// <summary>Sends one message as one frame.</summary>
    /// <param name="message">The message.</param>
    /// <param name="cancellationToken">Cancels the wait for the send lock only; a frame being written is always finished.</param>
    /// <returns>A task that completes when the frame is written and flushed.</returns>
    /// <exception cref="IpcProtocolException">The message is invalid or larger than the frame limit; nothing was written.</exception>
    /// <exception cref="IpcChannelFaultedException">The channel is faulted.</exception>
    /// <exception cref="ObjectDisposedException">The channel is disposed.</exception>
    public async Task SendAsync(IpcMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfFaulted();
        var payload = IpcSerializer.Serialize(message);
        if (payload.Length > _maxFrameBytes)
            throw new IpcProtocolException($"A {payload.Length}-byte message exceeds the {_maxFrameBytes}-byte frame limit.");

        var frame = new byte[HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payload.Length);
        payload.CopyTo(frame, HeaderBytes);

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfFaulted();
            await _stream.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
            await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not IpcChannelFaultedException)
        {
            Fault(ex);
            throw;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Receives the next message.</summary>
    /// <param name="cancellationToken">Cancels the receive, and with it the channel (see remarks).</param>
    /// <returns>The message, or null when the stream ended cleanly between frames.</returns>
    /// <exception cref="IpcProtocolException">An empty or oversized frame, a frame cut short, or JSON that is not a valid message.</exception>
    /// <exception cref="IpcChannelFaultedException">The channel is faulted.</exception>
    /// <exception cref="ObjectDisposedException">The channel is disposed.</exception>
    public async Task<IpcMessage?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfFaulted();
        try
        {
            return await ReceiveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not IpcChannelFaultedException)
        {
            Fault(ex);
            throw;
        }
    }

    // The send lock is not disposed: a send in flight still releases it after its write fails.
    // SemaphoreSlim holds no unmanaged resource unless its AvailableWaitHandle is used, and it is not.

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (!_leaveOpen)
            await _stream.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (!_leaveOpen)
            _stream.Dispose();
    }

    private async Task<IpcMessage?> ReceiveCoreAsync(CancellationToken cancellationToken)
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

    private void Fault(Exception cause) => Interlocked.CompareExchange(ref _fault, cause, null);

    private void ThrowIfFaulted()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _fault) is { } fault)
            throw new IpcChannelFaultedException("The channel is faulted by an earlier failed or cancelled operation; close it.", fault);
    }
}
