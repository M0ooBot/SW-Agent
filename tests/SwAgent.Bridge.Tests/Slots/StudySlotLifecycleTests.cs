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

    private Task<BridgeUnderTest> StartAsync(StudyTimings timings, TimeSpan? idleClose = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "solidworks")).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(FakeWorkers.ExePath)!))
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        var executable = Path.Combine(folder, "StandInCad.exe");
        File.Copy(FakeWorkers.ExePath, executable);
        return BridgeUnderTest.StartAsync(new BridgeSetup
        {
            KillEnabled = true,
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
