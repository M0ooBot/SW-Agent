using System.Diagnostics;
using System.Globalization;
using System.Runtime.Loader;
using System.Text;
using SwAgent.Core.Errors;

namespace SwAgent.Host.Query;

/// <summary>
/// Maps what a running query threw to the tool error (DESIGN.md §10.5):
/// <list type="bullet">
/// <item><see cref="ErrorCode.Cancelled"/>: an <see cref="OperationCanceledException"/> once the job's token is set (<c>sw_cancel</c>);</item>
/// <item><see cref="ErrorCode.InvalidArgument"/>: an <see cref="ArgumentException"/> thrown by Kit, for example a refused path (DESIGN.md §9); its message names the argument and says why;</item>
/// <item><see cref="ErrorCode.QueryFailed"/>: anything else; the message is the exception type and message, then the query's own lines on the stack, and no other frames.</item>
/// </list>
/// The runner maps its own failures first (SolidWorks lost or rejecting calls, the deadline) and
/// passes the rest here. The exception is read, not kept, so it does not hold the query's context.
/// </summary>
internal static class QueryFailures
{
    /// <summary>The error for an exception thrown by a query or by the materialisation of its value.</summary>
    /// <param name="exception">What was thrown.</param>
    /// <param name="cancellation">The job's cancellation token.</param>
    /// <returns>The error.</returns>
    internal static QueryError FromException(Exception exception, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is OperationCanceledException && cancellation.IsCancellationRequested)
            return new QueryError(ErrorCode.Cancelled, "The query was cancelled.", []);

        var (thrownByKit, queryLines) = ReadStack(exception);
        if (exception is ArgumentException && thrownByKit)
            return new QueryError(ErrorCode.InvalidArgument, exception.Message, []);

        var message = new StringBuilder(exception.GetType().FullName).Append(": ").Append(exception.Message);
        if (queryLines.Count > 0)
        {
            message.Append(queryLines.Count == 1 ? " (at query line " : " (at query lines ")
                .AppendJoin(", ", queryLines.Select(l => l.ToString(CultureInfo.InvariantCulture)))
                .Append(')');
        }
        return new QueryError(ErrorCode.QueryFailed, message.ToString(), []);
    }

    /// <summary>
    /// Reads the stack of <paramref name="exception"/>: whether it was thrown in Kit (the first
    /// frame in Kit or in a query is Kit's; framework throw helpers above it do not count), and
    /// the query's own lines, innermost first.
    /// </summary>
    private static (bool ThrownByKit, List<int> QueryLines) ReadStack(Exception exception)
    {
        var kit = typeof(Kit).Assembly;
        bool? thrownByKit = null;
        var lines = new List<int>();
        foreach (var frame in new StackTrace(exception, fNeedFileInfo: true).GetFrames())
        {
            var assembly = frame.GetMethod()?.Module.Assembly;
            if (assembly is null)
                continue;
            if (assembly == kit)
            {
                thrownByKit ??= true;
            }
            else if (AssemblyLoadContext.GetLoadContext(assembly) is QueryLoadContext)
            {
                thrownByKit ??= false;
                var line = frame.GetFileLineNumber();
                if (line > 0 && (lines.Count == 0 || lines[^1] != line))
                    lines.Add(line);
            }
        }
        return (thrownByKit ?? false, lines);
    }
}
