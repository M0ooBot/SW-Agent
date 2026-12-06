using System.Globalization;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Worker;

/// <summary>
/// When the bridge must have decided one write boundary request (DESIGN.md §12.3): the request's deadline, from the moment the
/// private reader received it, on the bridge's monotonic clock. The decision is the last check before the durable write: a
/// request decided at or before the deadline is committed even when the write itself, and so the reply, finishes later. The
/// worker waits for that reply, so lateness never splits the two sides.
/// </summary>
internal readonly record struct WriteBoundaryDeadline(TimeProvider Time, long ReceivedAt, TimeSpan Allowed)
{
    /// <summary>Starts the deadline of a request just received.</summary>
    public static WriteBoundaryDeadline Start(TimeProvider time, WriteBoundaryRequest request) =>
        new(time, time.GetTimestamp(), TimeSpan.FromMilliseconds(request.DeadlineMs));

    /// <summary>The time a decision may still start: zero at the deadline itself, which still allows one.</summary>
    public TimeSpan Remaining => Allowed - Time.GetElapsedTime(ReceivedAt);

    /// <summary>How long a lock may be waited for before the request is refused instead.</summary>
    public TimeSpan LockWait => Remaining is { Ticks: > 0 } left ? left : TimeSpan.Zero;

    /// <summary>Whether the deadline has passed, so the request must be refused.</summary>
    public bool HasPassed => Remaining < TimeSpan.Zero;

    /// <summary>The refusal of a request whose deadline passed before the bridge could decide it.</summary>
    public string Refusal(WriteBoundaryStage next) => string.Create(CultureInfo.InvariantCulture,
        $"The bridge did not decide the {Name(next)} boundary within {Allowed.TotalSeconds:0.###} s of the request, so the change did not enter {Name(next)}.");

    private static string Name(WriteBoundaryStage stage) => stage switch
    {
        WriteBoundaryStage.Backup => "backup",
        WriteBoundaryStage.Acting => "acting",
        WriteBoundaryStage.Verifying => "verifying",
        _ => throw new ArgumentOutOfRangeException(nameof(stage)),
    };
}
