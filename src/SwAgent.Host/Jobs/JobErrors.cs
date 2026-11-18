using System.Reflection;
using System.Runtime.InteropServices;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;

namespace SwAgent.Host.Jobs;

/// <summary>A job that cannot run because no SolidWorks is attached.</summary>
internal sealed class SolidWorksNotAttachedException(string message) : InvalidOperationException(message);

/// <summary>Turns what a job threw into the error the agent sees (DESIGN.md §10.5, SPEC/01 §7.2).</summary>
internal static class JobErrors
{
    /// <summary>Classifies a job's failure.</summary>
    /// <param name="exception">What the job threw.</param>
    /// <param name="cancelRequested">Whether the job's cancellation was requested.</param>
    /// <param name="connectionLost">Whether the attached SolidWorks went away during the job.</param>
    /// <returns>The error.</returns>
    public static JobError Classify(Exception exception, bool cancelRequested, bool connectionLost)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var ex = Unwrap(exception);
        if (connectionLost || ComErrors.IsDisconnect(ex))
            return new(ErrorCode.SwLost, "SolidWorks exited or its connection broke during the call. Check sw_status before going on.");
        if (ex is OperationCanceledException && cancelRequested)
            return new(ErrorCode.Cancelled, "The job was cancelled.");
        if (ex is COMException com && ComErrors.IsRejected(com.HResult))
            return new(ErrorCode.SwRejected, $"SolidWorks kept refusing the call ({ComErrors.Hex(com.HResult)}); it may be busy, showing a dialog, or the user is in a command. Retry shortly.");
        return ex switch
        {
            SolidWorksNotAttachedException => new(ErrorCode.SwNotRunning, ex.Message),
            FileNotFoundException or DirectoryNotFoundException => new(ErrorCode.InvalidArgument, ex.Message),
            ArgumentException => new(ErrorCode.InvalidArgument, ex.Message),
            COMException c => new(ErrorCode.QueryFailed, $"COMException {ComErrors.Hex(c.HResult)}: {c.Message}"),
            _ => new(ErrorCode.QueryFailed, $"{ex.GetType().Name}: {ex.Message}"),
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
