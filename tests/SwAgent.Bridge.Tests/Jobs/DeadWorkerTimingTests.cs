using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Timing;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

/// <summary>
/// The timing log of a write as the running bridge writes it: a real scheduler, watched as <see cref="BridgeHost"/> watches it.
/// A killed worker raises no completion, so only <see cref="JobEnds"/> connects its job to the log.
/// </summary>
public sealed class DeadWorkerTimingTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakePort _port = new();
    private readonly MemoryLog _log = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero));
    private readonly DataRoot _data;
    private readonly JobScheduler _scheduler;
    private readonly IDisposable _watching;

    public DeadWorkerTimingTests()
    {
        _data = new DataRoot(_temp.Path);
        _scheduler = new JobScheduler(_port, _log, null, new ResultCut(Path.Combine(_temp.Path, "results"), null), _time,
            new SchedulerOptions(TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(250)));
        var observations = new BridgeObservations(_time, new TimingLog(_data, _log));
        _watching = JobEnds.Watch(_scheduler, job => observations.RecordWorkerCompletion("user", job, _ => new ObservedCallFlags([], [])));
    }

    public void Dispose()
    {
        _watching.Dispose();
        _scheduler.Dispose();
        _temp.Dispose();
    }

    private Job Write() => _scheduler.Submit(new JobRequest("s1", UnrestrictedSnippetActRequest.Tool, JobKind.Tool,
        JsonDocument.Parse("{}").RootElement.Clone(), CallerInfo.Windows, new JobDeadlines(100, 600_000), JobResultReader.Bridge,
        Durable: new("change-1", "sw_run_snippet")));

    private JsonNode[] Lines()
    {
        var path = _data.TimingLogPath(DateOnly.FromDateTime(_time.GetUtcNow().LocalDateTime));
        return File.Exists(path) ? [.. File.ReadAllLines(path).Select(line => JsonNode.Parse(line)!)] : [];
    }

    [Fact]
    public void A_write_whose_worker_is_killed_at_its_deadline_is_logged_once_without_phases()
    {
        var job = Write();
        _port.Phase(job.Id, JobPhase.Acting);
        for (var moved = 0; moved < 5_000; moved += 250)
            _time.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Single(_port.Deadlines);

        _port.End(new WorkerEnd(WorkerEndKind.DeadlineKill, -1, "deadline"));

        var line = Assert.Single(Lines());
        Assert.Equal("unrestricted", line["route"]!.GetValue<string>());
        Assert.Equal(job.Id.Value, line["workerJobId"]!.GetValue<string>());
        Assert.Null(line["phases"]);
    }

    [Fact]
    public void A_write_that_answered_is_logged_once_also_when_the_worker_ends_afterwards()
    {
        var job = Write();
        _port.Result(ResultMessage.Success(job.Id, JsonSerializer.SerializeToElement(1), new JobTiming(0, 0, 0, 7)
        {
            Route = "unrestricted", Phases = [new("snippet", 7)],
        }));
        _port.End(new WorkerEnd(WorkerEndKind.Exited, 1, "exit"));

        var line = Assert.Single(Lines());
        Assert.NotNull(line["phases"]);
    }
}
