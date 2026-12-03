using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Tests.Support;
using SwAgent.Win32.Processes;
using Xunit;

namespace SwAgent.Host.Tests.Connection;

/// <summary>
/// The instances scan (SPEC/02 §9.1, §9.3) on recorded facts: which SolidWorks are usable and why the
/// others are not, what the attach read, the allow list and other slots' instances, and a report sent
/// only when the list changes.
/// </summary>
public sealed class InstanceScannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Old = Now.AddMinutes(-10);

    private static ProcessFacts Process(int pid, DateTimeOffset? start = null, string version = "34.1.0.53", TokenElevation elevation = TokenElevation.NotElevated) =>
        new(pid, start ?? Old, @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\SLDWORKS.exe", version, elevation);

    private static IReadOnlyList<InstanceInfo> Build(ProcessFacts[] processes, int[] inRot, ProbeFacts? facts = null, InstanceSelection? selection = null, bool selfElevated = false) =>
        InstanceScanner.Build(processes, inRot.ToHashSet(), new Dictionary<int, string> { [1] = "SOLIDWORKS Premium 2026 - [part.SLDPRT]" }, facts ?? new ProbeFacts(), selection ?? InstanceSelection.None, selfElevated, Now);

    [Fact]
    public void A_registered_instance_is_usable_with_what_the_attach_read()
    {
        var facts = new ProbeFacts();
        facts.Record(new InstanceCandidate(1, "34.1.0", true, Old));

        var info = Assert.Single(Build([Process(1)], [1], facts));

        Assert.Equal(new InstanceInfo(1, InRot: true, Usable: true, Old, "34.1.0.53", "34.1.0", StartupDone: true, Title: "SOLIDWORKS Premium 2026 - [part.SLDPRT]"), info);
    }

    [Fact]
    public void Unusable_instances_say_why()
    {
        var facts = new ProbeFacts();
        facts.Record(new InstanceCandidate(2, "34.1.0", false, null, StillStarting: true));
        facts.Record(new InstanceCandidate(3, null, false, null, "COMException 0x80010001: busy"));

        var list = Build([Process(2), Process(3), Process(4, version: "31.5.0.1"), Process(5, start: Now.AddSeconds(-10))], [2, 3, 4], facts);

        Assert.Equal(
            [(2, false, "still starting"), (3, false, "did not answer: COMException 0x80010001: busy"), (4, false, "older than 2024"), (5, false, "still starting")],
            list.Select(i => (i.Pid, i.Usable, i.Reason)));
        Assert.False(list[0].StartupDone);
        Assert.Null(list[1].StartupDone);
    }

    [Fact]
    public void A_probe_of_an_earlier_process_with_the_same_pid_is_not_used()
    {
        var facts = new ProbeFacts();
        facts.Record(new InstanceCandidate(1, "31.0.0", false, Old.AddHours(-1)));
        var info = Assert.Single(Build([Process(1)], [1], facts));
        Assert.True(info.Usable);
        Assert.Null(info.Revision);
    }

    [Theory]
    [InlineData(TokenElevation.Elevated, false, "elevation-mismatch", true)]
    [InlineData(TokenElevation.AccessDenied, false, "elevation-mismatch", false)]
    [InlineData(TokenElevation.NotElevated, false, "not-registered", true)]
    [InlineData(TokenElevation.NotElevated, true, "elevation-mismatch", true)]
    public void An_instance_without_a_moniker_after_30_s_is_classified(TokenElevation theirs, bool selfElevated, string reason, bool certain)
    {
        var info = Assert.Single(Build([Process(6, elevation: theirs)], [], selfElevated: selfElevated));
        Assert.False(info.InRot);
        Assert.False(info.Usable);
        Assert.Equal(reason, info.Reason);
        Assert.Equal(certain, info.Certain);
        Assert.Null(info.WasRegistered); // never seen registered: "never registered", not "no longer"
    }

    [Fact]
    public void Another_slots_instance_is_listed_unusable_and_an_allow_list_hides_the_rest()
    {
        var excluded = Build([Process(1), Process(2)], [1, 2], selection: new InstanceSelection(new SelectionMessage([new InstanceRef(2, Old)])));
        Assert.Equal([(1, true, (string?)null), (2, false, "used by another slot")], excluded.Select(i => (i.Pid, i.Usable, i.Reason)));

        var allowed = Build([Process(1), Process(2)], [1, 2], selection: new InstanceSelection(new SelectionMessage([], AllowedOnly: [new InstanceRef(2, Old)])));
        Assert.Equal([2], allowed.Select(i => i.Pid));
        Assert.Empty(Build([Process(1)], [1], selection: new InstanceSelection(new SelectionMessage([], AllowedOnly: []))));
    }

    [Fact]
    public void A_report_is_sent_when_the_list_changes_and_not_otherwise()
    {
        var processes = new List<ProcessFacts> { Process(1) };
        var sent = new ConcurrentQueue<IpcMessage>();
        var sources = new InstanceScanSources
        {
            Processes = () => [.. processes],
            RotPids = () => new HashSet<int> { 1 },
            Titles = () => new Dictionary<int, string>(),
            SelfElevated = false,
        };
        using var scanner = new InstanceScanner(sources, new SelectionState(), new ProbeFacts(), sent.Enqueue, new TestLog(), TimeProvider.System);

        var first = scanner.ScanOnce();
        Assert.NotNull(first);
        first.Validate();
        Assert.Null(scanner.ScanOnce());
        processes.Add(Process(7));
        Assert.Equal([1, 7], scanner.ScanOnce()!.List.Select(i => i.Pid));
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public void A_solidworks_whose_moniker_was_revoked_is_closing_not_unregistered_and_is_judged_only_if_it_still_runs_after_the_wait()
    {
        // B5's run: SolidWorks revokes its moniker as it exits, seconds before the process ends; the scan between said
        // "not-registered" (SPEC/02 §9.3) for an instance that was simply closing.
        var clock = new FakeTimeProvider(Now);
        var processes = new List<ProcessFacts> { Process(1), Process(2) };
        var rot = new HashSet<int> { 1, 2 };
        var sent = new ConcurrentQueue<IpcMessage>();
        var sources = new InstanceScanSources
        {
            Processes = () => [.. processes],
            RotPids = () => new HashSet<int>(rot),
            Titles = () => new Dictionary<int, string>(),
            SelfElevated = false,
        };
        using var scanner = new InstanceScanner(sources, new SelectionState(), new ProbeFacts(), sent.Enqueue, new TestLog(), clock);
        Assert.All(scanner.ScanOnce()!.List, i => Assert.True(i.Usable));

        rot.Clear(); // both revoke their monikers
        clock.Advance(TimeSpan.FromSeconds(2));
        var closing = scanner.ScanOnce()!;
        closing.Validate();
        Assert.Equal([(1, InstanceScanner.Closing, (bool?)true), (2, InstanceScanner.Closing, true)], closing.List.Select(i => (i.Pid, i.Reason, i.WasRegistered)));

        processes.RemoveAll(p => p.Pid == 1); // the first one exits, as a closing SolidWorks does
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal([(2, InstanceScanner.Closing)], scanner.ScanOnce()!.List.Select(i => (i.Pid, i.Reason)));

        clock.Advance(InstanceScanner.ExitWait); // the second still runs past the wait: now it is judged
        var judged = scanner.ScanOnce()!;
        judged.Validate();
        var info = Assert.Single(judged.List);
        Assert.Equal((2, ElevationClassifier.NotRegistered, (bool?)true), (info.Pid, info.Reason, info.Certain));
        Assert.True(info.WasRegistered); // sw_status says "no longer registered", not "never registered"
        Assert.DoesNotContain(sent.OfType<InstancesMessage>().SelectMany(m => m.List), i => i.Pid == 1 && i.Reason == ElevationClassifier.NotRegistered);

        rot.Add(2); // registered again: usable, and a later revoke starts a new wait
        clock.Advance(TimeSpan.FromSeconds(1));
        var again = Assert.Single(scanner.ScanOnce()!.List);
        Assert.True(again.Usable);
        Assert.Null(again.WasRegistered);
        rot.Clear();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(InstanceScanner.Closing, Assert.Single(scanner.ScanOnce()!.List).Reason);
    }

    [Fact]
    public void A_scan_that_cannot_read_the_running_object_table_sends_nothing_and_logs_once()
    {
        var log = new TestLog();
        var sources = new InstanceScanSources
        {
            Processes = () => [Process(1)],
            // Ignore any thread-local COM error left by another test. Both scans simulate the same E_FAIL.
            RotPids = () => throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x80004005), -1)!,
            Titles = () => new Dictionary<int, string>(),
            SelfElevated = false,
        };
        using var scanner = new InstanceScanner(sources, new SelectionState(), new ProbeFacts(), _ => Assert.Fail("nothing is sent"), log, TimeProvider.System);
        Assert.Null(scanner.ScanOnce());
        Assert.Null(scanner.ScanOnce());
        Assert.Single(log.Lines, l => l.StartsWith("instances.scanFailed", StringComparison.Ordinal));
    }
}
