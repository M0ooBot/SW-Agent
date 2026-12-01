using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

/// <summary>The app update idle gate over the scheduler's queue: queued work is never idle, and a closed gate admits none.</summary>
public sealed class UpdateAdmissionSchedulerTests : IDisposable
{
    private static readonly SchedulerOptions LongWait = new(TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(250));

    private readonly TempFolder _temp = new();
    private readonly FakePort _port = new();
    private readonly MemoryLog _log = new();

    public void Dispose() => _temp.Dispose();

    private JobScheduler Scheduler(UpdateAdmission admission) =>
        new(_port, _log, null, new ResultCut(Path.Combine(_temp.Path, "results"), null), TimeProvider.System, LongWait)
        {
            UpdateAdmission = admission,
        };

    private static JobRequest Read() => new("agent-session", "sw_query", JobKind.Query,
        JsonElement.Parse("""{"code":"OpenDocuments()"}"""), CallerInfo.Windows, new JobDeadlines(5000, 5000), JobResultReader.Client);

    [Fact]
    public void A_job_queued_behind_a_starting_worker_keeps_the_scheduler_from_being_idle_for_an_update()
    {
        _port.SetAvailability(new WorkerAvailability(false, true, "the SolidWorks worker is starting", DateTimeOffset.UtcNow));
        var admission = new UpdateAdmission();
        using var scheduler = Scheduler(admission);
        Assert.True(scheduler.IsQuiescentForUpdate);

        var job = scheduler.Submit(Read());

        Assert.False(job.IsDone);
        Assert.Equal(1, scheduler.Queue(10).WaitingCount);
        Assert.False(scheduler.IsQuiescentForUpdate);
        Assert.True(scheduler.Cancel(job.Id, "agent-session").Ok);
        Assert.True(scheduler.IsQuiescentForUpdate);
        Assert.Empty(_port.Sent);
    }

    [Fact]
    public void A_closed_update_admission_refuses_new_work_before_it_reaches_the_queue()
    {
        var admission = new UpdateAdmission();
        using var scheduler = Scheduler(admission);
        using var reservation = admission.TryClose();
        Assert.NotNull(reservation);

        var job = scheduler.Submit(Read());

        Assert.True(job.IsDone);
        Assert.Equal(ErrorCode.BridgeUnavailable, job.Result!.Error);
        Assert.Equal(0, scheduler.Queue(10).WaitingCount);
        Assert.True(scheduler.IsQuiescentForUpdate);
        Assert.Empty(_port.Sent);
    }
}
