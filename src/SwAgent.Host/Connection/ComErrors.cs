using System.Globalization;
using System.Runtime.InteropServices;

namespace SwAgent.Host.Connection;

/// <summary>The COM failures the worker tells apart (ported from SW File Manager's <c>SwConnector</c>).</summary>
internal static class ComErrors
{
    [ThreadStatic]
    private static Action? _faultSink; // the running job's counter, installed on the STA for its work (CountServerFaults)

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

    /// <summary>RPC_E_DISCONNECTED: the object was cut off from its clients. A closed document gives it too.</summary>
    public const int ObjectDisconnected = unchecked((int)0x80010108);

    private const string DocumentClosedKey = "SwAgent.DocumentClosed";

    /// <summary>Whether an HRESULT means SolidWorks is gone (its process exited or its connection broke).</summary>
    /// <param name="hr">The HRESULT.</param>
    /// <returns>True for the RPC failures that mean the server is gone (RPC_E_SERVERFAULT is not one; it is reported to <see cref="CountServerFaults"/>).</returns>
    public static bool IsDisconnect(int hr)
    {
        if (hr == ServerFault)
            _faultSink?.Invoke();
        return unchecked((uint)hr) is
            0x80010007u    // RPC_E_SERVERDIED
            or 0x8001000Au // RPC_E_CONNECTION_TERMINATED
            or 0x80010108u // RPC_E_DISCONNECTED
            or 0x80010012u // RPC_E_SERVER_DIED_DNE
            or 0x800706BAu // RPC_S_SERVER_UNAVAILABLE
            or 0x800706BEu // RPC_S_CALL_FAILED
            or 0x800706BFu // RPC_S_CALL_FAILED_DNE
            or 0x80080005u; // CO_E_SERVER_EXEC_FAILURE
    }

    /// <summary>
    /// Whether an exception's only disconnect is RPC_E_DISCONNECTED, an object cut off from its client: a closed document
    /// gives it for its own objects, as a lost SolidWorks does, so only asking the application tells which.
    /// </summary>
    internal static bool IsObjectDisconnect(Exception exception)
    {
        var found = false;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is COMException com && IsDisconnect(com.HResult))
            {
                if (com.HResult != ObjectDisconnected)
                    return false;
                found = true;
            }
        }
        return found;
    }

    /// <summary>Records on the exception that the application answered after it: what was closed was a document.</summary>
    internal static void MarkDocumentClosed(Exception exception) => exception.Data[DocumentClosedKey] = true;

    /// <summary>Whether <see cref="MarkDocumentClosed"/> was recorded anywhere in the chain.</summary>
    internal static bool IsDocumentClosed(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.Data[DocumentClosedKey] is true)
                return true;
        }
        return false;
    }

    /// <summary>Whether an HRESULT means SolidWorks refused the call (busy, or showing a dialog).</summary>
    /// <param name="hr">The HRESULT.</param>
    /// <returns>True for RPC_E_CALL_REJECTED and RPC_E_SERVERCALL_RETRYLATER.</returns>
    public static bool IsRejected(int hr) => hr is CallRejected or ServerCallRetryLater;

    /// <summary>Recognizes a busy COM server even when a caller annotated the failed native operation.</summary>
    internal static int? RejectedHResult(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is COMException com && IsRejected(com.HResult))
                return com.HResult;
        }
        return null;
    }

    /// <summary>
    /// Whether an exception contains a <see cref="COMException"/> with a disconnect HRESULT.
    /// A released wrapper (<see cref="InvalidComObjectException"/>) is a worker bug.
    /// The process watch independently reports when SolidWorks exits.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns>True for a disconnect HRESULT.</returns>
    public static bool IsDisconnect(Exception exception)
    {
        NoteServerFault(exception);
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is COMException com && IsDisconnect(com.HResult))
                return true;
        }
        return false;
    }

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
            {
                _faultSink?.Invoke();
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Reports every RPC_E_SERVERFAULT the checks of this class see on this thread to <paramref name="onFault"/> until
    /// disposed (issue #12). The worker's catch sites all ask one of these checks, also where a failure is then swallowed
    /// or reported under another code, so a job that installs this on the STA for its work learns that SolidWorks failed
    /// inside one of its calls.
    /// </summary>
    /// <param name="onFault">Called at least once for each fault seen: one failure may be checked several times, so count whether, not how many.</param>
    /// <returns>What restores the previous sink.</returns>
    public static IDisposable CountServerFaults(Action onFault)
    {
        ArgumentNullException.ThrowIfNull(onFault);
        var previous = _faultSink;
        _faultSink = onFault;
        return new SinkScope(previous);
    }

    /// <summary>Reports the exception to <see cref="CountServerFaults"/> when it, or one it wraps, is RPC_E_SERVERFAULT; for catch filters that ask nothing else here.</summary>
    /// <param name="exception">The exception.</param>
    public static void NoteServerFault(Exception exception) => _ = IsServerFault(exception);

    private sealed class SinkScope(Action? previous) : IDisposable
    {
        public void Dispose() => _faultSink = previous;
    }

    /// <summary>An HRESULT as text: <c>0x80010108</c>.</summary>
    /// <param name="hr">The HRESULT.</param>
    /// <returns>The text.</returns>
    public static string Hex(int hr) => "0x" + hr.ToString("X8", CultureInfo.InvariantCulture);
}
