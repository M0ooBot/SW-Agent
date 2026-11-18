using System.Diagnostics;
using SwAgent.EndToEnd.Tests.Support;
using Xunit;

namespace SwAgent.EndToEnd.Tests;

/// <summary>
/// The deadline kill end to end (SPEC/01 §5.4, §14 item 3), with no SolidWorks: through the real
/// bridge, a query that loops without ever calling Kit (so no cancel can reach it) ends <c>timeout</c>
/// at its deadline; the bridge kills the worker and starts a recovering one (<c>--recovering</c>), which
/// reports waiting before its bind and is ready again; the next query runs; and a second session is
/// answered meanwhile.
/// </summary>
public sealed class DeadlineKillTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_loop_ends_at_its_deadline_with_the_worker_killed_and_a_new_one_runs_the_next_query()
    {
        RealBridge.SkipUnlessSafe();
        await using var bridge = await RealBridge.StartAsync();
        await using var second = await bridge.OpenSessionAsync();
        var first = Assert.Single(ProcessTree.Children(bridge.Pid), ProcessTree.IsWorkerProcess);

        var clock = Stopwatch.StartNew();
        var spinning = bridge.CallAsync("sw_query", new { code = "while (true) { }", timeoutSeconds = 3 });
        await Task.Delay(1000, TestContext.Current.CancellationToken);

        // A second session meanwhile: the bridge's cache and the knowledge tools answer at once.
        var answered = Stopwatch.StartNew();
        var (status, _) = await second.CallAsync("sw_status");
        await second.CallAsync("db_search", new { query = "rebuild" });
        Assert.True(answered.Elapsed < TimeSpan.FromSeconds(2), $"the second session waited {answered.Elapsed}");
        Assert.Equal("ready", status["state"]!.GetValue<string>());

        var (result, isError) = await spinning;
        Assert.True(isError, result.ToJsonString());
        Assert.Equal("timeout", result["error"]!["code"]!.GetValue<string>());
        Assert.Contains("SW-Agent stopped the worker", result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"the loop ended after {clock.Elapsed}");
        Assert.True(await GoneAsync(first), $"the worker {first} was not killed");

        await bridge.WaitUntilReadyAsync();
        var replacement = Assert.Single(ProcessTree.Children(bridge.Pid), ProcessTree.IsWorkerProcess);
        Assert.NotEqual(first, replacement);
        var (next, nextError) = await second.CallAsync("sw_query", new { code = "return 1 + 1;" });
        Assert.False(nextError, next.ToJsonString());
        Assert.Equal(2, next["value"]!.GetValue<int>());

        // The replacement was told it is recovering and said "waiting" before it looked for SolidWorks.
        var workerLog = ReadLogs(bridge, "worker-*.log");
        Assert.Contains("recovering=True", workerLog, StringComparison.Ordinal);
        Assert.Contains("recovery.waiting", workerLog, StringComparison.Ordinal);
        Assert.Contains("recovery.done", workerLog, StringComparison.Ordinal);
        var bridgeLog = ReadLogs(bridge, "bridge-*.log");
        Assert.Contains("worker.deadlineKill", bridgeLog, StringComparison.Ordinal);
        Assert.Contains("worker.recovery Waiting", bridgeLog, StringComparison.Ordinal);
    }

    private static async Task<bool> GoneAsync(int pid)
    {
        var deadline = DateTime.UtcNow + Generous;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                    return true;
            }
            catch (ArgumentException)
            {
                return true;
            }
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        return false;
    }

    // The bridge and worker keep their logs open while they run.
    private static string ReadLogs(RealBridge bridge, string pattern) =>
        string.Concat(Directory.GetFiles(bridge.DataRoot.LogsDir, pattern).Select(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }));
}
