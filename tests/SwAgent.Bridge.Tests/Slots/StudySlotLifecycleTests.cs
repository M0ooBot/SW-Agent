using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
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

    private string Gate => Path.Combine(_temp.Path, "loaded.txt");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_cancelled_start_leaves_the_loading_SolidWorks_running_and_ends_it_once_loaded()
    {
        await using var bridge = await StartAsync(new StudyTimings());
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
        var quick = new StudyTimings { Startup = TimeSpan.FromSeconds(2) };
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
        var timings = new StudyTimings { Loading = TimeSpan.FromSeconds(12) };
        await using var bridge = await StartAsync(timings, question: "Do you wish to continue loading this add-in?");
        var request = Run(bridge, Ct);
        using var solidWorks = await StandIn(bridge);

        var result = await request.WaitAsync(Wait, Ct);

        Assert.Equal(ErrorCode.SwModalDialog, result.Error);
        Assert.Contains("SolidWorks 2026 may ask you the same", result.ToJsonString(), StringComparison.Ordinal);
        Assert.False(solidWorks.HasExited, "it was killed while it was still loading");
        // Its time to load runs out: nothing else would ever end it.
        await solidWorks.WaitForExitAsync(Ct).WaitAsync(Wait, Ct);
        await FakeWorkers.Until(() => _notices.Any(line => line.Contains("before it finished starting", StringComparison.Ordinal)),
            Wait, "the user to be told");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_quit_waits_a_limited_time_for_a_SolidWorks_still_loading(bool loads)
    {
        var timings = new StudyTimings { Quit = loads ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(4) };
        await using var bridge = await StartAsync(timings);
        var request = Run(bridge, Ct);
        using var solidWorks = await StandIn(bridge);

        var stopping = bridge.Host.StopAsync();
        await FakeWorkers.Until(() => bridge.Log.Has("study.quitWaitsForLoading"), Wait, "the quit to wait");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.False(solidWorks.HasExited);
        Assert.False(stopping.IsCompleted);
        if (loads)
            Loaded(solidWorks);
        await stopping.WaitAsync(Wait, Ct);

        Assert.True(solidWorks.HasExited);
        Assert.Equal(ErrorCode.Cancelled, (await request.WaitAsync(Wait, Ct)).Error);
        Assert.Equal(!loads, _notices.Any(line => line.Contains("before it finished starting", StringComparison.Ordinal)));
    }

    private Task<BridgeUnderTest> StartAsync(StudyTimings timings, TimeSpan? idleClose = null, string? question = null)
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
            StudyStandIn = (executable, ["--fake-attach-when", Gate, "--fake-revision", "34.1.1"], timings,
                idleClose ?? TimeSpan.FromSeconds(1)),
        });
    }

    private static Task<ToolResult> Run(BridgeUnderTest bridge, CancellationToken cancel) =>
        bridge.Host.Study!.RunAsync((_, _, _) => Task.FromResult(ToolResult.Success("studied")), Wait, cancel);

    // The stand-in the slot has started, from the ownership record it writes before the process runs.
    private static async Task<Process> StandIn(BridgeUnderTest bridge)
    {
        var record = Path.Combine(bridge.DataRoot.Root, "study-process.json");
        await FakeWorkers.Until(() => File.Exists(record) && bridge.Host.Study!.ActiveSlot is not null, Wait, "the study SolidWorks");
        using var owned = JsonDocument.Parse(File.ReadAllBytes(record));
        var process = Process.GetProcessById(owned.RootElement.GetProperty("Instance").GetProperty("Pid").GetInt32());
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
