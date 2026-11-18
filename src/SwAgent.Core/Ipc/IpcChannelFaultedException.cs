namespace SwAgent.Core.Ipc;

/// <summary>
/// A <see cref="FramedChannel"/> is faulted: an earlier receive was cancelled or failed, or a write
/// failed, so the position in the stream is unknown. The channel cannot be used again.
/// </summary>
public sealed class IpcChannelFaultedException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public IpcChannelFaultedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What happened.</param>
    public IpcChannelFaultedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the failure that faulted the channel.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The failure that faulted the channel.</param>
    public IpcChannelFaultedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
