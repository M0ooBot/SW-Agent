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

    /// <summary>An HRESULT as text: <c>0x80010108</c>.</summary>
    /// <param name="hr">The HRESULT.</param>
    /// <returns>The text.</returns>
    public static string Hex(int hr) => "0x" + hr.ToString("X8", CultureInfo.InvariantCulture);
}
