using System.Globalization;
using System.Runtime.InteropServices;

namespace SwAgent.Host.Connection;

/// <summary>The COM failures the worker tells apart (ported from SW File Manager's <c>SwConnector</c>).</summary>
internal static class ComErrors
{
    /// <summary>RPC_E_CALL_REJECTED: the server refused the call (the message filter gave up retrying).</summary>
    public const int CallRejected = unchecked((int)0x80010001);

    /// <summary>RPC_E_SERVERCALL_RETRYLATER: the server is busy.</summary>
    public const int ServerCallRetryLater = unchecked((int)0x8001010A);

    /// <summary>
    /// RPC_E_SERVERFAULT: the server raised an exception inside the call. From SolidWorks it means SolidWorks failed
    /// internally and COM absorbed it: on 2026-11-26 an access violation in <c>slduiu.dll</c> (Application log event 1000
    /// at the same second) came back as this, and SolidWorks kept running, damaged (issue #12). It is not a disconnect.
    /// </summary>
    public const int ServerFault = unchecked((int)0x80010105);

    /// <summary>Whether an HRESULT means SolidWorks is gone (its process exited or its connection broke).</summary>
    /// <param name="hr">The HRESULT.</param>
    /// <returns>True for the RPC failures that mean the server is gone.</returns>
    public static bool IsDisconnect(int hr) => unchecked((uint)hr) is
        0x80010007u    // RPC_E_SERVERDIED
        or 0x8001000Au // RPC_E_CONNECTION_TERMINATED
        or 0x80010108u // RPC_E_DISCONNECTED
        or 0x80010012u // RPC_E_SERVER_DIED_DNE
        or 0x800706BAu // RPC_S_SERVER_UNAVAILABLE
        or 0x800706BEu // RPC_S_CALL_FAILED
        or 0x800706BFu // RPC_S_CALL_FAILED_DNE
        or 0x80080005u; // CO_E_SERVER_EXEC_FAILURE

    /// <summary>Whether an HRESULT means SolidWorks refused the call (busy, or showing a dialog).</summary>
    /// <param name="hr">The HRESULT.</param>
    /// <returns>True for RPC_E_CALL_REJECTED and RPC_E_SERVERCALL_RETRYLATER.</returns>
    public static bool IsRejected(int hr) => hr is CallRejected or ServerCallRetryLater;

    /// <summary>
    /// Whether an exception means SolidWorks is gone: a <see cref="COMException"/> with a disconnect
    /// HRESULT. A released wrapper (<see cref="InvalidComObjectException"/>) is a bug in the worker,
    /// not a lost SolidWorks; the process watch reports a real exit.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns>True for a disconnect HRESULT.</returns>
    public static bool IsDisconnect(Exception exception) =>
        exception is COMException com && IsDisconnect(com.HResult);

    /// <summary>
    /// Whether an exception, or one it wraps, is RPC_E_SERVERFAULT (<see cref="ServerFault"/>): SolidWorks failed inside
    /// the call and is still running. Kit or a script may have wrapped the <see cref="COMException"/>, so the whole
    /// chain of inner exceptions is looked at.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns>True when a <see cref="COMException"/> with that HRESULT is in the chain.</returns>
    public static bool IsServerFault(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex is AggregateException { InnerExceptions.Count: 1 } single ? single.InnerExceptions[0] : ex.InnerException)
        {
            if (ex is COMException { HResult: ServerFault })
                return true;
        }
        return false;
    }

    /// <summary>An HRESULT as text: <c>0x80010108</c>.</summary>
    /// <param name="hr">The HRESULT.</param>
    /// <returns>The text.</returns>
    public static string Hex(int hr) => "0x" + hr.ToString("X8", CultureInfo.InvariantCulture);
}
