using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Win32.Windows;
using SwAgent.Core.Errors;
using Xunit;

namespace SwAgent.Bridge.Tests.Slots;

/// <summary>
/// The study slot's own SolidWorks, stood in for by a program that only stays, on a real private desktop and in the slot's
/// real job object. A SolidWorks ended while it loads leaves an add-in question for the next start of that year, the user's too.
/// </summary>
public sealed class StudySlotLifecycleTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly TempFolder _temp = new();
    private readonly ConcurrentQueue<string> _notices = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Short quiet times: the tests wait them out.
    private static readonly StudyTimings Quick = new() { Quiet = TimeSpan.FromSeconds(1), QuitQuiet = TimeSpan.FromSeconds(1) };

    private string Gate => Path.Combine(_temp.Path, "loaded.txt");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_cancelled_start_leaves_the_loading_SolidWorks_running_and_ends_it_once_loaded()
    {
        await using var bridge = await StartAsync(Quick);
        using var cancel = new CancellationTokenSource();
        var request = Run(bridge, cancel.Token);
        using var solidWorks = await StandIn(bridge);

        await cancel.CancelAsync();

        Assert.Equal(ErrorCode.Cancelled, (await request.WaitAsync(Wait, Ct)).Error);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.False(solidWorks.HasExited, "it was killed while it was still loading");

        Loaded(solidWorks);
        await solidWorks.WaitForExitAsync(Ct).WaitAsync(Wait, Ct);
    }

    [Fact]
    public async Task A_start_past_its_deadline_says_the_SolidWorks_is_left_and_the_next_request_takes_it()
    {
        var quick = Quick with { Startup = TimeSpan.FromSeconds(2) };
        await using var bridge = await StartAsync(quick, TimeSpan.FromMinutes(5));

        var first = await Run(bridge, Ct).WaitAsync(Wait, Ct);

        Assert.Equal(ErrorCode.Timeout, first.Error);
        Assert.Contains("had not finished starting", first.ToJsonString(), StringComparison.Ordinal);
        using var solidWorks = await StandIn(bridge);
        Assert.False(solidWorks.HasExited);
        Assert.Contains(_notices, line => line.Contains("still starting", StringComparison.Ordinal));

        Loaded(solidWorks);
        var second = await Run(bridge, Ct).WaitAsync(Wait, Ct);

        Assert.True(second.Ok, second.ToJsonString());
        Assert.False(solidWorks.HasExited); // the same one served, and now idles
        Assert.Single(bridge.Log.Lines, line => line.StartsWith("study.executable ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_question_at_start_up_that_nobody_answers_does_not_end_the_SolidWorks_at_once()
    {
        var timings = Quick with { Question = TimeSpan.FromSeconds(8) };
        await using var bridge = await StartAsync(timings, question: "Do you wish to continue loading this add-in?");
        var request = Run(bridge, Ct);
        using var solidWorks = await StandIn(bridge);

        var result = await request.WaitAsync(Wait, Ct);

        Assert.Equal(ErrorCode.SwModalDialog, result.Error);
        Assert.Contains("SolidWorks 2026 may ask you the same", result.ToJsonString(), StringComparison.Ordinal);
        Assert.False(solidWorks.HasExited, "it was killed while it was still loading");
        Assert.Equal("SW-Agent's hidden SolidWorks is still starting; the update waits until it has finished. Quitting SW-Agent ends it.",
            bridge.Host.TryReserveUpdate().Reason);
        // The question's time runs out: nothing else would ever end it.
        await solidWorks.WaitForExitAsync(Ct).WaitAsync(Wait, Ct);
        await FakeWorkers.Until(() => _notices.Any(line => line.Contains("before it finished starting", StringComparison.Ordinal)),
            Wait, "the user to be told");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_quit_waits_a_limited_time_for_a_SolidWorks_still_loading(bool loads)
    {
        var timings = Quick with { Quit = loads ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(8) };
        await using var bridge = await StartAsync(timings);
        var request = Run(bridge, Ct);
        using var solidWorks = await StandIn(bridge);

        var stopping = bridge.Host.StopAsync();
        await FakeWorkers.Until(() => bridge.Log.Has("study.quitWaitsForLoading"), Wait, "the quit to wait");
        await FakeWorkers.Until(() => bridge.Log.Has("worker.supervisorStopped"), TimeSpan.FromSeconds(3),
            "the user slot to stop while the study slot is still waited for");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.False(solidWorks.HasExited);
        Assert.False(stopping.IsCompleted);
        if (loads)
            Loaded(solidWorks);
        await stopping.WaitAsync(Wait, Ct);

        Assert.True(solidWorks.HasExited);
        Assert.Equal(ErrorCode.Cancelled, (await request.WaitAsync(Wait, Ct)).Error);
        // Said at the next start, not as the tray closes.
        Assert.DoesNotContain(_notices, line => line.Contains("before it finished starting", StringComparison.Ordinal));
        var said = StudySlotLifecycle.TakeNotice(bridge.DataRoot.Root, bridge.Log);
        Assert.Equal(!loads, said is not null);
        Assert.Null(StudySlotLifecycle.TakeNotice(bridge.DataRoot.Root, bridge.Log));
    }

    [Fact]
    public async Task A_loading_SolidWorks_holds_off_an_update_until_it_has_finished()
    {
        await using var bridge = await StartAsync(Quick, TimeSpan.FromMinutes(5));
        using var cancel = new CancellationTokenSource();
        var request = Run(bridge, cancel.Token);
        using var solidWorks = await StandIn(bridge);
        await cancel.CancelAsync();
        await request.WaitAsync(Wait, Ct);

        Assert.Contains("still starting", bridge.Host.TryReserveUpdate().Reason, StringComparison.Ordinal);
        Assert.Equal(StudySlotLifecycle.StartingLine, bridge.Host.StudyStartingLine);

        Loaded(solidWorks);
        await FakeWorkers.Until(() => bridge.Host.StudyStartingLine is null, Wait, "the SolidWorks to have settled");
        Assert.DoesNotContain("still starting", bridge.Host.TryReserveUpdate().Reason ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancel_just_after_the_attach_waits_out_the_quiet_time_and_the_next_study_gets_a_new_one()
    {
        await using var bridge = await StartAsync(Quick with { Quiet = TimeSpan.FromSeconds(5) }, TimeSpan.FromSeconds(1));
        using var cancel = new CancellationTokenSource();
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = bridge.Host.Study!.RunAsync(async (_, _, stop) =>
        {
            dispatched.SetResult();
            await Task.Delay(Timeout.Infinite, stop);
            return ToolResult.Success("never");
        }, Wait, cancel.Token);
        using var first = await StandIn(bridge);
        Loaded(first);
        await dispatched.Task.WaitAsync(Wait, Ct);

        await cancel.CancelAsync();
        await request.WaitAsync(Wait, Ct);
        Assert.False(first.HasExited, "it was ended the moment it had attached");

        File.Delete(Gate);
        var next = Run(bridge, Ct);
        await first.WaitForExitAsync(Ct).WaitAsync(Wait, Ct);
        using var second = await StandIn(bridge, not: first.Id);
        Loaded(second);
        var result = await next.WaitAsync(Wait, Ct);
        Assert.True(result.Ok, result.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_input_desktop_that_cannot_be_read_neither_strands_the_SolidWorks_nor_cuts_the_quit_short(bool quit)
    {
        var locked = false;
        await using var bridge = await StartAsync(Quick with { Quit = TimeSpan.FromSeconds(30) },
            inputDesktop: () => Volatile.Read(ref locked) ? throw new Win32Exception(5) : "Default");
        using var cancel = new CancellationTokenSource();
        var request = Run(bridge, cancel.Token);
        using var solidWorks = await StandIn(bridge);
        Volatile.Write(ref locked, true); // the lock screen, or a UAC prompt
        await cancel.CancelAsync();
        await request.WaitAsync(Wait, Ct);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.False(solidWorks.HasExited);

        var stopping = quit ? bridge.Host.StopAsync() : Task.CompletedTask;
        Loaded(solidWorks);

        await solidWorks.WaitForExitAsync(Ct).WaitAsync(Wait, Ct);
        await stopping.WaitAsync(Wait, Ct);
        Assert.False(bridge.Log.Has("study.waitFailed"));
        if (quit)
            Assert.True(bridge.Log.Has("bridge.stop"));
    }

    [Fact]
    public async Task A_study_worker_that_gave_up_is_asked_again_while_its_SolidWorks_loads()
    {
        var broken = Path.Combine(_temp.Path, "broken");
        File.WriteAllText(broken, "");
        await using var bridge = await StartAsync(Quick, workerArgs: ["--fake-exit-while", broken]);
        var request = Run(bridge, Ct);
        using var solidWorks = await StandIn(bridge);
        Assert.Equal(ErrorCode.SwNotRunning, (await request.WaitAsync(Wait, Ct)).Error);
        Assert.False(solidWorks.HasExited);

        File.Delete(broken);
        Loaded(solidWorks);

        await solidWorks.WaitForExitAsync(Ct).WaitAsync(Wait, Ct);
        await FakeWorkers.Until(() => bridge.Log.Lines.Any(line => line.StartsWith("study.closed ", StringComparison.Ordinal) &&
            line.EndsWith("idle timeout", StringComparison.Ordinal)), Wait, "the end of a SolidWorks that had loaded");
    }

    [Theory]
    [InlineData(0)] // before it has settled
    [InlineData(3)] // long after
    public async Task A_failed_study_ends_its_SolidWorks_once_settled_without_idling_it(int seconds)
    {
        await using var bridge = await StartAsync(Quick, TimeSpan.FromMinutes(5));
        var request = bridge.Host.Study!.RunAsync(async (_, _, stop) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), stop);
            return ToolResult.Failure(ErrorCode.VerifyIncomplete, "no");
        }, Wait, Ct);
        using var solidWorks = await StandIn(bridge);
        Loaded(solidWorks);

        Assert.Equal(ErrorCode.VerifyIncomplete, (await request.WaitAsync(Wait, Ct)).Error);

        await solidWorks.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        if (seconds > 0)
            Assert.DoesNotContain(_notices, line => line.Contains("still starting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_question_over_a_shown_window_after_the_attach_is_not_quiet()
    {
        var timings = Quick with { Quiet = TimeSpan.FromSeconds(4), Question = TimeSpan.FromSeconds(12) };
        await using var bridge = await StartAsync(timings);
        using var cancel = new CancellationTokenSource();
        var request = Run(bridge, cancel.Token);
        using var solidWorks = await StandIn(bridge);
        await cancel.CancelAsync();
        await request.WaitAsync(Wait, Ct);

        Loaded(solidWorks);
        File.WriteAllText(Path.Combine(_temp.Path, "solidworks", "question-later.txt"), "");

        await Task.Delay(TimeSpan.FromSeconds(8), Ct);
        Assert.False(solidWorks.HasExited, "it was ended with a question open");
        await solidWorks.WaitForExitAsync(Ct).WaitAsync(Wait, Ct); // the question's own limit
    }

    [Fact]
    public async Task A_private_desktop_that_cannot_be_read_still_leaves_something_to_end_the_SolidWorks()
    {
        var unreadable = false;
        await using var bridge = await StartAsync(Quick,
            desktopWindows: desktop => Volatile.Read(ref unreadable) ? throw new Win32Exception(5) : desktop.Windows());
        var request = Run(bridge, Ct);
        using var solidWorks = await StandIn(bridge);
        Volatile.Write(ref unreadable, true);

        // The request's next look finds it and fails the start by itself. (A cancel here raced that look.)
        var result = await request.WaitAsync(Wait, Ct);
        Assert.Equal(ErrorCode.SwNotRunning, result.Error);
        Assert.Contains("it is left to finish", result.ToJsonString(), StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.False(solidWorks.HasExited);

        // Looked at several times a second, said once.
        Assert.Single(bridge.Log.Lines, line => line.StartsWith("study.desktopUnreadable ", StringComparison.Ordinal));
        Volatile.Write(ref unreadable, false);
        Loaded(solidWorks);

        await solidWorks.WaitForExitAsync(Ct).WaitAsync(Wait, Ct);
        Assert.Single(bridge.Log.Lines, line => line.StartsWith("study.desktopReadable ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_quit_whose_wait_fails_still_says_so_at_the_next_start()
    {
        // Broken only once the quit waits: broken sooner, the request's next look would fail the start first, and the
        // SolidWorks could be ended before the quit came.
        BridgeUnderTest? started = null;
        await using var bridge = await StartAsync(Quick, inputDesktop: () =>
            Volatile.Read(ref started)?.Log.Has("study.quitWaitsForLoading") == true
                ? throw new InvalidOperationException("broken") : "Default");
        Volatile.Write(ref started, bridge);
        var request = Run(bridge, Ct);
        using var solidWorks = await StandIn(bridge);

        await bridge.Host.StopAsync().WaitAsync(Wait, Ct);

        await request.WaitAsync(Wait, Ct);
        Assert.True(solidWorks.HasExited);
        Assert.NotNull(StudySlotLifecycle.TakeNotice(bridge.DataRoot.Root, bridge.Log));
    }

    private Task<BridgeUnderTest> StartAsync(StudyTimings timings, TimeSpan? idleClose = null, string? question = null,
        Func<string>? inputDesktop = null, string[]? workerArgs = null,
        Func<PrivateDesktop, IReadOnlyList<TopWindow>>? desktopWindows = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "solidworks")).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(FakeWorkers.ExePath)!))
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        var executable = Path.Combine(folder, "StandInCad.exe");
        File.Copy(FakeWorkers.ExePath, executable);
        if (question is not null)
            File.WriteAllText(Path.Combine(folder, "question.txt"), question);
        return BridgeUnderTest.StartAsync(new BridgeSetup
        {
            KillEnabled = true,
            BeforeHostStart = host => host.Notice += _notices.Enqueue,
            StudyStandIn = (executable, ["--fake-attach-when", Gate, "--fake-revision", "34.1.1", .. workerArgs ?? []], timings,
                idleClose ?? TimeSpan.FromSeconds(1)),
            StudyInputDesktop = inputDesktop,
            StudyDesktopWindows = desktopWindows,
            Supervisor = options => options with { RestartBackoff = [TimeSpan.FromMilliseconds(100)] },
        });
    }

    private static Task<ToolResult> Run(BridgeUnderTest bridge, CancellationToken cancel) =>
        bridge.Host.Study!.RunAsync((_, _, _) => Task.FromResult(ToolResult.Success("studied")), Wait, cancel);

    // The stand-in the slot has started, from the ownership record it writes before the process runs.
    private static async Task<Process> StandIn(BridgeUnderTest bridge, int not = 0)
    {
        var record = Path.Combine(bridge.DataRoot.Root, "study-process.json");
        var pid = 0;
        await FakeWorkers.Until(() =>
        {
            if (!File.Exists(record) || bridge.Host.Study!.ActiveSlot is null)
                return false;
            using var owned = JsonDocument.Parse(File.ReadAllBytes(record));
            pid = owned.RootElement.GetProperty("Instance").GetProperty("Pid").GetInt32();
            return pid != not;
        }, Wait, "the study SolidWorks");
        var process = Process.GetProcessById(pid);
        _ = process.Handle;
        return process;
    }

    private void Loaded(Process solidWorks)
    {
        var written = Gate + ".new";
        File.WriteAllText(written, string.Create(CultureInfo.InvariantCulture,
            $"{solidWorks.Id}|{new DateTimeOffset(solidWorks.StartTime.ToUniversalTime(), TimeSpan.Zero):O}"));
        File.Move(written, Gate);
    }
}
