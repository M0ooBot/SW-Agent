using SwHiddenOpen;
using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>A job that cannot run because no SolidWorks is attached.</summary>
internal sealed class SolidWorksNotAttachedException(string message) : InvalidOperationException(message);

/// <summary>Turns what a job threw into the error the agent sees (DESIGN.md §10.5, SPEC/01 §7.2).</summary>
internal static class JobErrors
{
    // OpenDoc6 load errors that say the file named is not one this SolidWorks can open.
    private const int CallersFileErrors =
        (int)swFileLoadError_e.swFutureVersion | (int)swFileLoadError_e.swFileNotFoundError | (int)swFileLoadError_e.swInvalidFileTypeError;

    /// <summary>What the agent is told when SolidWorks failed inside the call (RPC_E_SERVERFAULT, issue #12).</summary>
    internal const string ServerFaultMessage =
        "SolidWorks failed inside the call (RPC_E_SERVERFAULT, 0x80010105): it may have crashed internally and is still running, " +
        "possibly damaged. Stop here: do not retry or make further changes in this SolidWorks session. Tell the user to save their work " +
        "if they can and restart SolidWorks. sw_status shows health \"restart_recommended\" for this SolidWorks.";

    /// <summary>What the agent is told when SolidWorks failed inside a call the job caught and carried on past (issue #12).</summary>
    internal const string ServerFaultCaughtMessage =
        "SolidWorks failed inside a call this job made and caught (RPC_E_SERVERFAULT, 0x80010105); the job carried on. " +
        "SolidWorks may be damaged: watch for odd behaviour. sw_status shows it as a health warning.";

    /// <summary>What a job says when SolidWorks is gone.</summary>
    internal const string LostMessage = "SolidWorks exited or its connection broke during the call. Check sw_status before going on.";

    /// <summary>What a job says when a document was closed under it and SolidWorks is still there.</summary>
    internal const string DocumentClosedMessage = "A document was closed while SW-Agent was working on it.";

    /// <summary>Classifies a job's failure.</summary>
    /// <param name="exception">What the job threw.</param>
    /// <param name="cancelRequested">Whether the job's cancellation was requested.</param>
    /// <param name="connectionLost">Whether the attached SolidWorks went away during the job.</param>
    /// <returns>The error.</returns>
    public static JobError Classify(Exception exception, bool cancelRequested, bool connectionLost)
    {
        if (ClassifyKnown(exception, cancelRequested, connectionLost) is { } known)
            return known;
        var ex = Unwrap(exception);
        return ex is COMException c
            ? new(ErrorCode.QueryFailed, $"COMException {ComErrors.Hex(c.HResult)}: {c.Message}") { RuleId = SafetyRules.RuleOf(exception) }
            : new(ErrorCode.QueryFailed, $"{ex.GetType().Name}: {ex.Message}") { RuleId = SafetyRules.RuleOf(exception) };
    }

    /// <summary>
    /// The failures the runner classifies itself, whatever code ran: SolidWorks lost, failing inside a
    /// call (<see cref="ErrorCode.SwFaulted"/>: not lost, it keeps running), rejecting calls or not
    /// attached, the job cancelled, and the arguments and files Kit or the worker refused. A
    /// query's other failures are its own (<see cref="Query.QueryFailures"/>); a tool's are
    /// <c>query_failed</c> (<see cref="Classify"/>).
    /// </summary>
    /// <param name="exception">What the job threw.</param>
    /// <param name="cancelRequested">Whether the job's cancellation was requested.</param>
    /// <param name="connectionLost">Whether the attached SolidWorks went away during the job.</param>
    /// <returns>The error, or null when the failure is none of these.</returns>
    public static JobError? ClassifyKnown(Exception exception, bool cancelRequested, bool connectionLost)
    {
        ArgumentNullException.ThrowIfNull(exception);
        // Only a code the refusal itself decides carries its rule: a lost, faulted, rejecting or cancelled call is about the call,
        // whatever the exception was carrying.
        return ClassifyKnownCore(exception, cancelRequested, connectionLost) is { } known
            ? known.Code is ErrorCode.InvalidArgument or ErrorCode.UserBusy or ErrorCode.VerifyFailed or ErrorCode.SwBusy
                ? known with { RuleId = known.RuleId ?? SafetyRules.RuleOf(exception) }
                : known
            : null;
    }

    private static JobError? ClassifyKnownCore(Exception exception, bool cancelRequested, bool connectionLost)
    {
        var ex = Unwrap(exception);
        // connectionLost is the caller's answer (SolidWorksConnection.SurvivedDisconnect): a disconnect it did not survive, or
        // did not ask about, is a lost SolidWorks.
        if (connectionLost || (ComErrors.IsDisconnect(ex) && !ComErrors.IsDocumentClosed(exception)))
            return new(ErrorCode.SwLost, LostMessage);
        if (ComErrors.IsServerFault(exception))
            return new(ErrorCode.SwFaulted, ServerFaultMessage);
        if (ex is OperationCanceledException && cancelRequested)
            return new(ErrorCode.Cancelled, "The job was cancelled.");
        if (ComErrors.RejectedHResult(ex) is { } rejected)
            return new(ErrorCode.SwRejected, $"SolidWorks kept refusing the call ({ComErrors.Hex(rejected)}); it may be busy, showing a dialog, or the user is in a command. Retry shortly.");
        return ex switch
        {
            ExtensionExecutionException extension => new(ErrorCode.ExtensionFailed, extension.Message, extension.Result),
            CleanupStageInterrupted interrupted => interrupted.Error,
            UserBusyException or WritePreflight.BusyException => new(ErrorCode.UserBusy, ex.Message),
            HiddenOpenBusyException => new(ErrorCode.SwBusy, ex.Message),
            SolidWorksNotAttachedException => new(ErrorCode.SwNotRunning, ex.Message),
            ReadCleanupVerificationException => new(ErrorCode.VerifyFailed, ex.Message),
            // SPEC/11 S0d: reading a lightweight component's file would resolve it; refused before any open, in every mode.
            LightweightComponentException => new(ErrorCode.PreflightFailed, ex.Message) { RuleId = SafetyRules.ScopeReadLightweight },

            // Only arguments Kit or the worker refused itself, and files SolidWorks says are not for
            // it: an ArgumentException or FileNotFoundException the interop raises for a SolidWorks
            // HRESULT (E_INVALIDARG, a missing file it was asked about) is SolidWorks failing.
            KitArgumentException or KitFileNotFoundException or DocumentNameConflictException => new(ErrorCode.InvalidArgument, ex.Message),
            DocumentOpenException open when (open.LoadError & CallersFileErrors) != 0 => new(ErrorCode.InvalidArgument, ex.Message),
            _ => null,
        };
    }

    private static Exception Unwrap(Exception exception)
    {
        var ex = exception;
        while (true)
        {
            switch (ex)
            {
                case AggregateException { InnerExceptions.Count: 1 } aggregate:
                    ex = aggregate.InnerExceptions[0];
                    continue;
                case TargetInvocationException { InnerException: { } inner }:
                    ex = inner;
                    continue;
                default:
                    return ex;
            }
        }
    }
}
