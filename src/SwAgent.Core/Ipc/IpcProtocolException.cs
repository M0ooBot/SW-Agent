namespace SwAgent.Core.Ipc;

/// <summary>
/// The peer broke the pipe protocol: an oversized or empty frame, a frame cut short, JSON that is
/// not a known message. On the worker pipe this kills the worker (SPEC/01 §5.1).
/// </summary>
public sealed class IpcProtocolException : IOException
{
    /// <summary>Creates the exception.</summary>
    public IpcProtocolException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What was wrong.</param>
    public IpcProtocolException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    /// <param name="message">What was wrong.</param>
    /// <param name="innerException">The cause.</param>
    public IpcProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
