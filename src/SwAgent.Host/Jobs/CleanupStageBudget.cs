using System.Text.Json;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;

namespace SwAgent.Host.Jobs;

internal sealed class CleanupStageBudget(BridgeJobClock clock, CancellationToken cancel, CancellationToken releaseInput = default)
{
    // The active watchdog samples every 500 ms and the scheduler adjudicates every 250 ms.
    // Leave another scheduler interval for the pipe. This wait does not suspend the hard deadline.
    private static readonly TimeSpan RefreshWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan UnwindAllowance = TimeSpan.FromSeconds(3);
#if DEBUG && HOLD_OFF_PROBE
    private static int _fixtureStopConsumed;
    internal bool FixtureMode { get; init; }
#endif

    internal CleanupStageGuard For(AgentDocumentArtifact artifact, double contentMilliseconds,
        Func<bool>? isHolding = null, Func<bool>? wasInputReleased = null) => (stage, operation) =>
    {
        RequireAvailable(isHolding, wasInputReleased);
        var estimate = Estimate(operation, contentMilliseconds);
        var sample = clock.Read();
        RequireClock(sample);
        if (sample.Paused || sample.Remaining < estimate)
        {
            // A dialog can return on the STA before the pipe reader receives its adjusted deadline.
            var refresh = sample.Paused ? RefreshWindow : sample.Remaining - UnwindAllowance;
            if (refresh > TimeSpan.Zero)
                clock.WaitForBudget(estimate, refresh < RefreshWindow ? refresh : RefreshWindow,
                    UnwindAllowance, isHolding, cancel, isHolding is null ? default : releaseInput);
        }
        RequireAvailable(isHolding, wasInputReleased);
        sample = clock.Read();
        RequireClock(sample);
#if DEBUG && HOLD_OFF_PROBE
        if (FixtureMode && isHolding is not null && ConsumeFixtureStop(artifact, stage))
        {
            RequireAvailable(isHolding, wasInputReleased);
            sample = clock.Read();
            RequireClock(sample);
            estimate = TimeSpan.FromMilliseconds(Math.Max(1, sample.Remaining.TotalMilliseconds + 1));
        }
#endif
        if (sample.Paused)
            throw new CleanupStageInterrupted(ErrorCode.UserBusy, "SolidWorks is still reported busy after the dialog. Remaining artifacts were kept.");
        if (sample.Remaining < estimate)
            throw new CleanupBudgetStop(artifact, stage, estimate, sample.Remaining);
    };

    internal void RequireAvailable(Func<bool>? isHolding, Func<bool>? wasInputReleased) =>
        RequireAvailable(clock, isHolding, () => releaseInput.IsCancellationRequested || wasInputReleased?.Invoke() == true, cancel);

    internal static void RequireAvailable(BridgeJobClock? clock, Func<bool>? isHolding, Func<bool>? wasInputReleased,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (isHolding is not null && wasInputReleased?.Invoke() == true)
            throw CleanupStageInterrupted.InputReleased();
        if (clock is not null)
            RequireClock(clock.Read());
        if (isHolding?.Invoke() != false)
            return;

        // The hook may lose its lease between the first clock sample and reading its held state.
        if (wasInputReleased?.Invoke() == true)
            throw CleanupStageInterrupted.InputReleased();
        if (clock is not null)
            RequireClock(clock.Read());
        throw new CleanupStageInterrupted(ErrorCode.UserBusy,
            "SolidWorks input could no longer be verified as held. Remaining artifacts were kept.");
    }

#if DEBUG && HOLD_OFF_PROBE
    private static bool ConsumeFixtureStop(AgentDocumentArtifact artifact, string stage)
    {
        if (Volatile.Read(ref _fixtureStopConsumed) != 0 ||
            Environment.GetEnvironmentVariable("SWAGENT_TEST_CLEANUP_BUDGET_ARM_FILE") is not { } path ||
            !Path.IsPathFullyQualified(path) || !File.Exists(path))
            return false;
        try
        {
            return File.ReadAllLines(path) is [var reference, var document, var armedStage] &&
                reference == artifact.ArtifactRef && document == artifact.Document.DocumentRef && armedStage == stage &&
                Interlocked.CompareExchange(ref _fixtureStopConsumed, 1, 0) == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
#endif

    private static void RequireClock(BridgeJobClock.Reading sample)
    {
        if (sample.LeaseExpired)
            throw new CleanupStageInterrupted(ErrorCode.BridgeUnavailable, "The bridge job clock was lost during owned cleanup.");
    }

    internal static T ReadContent<T>(StageTiming? timing, CleanupStageGuard? guard, string stage, Func<T> read) =>
        timing.Time(stage, () =>
        {
            guard?.Invoke(stage, CleanupNativeOperation.Content);
            return read();
        });

    internal static TimeSpan Estimate(CleanupNativeOperation operation, double contentMilliseconds)
    {
        // Worst ratios in the 36 U3a portable per-call traces, relative to the final ownership content read:
        // content 1.846, save 0.129, reopen 0.227, coincidence 0.107, one Boolean 0.245.
        // Creation captures an independent body without running Boolean operations.
        var ratio = operation switch
        {
            CleanupNativeOperation.Content => 2,
            CleanupNativeOperation.Save => 0.20,
            CleanupNativeOperation.Reopen => 0.30,
            CleanupNativeOperation.Coincidence => 0.15,
            CleanupNativeOperation.Boolean => 0.35,
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        return UnwindAllowance + TimeSpan.FromMilliseconds(Math.Ceiling(contentMilliseconds * ratio));
    }
}

// Stage interruption must bypass evidence readers that interpret IOException as geometric mismatch.
internal sealed class CleanupStageInterrupted(ErrorCode code, string message, bool inputWasReleased = false) : Exception(message)
{
    internal JobError Error => new(code, Message);
    internal bool InputWasReleased => inputWasReleased;

    internal static CleanupStageInterrupted InputReleased() =>
        new(ErrorCode.UserBusy, "SolidWorks input was released. Remaining artifacts were kept.", inputWasReleased: true);
}

internal sealed record CleanupUnverifiedCheckpoint(string ArtifactRef, string DirectoryPath, string Reason);

internal sealed record CleanupBudgetCheckpoint(string ArtifactRef, string CheckpointId, string CopyPath, string ManifestPath,
    string? Sha256 = null);

internal sealed class CleanupBudgetStop(AgentDocumentArtifact artifact, string stage, TimeSpan estimate, TimeSpan remaining)
    : Exception(FormattableString.Invariant(
        $"Artifact '{artifact.ArtifactRef}' was not closed. Cleanup stopped before {stage}; it needs an estimated {estimate.TotalMilliseconds:F0} ms ({Math.Max(0, remaining.TotalMilliseconds):F0} ms remained)."))
{
    internal CleanupBudgetCheckpoint[] Checkpoints { get; set; } = [];
    internal List<CleanupUnverifiedCheckpoint> UnverifiedCheckpoints { get; } = [];
    internal string? IncompleteCheckpoint { get; set; }
    internal string? RetirementFailure { get; set; }

    internal JobFinding Finding() => new("cleanupBudgetStop", artifact.ArtifactRef,
        JsonSerializer.Serialize(new
        {
            stage,
            documentRef = artifact.Document.DocumentRef,
            estimatedMilliseconds = estimate.TotalMilliseconds,
            remainingMilliseconds = Math.Max(0, remaining.TotalMilliseconds),
            checkpoints = Checkpoints,
            unverifiedCheckpoints = UnverifiedCheckpoints,
            incompleteCheckpoint = IncompleteCheckpoint,
            retirementFailure = RetirementFailure,
        }, JsonSerializerOptions.Web));
}
