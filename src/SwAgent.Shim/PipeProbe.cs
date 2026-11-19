using System.Runtime.InteropServices;

namespace SwAgent.Shim;

/// <summary>Whether the bridge's pipe is there.</summary>
internal enum PipeState
{
    /// <summary>No pipe of that name: no bridge listens.</summary>
    Absent,

    /// <summary>The pipe exists (an instance is free, or all are busy): connect.</summary>
    Present,
}

/// <summary>Looks for the bridge's pipe without connecting to it.</summary>
internal interface IPipeProbe
{
    /// <summary>Looks once.</summary>
    /// <returns>Whether the pipe is there.</returns>
    PipeState Check();
}

/// <summary>
/// <c>WaitNamedPipe(name, 1)</c> (SPEC/02 §10.3): <c>ERROR_FILE_NOT_FOUND</c> is absent; success or
/// <c>ERROR_SEM_TIMEOUT</c> (every instance busy) is present. Never an open: that would reach the bridge as a
/// session with no hello.
/// </summary>
/// <param name="pipeName">The pipe name, without <c>\\.\pipe\</c>.</param>
internal sealed class NamedPipeProbe(string pipeName) : IPipeProbe
{
    private readonly string _path = @"\\.\pipe\" + pipeName;

    /// <inheritdoc/>
    public PipeState Check() => Classify(ShimNative.WaitNamedPipe(_path, 1), Marshal.GetLastPInvokeError());

    /// <summary>What a <c>WaitNamedPipe</c> outcome means.</summary>
    /// <param name="succeeded">Its return value.</param>
    /// <param name="error">The last error when it failed.</param>
    /// <returns>Absent only for <c>ERROR_FILE_NOT_FOUND</c> (and any other failure but a busy pipe).</returns>
    public static PipeState Classify(bool succeeded, int error) =>
        succeeded || error == ShimNative.ErrorSemTimeout ? PipeState.Present : PipeState.Absent;
}
