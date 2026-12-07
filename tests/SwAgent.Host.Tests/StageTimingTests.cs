using Xunit;

namespace SwAgent.Host.Tests;

public sealed class StageTimingTests
{
    [Fact]
    public void NestedTimingsIdentifyArtifactsAndSitesAndRetainRepeatedAttempts()
    {
        List<StageTiming.Entry> completed = [];
        List<(int Sequence, string CallSite)> started = [];
        var timing = new StageTiming(completed.Add, (sequence, callSite) => started.Add((sequence, callSite)));
        var first = timing.At("artifact[0]");
        using (first.Measure("proof"))
        {
            first.At("beforeClose").Time("content", () => { });
            first.At("beforeClose").Time("content", () => { });
        }
        var result = timing.At("artifact[1]").Time("content", () => 42);

        Assert.Equal(42, result);
        Assert.Equal([1, 2, 3, 4], started.Select(entry => entry.Sequence));
        Assert.Equal([2, 3, 1, 4], completed.Select(entry => entry.Sequence));
        Assert.Equal(
            timing.Snapshot().Select(entry => (entry.Sequence, entry.CallSite)),
            started);
        Assert.Equal(
            ["artifact[0].proof", "artifact[0].beforeClose.content", "artifact[0].beforeClose.content", "artifact[1].content"],
            timing.Snapshot().Select(entry => entry.CallSite));
        Assert.Equal(
            ["artifact[0].beforeClose.content", "artifact[0].beforeClose.content", "artifact[0].proof", "artifact[1].content"],
            completed.Select(entry => entry.CallSite));
        Assert.Equal(["proof", "beforeClose.content", "beforeClose.content"],
            first.Snapshot().Select(entry => entry.CallSite));
        Assert.Equal([1, 2, 3], first.Snapshot().Select(entry => entry.Sequence));
        Assert.All(completed, entry => Assert.True(entry.Milliseconds >= 0));
    }

    [Fact]
    public void StartIsAvailableWhileWorkIsStillRunning()
    {
        List<(int Sequence, string CallSite)> started = [];
        List<StageTiming.Entry> completed = [];
        var timing = new StageTiming(completed.Add, (sequence, callSite) => started.Add((sequence, callSite)));

        timing.At("checkpoint").Time("reopen", () =>
        {
            Assert.Equal((1, "checkpoint.reopen"), Assert.Single(started));
            Assert.Empty(completed);
        });

        Assert.Equal(1, Assert.Single(completed).Sequence);
    }

    [Fact]
    public void ThrowingOperationIsTimedAndItsExceptionSurvivesRecorderFailure()
    {
        List<StageTiming.Entry> completed = [];
        var timing = new StageTiming(entry =>
        {
            completed.Add(entry);
            throw new IOException("The timing file could not be written.");
        }, (_, _) => throw new IOException("The start marker could not be written."));
        var original = new OperationCanceledException();

        Assert.Same(original, Assert.Throws<OperationCanceledException>(() => timing.Time("cut", () => throw original)));
        Assert.Equal(17, timing.Time("close", () => 17));
        Assert.Equal(["cut", "close"], completed.Select(entry => entry.CallSite));
    }

    [Fact]
    public void DeferredCompletionSealsElapsedTimeBeforePublishing()
    {
        List<StageTiming.Entry> completed = [];
        var timing = new StageTiming(completed.Add);
        Action? publish = null;

        using (timing.Measure("saveAs", callback => publish = callback))
            Assert.Null(publish);

        Assert.Empty(completed);
        var sealedTiming = Assert.Single(timing.Snapshot());
        Assert.IsType<Action>(publish).Invoke();
        Assert.Equal(sealedTiming, Assert.Single(completed));
    }

    [Fact]
    public void OverflowKeepsAllRetainedTimingsAndRecordsOneMarker()
    {
        List<StageTiming.Entry> recorded = [];
        var started = 0;
        var timing = new StageTiming(recorded.Add, (_, _) => started++);
        for (var operation = 0; operation < StageTiming.MaxEntries; operation++)
            timing.Time("stage", () => { });

        Assert.Equal(StageTiming.MaxEntries, recorded.Count);
        var executed = 0;
        timing.At("artifact").Time("close", () => { executed++; });
        timing.Time("verifyClosed", () => { executed++; });

        Assert.Equal(2, executed);
        Assert.Equal(StageTiming.MaxEntries, started);
        Assert.Equal(StageTiming.MaxEntries + 1, recorded.Count);
        Assert.Equal(recorded, timing.Snapshot());
        Assert.Equal(new StageTiming.Entry(StageTiming.TruncationMarker, 0), recorded[^1]);
    }
}
