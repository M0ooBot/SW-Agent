using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Timing;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests.Pipes;

/// <summary>
/// SPEC/11 §9 item 4: the monitor counts the day's waived changes and observed reads by rule id, next to the direct-COM advisories,
/// from the same timing-log records <c>--timing-report</c> reads, so a restart keeps the day's counts.
/// </summary>
public sealed class SafetyCountTests
{
    private const string Equations = SafetyRules.ScopeStepEquations;
    private const string Hidden = SafetyRules.ScopeLiveTargetHidden;
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Waived_changes_and_observed_reads_count_once_by_rule_beside_direct_com_and_survive_a_restart()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        var time = new FakeTimeProvider(Start);
        var observations = new BridgeObservations(time, new TimingLog(data, new MemoryLog()));
        observations.SeedSafety();
        Assert.Equal(Normalised(MonitorSafety.Empty(Today(time))), Normalised(observations.State.Safety!));

        observations.RecordFinishedChange(Change("c_one", "ok", acted: true, Equations, Hidden));
        observations.RecordFinishedChange(Change("c_one", "ok", acted: true, Equations, Hidden));
        observations.RecordFinishedChange(Change("c_two", "partial", acted: true, Equations));
        // Relaxed nothing: refused before its act, stopped before its first write, or no waiver at all.
        observations.RecordFinishedChange(Change("c_refused", "preflight_failed", acted: false, Equations));
        observations.RecordFinishedChange(Change("c_stopped", "not_confirmed", acted: true, Equations));
        observations.RecordFinishedChange(Change("c_plain", "ok", acted: true));
        observations.RecordObservedRead(Read("r_one", time));

        using (var watch = new MonitorFlagWatch(observations, new MonitorSettings(), data, time))
        {
            Directory.CreateDirectory(data.DirectComFlagsDir);
            File.WriteAllText(Path.Combine(data.DirectComFlagsDir, "advisory.json"),
                JsonSerializer.Serialize(new { flag = "direct_com", time = time.GetUtcNow(), client = "claude-code", tool = "Bash" }));
            time.Advance(TimeSpan.FromSeconds(2));
        }
        var counts = observations.State.Safety!;
        Assert.Equal((1L, 2L, 1L), (counts.DirectCom, counts.WaivedChanges, counts.ObservedReads));
        Assert.Equal([new MonitorRuleCount(Equations, 2), new MonitorRuleCount(Hidden, 1)], counts.Waived);
        Assert.Equal([new MonitorRuleCount(SafetyRules.ModeObservedRead, 1)], counts.Observed);
        // The advisory's flag carries the state, so a monitor sees both counts move together.
        var envelope = observations.Snapshot("test");
        Assert.Equal(1, envelope.State!.Safety!.DirectCom);

        var log = File.ReadAllText(data.TimingLogPath(Today(time)));
        Assert.Equal(2, log.Split('\n').Count(line => line.Contains(SafetyTally.WaivedChange, StringComparison.Ordinal)));
        Assert.DoesNotContain("Count the gears", log, StringComparison.Ordinal);

        var restarted = new BridgeObservations(time, new TimingLog(data, new MemoryLog()));
        restarted.SeedSafety();
        Assert.Equal(Normalised(counts), Normalised(restarted.State.Safety!));
        restarted.RecordObservedRead(Read("r_one", time));
        Assert.Equal(1, restarted.State.Safety!.ObservedReads);

        // A new day starts the counts again, as it starts a new timing log.
        time.Advance(TimeSpan.FromDays(2));
        restarted.RecordObservedRead(Read("r_two", time));
        var tomorrow = restarted.State.Safety!;
        Assert.Equal((Today(time), 0L, 0L, 1L), (tomorrow.Day, tomorrow.DirectCom, tomorrow.WaivedChanges, tomorrow.ObservedReads));
    }

    [Fact]
    public void A_measure_from_the_day_before_is_logged_to_its_day_but_not_counted_today()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        var time = new FakeTimeProvider(Start);
        var observations = new BridgeObservations(time, new TimingLog(data, new MemoryLog()));
        var yesterday = time.GetUtcNow();
        time.Advance(TimeSpan.FromDays(1));
        observations.RecordObservedRead(Read("r_today", time));
        // A change that finished before midnight, recorded after another event started the new day.
        observations.RecordFinishedChange(Change("c_late", "ok", acted: true, Equations) with
        {
            Stages = [new(ChangeStage.Queued, yesterday), new(ChangeStage.Acting, yesterday), new(ChangeStage.Done, yesterday)],
        });
        var counts = observations.State.Safety!;
        Assert.Equal((Today(time), 0L, 1L), (counts.Day, counts.WaivedChanges, counts.ObservedReads));
        var earlier = File.ReadAllText(data.TimingLogPath(DateOnly.FromDateTime(yesterday.LocalDateTime)));
        Assert.Contains("c_late", earlier, StringComparison.Ordinal);
        // The timing report over both days counts it once.
        var tally = new SafetyTally();
        foreach (var line in earlier.Split('\n').Concat(File.ReadAllText(data.TimingLogPath(Today(time))).Split('\n')))
            tally.TryAddLine(line);
        Assert.Equal((1L, 1L), (tally.WaivedChanges, tally.ObservedReads));
    }

    [Fact]
    public void A_failing_finished_handler_leaves_the_finished_change_standing()
    {
        using var folder = new TempFolder();
        var log = new MemoryLog();
        var history = new ChangeHistory(folder.Path, TimeProvider.System) { Log = log };
        history.Finished += _ => throw new InvalidOperationException("handler failed");
        Assert.True(history.TryAdmit(new ChangeOwner("S1", "agent"), new ChangeInstance(1, Start), "sw_run_snippet", "fixture",
            JsonSerializer.SerializeToElement(new { }), out var record, ChangePolicy.Admitted(SafetyMode.Auto)));
        history.Advance(record.Id, ChangeStage.Queued, ChangeStage.Preflight);
        var finished = history.Finish(record.Id, ChangeStage.Preflight, "cancelled", undoAvailable: false,
            SwAgent.Bridge.Tools.ToolResult.Success("cancelled"));
        Assert.Equal(ChangeStage.Done, finished.Stage);
        Assert.Contains(log.Lines, line => line.Contains("handler failed", StringComparison.Ordinal));
    }

    private static DateOnly Today(TimeProvider time) => DateOnly.FromDateTime(time.GetUtcNow().LocalDateTime);

    // Records compare their lists by reference.
    private static (DateOnly, long, long, long, string, string) Normalised(MonitorSafety counts) => (counts.Day, counts.DirectCom,
        counts.WaivedChanges, counts.ObservedReads, string.Join(",", counts.Waived), string.Join(",", counts.Observed));

    private static ChangeRecord Change(string id, string outcome, bool acted, params string[] rules)
    {
        ChangeStep[] stages = acted
            ? [new(ChangeStage.Queued, Start), new(ChangeStage.Preflight, Start), new(ChangeStage.Acting, Start), new(ChangeStage.Done, Start)]
            : [new(ChangeStage.Queued, Start), new(ChangeStage.Preflight, Start), new(ChangeStage.Done, Start)];
        var waivers = rules.Select(rule => new ChangeWaiver(rule, "scope", ["doc:Fixture"], "message", "preflight", ChangeWaiver.DecisionAuto)).ToArray();
        return new ChangeRecord(id, new ChangeOwner("S1", "agent"), new ChangeInstance(1, Start), "sw_run_snippet", "fixture", Start,
            JsonSerializer.SerializeToElement(new { }), stages, outcome, Policy: new ChangePolicy("auto", ChangePolicy.ConsentModeSkipped, waivers, null, null));
    }

    private static ObservedReadRecord Read(string id, TimeProvider time) => new(id, "S1", "agent", "Count the gears.", [@"C:\Work\top.SLDASM"],
        time.GetUtcNow(), time.GetUtcNow(), "ok", "auto", 1, 0, false, [SafetyRules.ModeObservedRead]);
}
