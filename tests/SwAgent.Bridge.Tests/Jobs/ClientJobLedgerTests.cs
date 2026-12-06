using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

public sealed class ClientJobLedgerTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakePort _port = new();
    private readonly MemoryLog _log = new();

    public void Dispose() => _temp.Dispose();

    private string LedgerDirectory => Path.Combine(_temp.Path, "service-jobs");

    private static ClientJobRequest Request(string client = "owner", string arguments = "{}") =>
        new(client, "request-key", "listOpenDocuments", ReadJson(arguments), SlotId.User, "agent-session", "study-1", "Sim");

    private static JobRequest ToJobRequest(ClientJobRequest request) => new("sim-service", request.Operation,
        JobKind.Tool, request.Input, CallerInfo.Windows, new JobDeadlines(5000, 5000), JobResultReader.Client,
        Service: new ServiceJobAttribution(request.ServiceName, request.InitiatingSessionId, request.StudyId));

    private static JsonElement ReadJson(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task Unexpected_delegated_failure_is_persisted_as_a_terminal_outcome()
    {
        var ledger = new ClientJobLedger(LedgerDirectory, log: _log);
        var request = Request() with { Delegated = true };
        var (receipt, error) = ledger.SubmitDelegated(request, isWrite: false, _ => (request, null),
            (_, _, _, _) => throw new NotSupportedException("Unexpected dispatch failure."));
        Assert.Null(error);
        Assert.NotNull(receipt);
        await ledger.StopDelegatedAsync();

        var outcome = ledger.Find(request.ClientId, receipt.Id);
        Assert.Equal(JobStage.Done, outcome?.Stage);
        Assert.Equal(ErrorCode.BridgeUnavailable, outcome?.Outcome?.Error);
        var restarted = new ClientJobLedger(LedgerDirectory);
        Assert.Equal(ErrorCode.BridgeUnavailable, restarted.Find(request.ClientId, receipt.Id)?.Outcome?.Error);
    }

    [Fact]
    public async Task Concurrent_retries_return_one_id_and_the_request_is_on_disk_before_dispatch()
    {
        var ledger = new ClientJobLedger(LedgerDirectory);
        var request = Request(arguments: """{"a":1,"b":2}""");
        var equivalent = Request(arguments: """{"b":2,"a":1}""");
        var dispatched = 0;
        using var start = new ManualResetEventSlim();

        Job Queue(JobId id, Action<ToolResult> onCompleted)
        {
            Interlocked.Increment(ref dispatched);
            var record = ReadJson(File.ReadAllText(Path.Combine(LedgerDirectory, id.Value + ".json")));
            Assert.Equal(id.Value, record.GetProperty("id").GetString());
            var persisted = record.GetProperty("request");
            Assert.Equal(request.ClientId, persisted.GetProperty("clientId").GetString());
            Assert.Equal("user", persisted.GetProperty("slot").GetString());
            Assert.Equal("agent-session", persisted.GetProperty("initiatingSessionId").GetString());
            Assert.Equal("study-1", persisted.GetProperty("studyId").GetString());
            Assert.True(JsonElement.DeepEquals(request.Input, persisted.GetProperty("input")));
            return new Job(id, ToJobRequest(request), DateTimeOffset.UtcNow, onCompleted);
        }

        var first = SubmitAsync(request);
        var second = SubmitAsync(equivalent);
        start.Set();
        var receipts = await Task.WhenAll(first, second);
        Assert.Equal(1, dispatched);
        Assert.Equal(receipts[0].Id, receipts[1].Id);
        Assert.Throws<ClientRequestConflictException>(() => ledger.Submit(Request(arguments: """{"a":3,"b":2}"""), Queue));
        Assert.Throws<ClientRequestConflictException>(() => ledger.Submit(request with { StudyId = "study-2" }, Queue));
        Assert.Equal(1, dispatched);

        Task<ClientJobReceipt> SubmitAsync(ClientJobRequest submission) => Task.Run(() =>
        {
            start.Wait(TestContext.Current.CancellationToken);
            return ledger.Submit(submission, Queue);
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Restart_preserves_completed_outcomes_and_interrupts_unfinished_jobs()
    {
        var ledger = new ClientJobLedger(LedgerDirectory);
        var completed = ledger.Submit(Request(), (id, onCompleted) =>
        {
            var job = new Job(id, ToJobRequest(Request()), DateTimeOffset.UtcNow, onCompleted);
            job.Complete(ToolResult.Success("Open documents captured."), null, DateTimeOffset.UtcNow);
            return job;
        });
        var pending = ledger.Submit(Request(client: "other"), (id, onCompleted) =>
            new Job(id, ToJobRequest(Request(client: "other")), DateTimeOffset.UtcNow, onCompleted));
        Assert.Equal(JobStage.Done, completed.Stage);
        Assert.Equal(JobStage.Queued, pending.Stage);
        Assert.NotEqual(completed.Id, pending.Id);
        Assert.Null(ledger.Find("other", completed.Id));

        var restarted = new ClientJobLedger(LedgerDirectory);
        var existing = restarted.Submit(Request(), (_, _) => throw new InvalidOperationException("A duplicate was dispatched."));
        Assert.Equal(completed.Id, existing.Id);
        Assert.Equal(completed.Outcome!.ToJsonString(), existing.Outcome!.ToJsonString());
        var interrupted = restarted.Submit(Request(client: "other"),
            (_, _) => throw new InvalidOperationException("An interrupted job was dispatched."));
        Assert.Equal(pending.Id, interrupted.Id);
        Assert.Equal(ErrorCode.BridgeRestarted, interrupted.Outcome!.Error);
        Assert.Equal(JobStage.Done, interrupted.Stage);
        Assert.Equal(interrupted.Outcome.ToJsonString(),
            new ClientJobLedger(LedgerDirectory).Find("other", pending.Id)!.Outcome!.ToJsonString());
    }

    [Fact]
    public void Admission_storage_failure_leaves_the_key_retryable_without_dispatch()
    {
        File.WriteAllText(LedgerDirectory, "blocking file");
        var ledger = new ClientJobLedger(LedgerDirectory);
        var request = Request();
        Assert.Throws<IOException>(() => ledger.Submit(request,
            (_, _) => throw new InvalidOperationException("An unrecorded job was dispatched.")));

        File.Delete(LedgerDirectory);
        var admitted = ledger.Submit(request, (id, onCompleted) => new Job(id, ToJobRequest(request), DateTimeOffset.UtcNow, onCompleted));
        Assert.Equal(JobStage.Queued, admitted.Stage);
    }

    [Fact]
    public void Completion_is_persisted_while_a_reader_keeps_the_pending_snapshot_open()
    {
        var ledger = new ClientJobLedger(LedgerDirectory, _log);
        var request = Request();
        Job? job = null;
        var receipt = ledger.Submit(request, (id, onCompleted) =>
            job = new Job(id, ToJobRequest(request), DateTimeOffset.UtcNow, onCompleted));
        var path = Path.Combine(LedgerDirectory, receipt.Id.Value + ".json");
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        job!.Complete(ToolResult.Success("Open documents captured."), null, DateTimeOffset.UtcNow);

        using var original = JsonDocument.Parse(reader);
        Assert.Equal(JsonValueKind.Null, original.RootElement.GetProperty("outcome").ValueKind);
        var durable = ReadJson(File.ReadAllText(path));
        Assert.True(durable.GetProperty("outcome").GetProperty("ok").GetBoolean());
        var completed = ledger.Find(request.ClientId, receipt.Id);
        Assert.Equal(JobStage.Done, completed?.Stage);
        Assert.True(completed?.Outcome?.Ok);
        Assert.DoesNotContain(_log.Lines, line => line.StartsWith("service.job.outcome_write_failed", StringComparison.Ordinal));
    }

    [Fact]
    public void Outcome_storage_failure_is_retried_without_dispatching_the_job_again()
    {
        var ledger = new ClientJobLedger(LedgerDirectory, _log);
        var request = Request();
        Job? job = null;
        var receipt = ledger.Submit(request, (id, onCompleted) =>
            job = new Job(id, ToJobRequest(request), DateTimeOffset.UtcNow, onCompleted));
        var path = Path.Combine(LedgerDirectory, receipt.Id.Value + ".json");
        var pendingRecord = File.ReadAllBytes(path);
        File.Delete(path);
        Directory.CreateDirectory(path);

        job!.Complete(ToolResult.Success("Open documents captured."), null, DateTimeOffset.UtcNow);

        Directory.Delete(path);
        File.WriteAllBytes(path, pendingRecord);
        var saved = ledger.Submit(request, (_, _) => throw new InvalidOperationException("A duplicate was dispatched."));
        Assert.Equal(receipt.Id, saved.Id);
        Assert.True(saved.Outcome!.Ok);
        Assert.True(new ClientJobLedger(LedgerDirectory).Find(request.ClientId, receipt.Id)!.Outcome!.Ok);
    }

    [Fact]
    public void Only_the_registered_owner_can_cancel_a_queued_service_job()
    {
        _port.SetAvailability(new WorkerAvailability(false, true, "the SolidWorks worker is starting", DateTimeOffset.UtcNow));
        using var scheduler = new JobScheduler(_port, _log, null, new ResultCut(Path.Combine(_temp.Path, "results"), null),
            TimeProvider.System, SchedulerOptions.Default);
        var ledger = new ClientJobLedger(LedgerDirectory);
        var request = Request();
        var receipt = ledger.Submit(request, (id, onCompleted) => scheduler.Submit(ToJobRequest(request), id, onCompleted));

        Assert.Equal(ErrorCode.NotFound, ledger.Cancel("other", receipt.Id, scheduler).Error);
        Assert.Equal(ErrorCode.NotOwner, scheduler.Cancel(receipt.Id, "sim-service").Error);
        Assert.True(ledger.Cancel(request.ClientId, receipt.Id, scheduler).Ok);
        Assert.Equal(ErrorCode.Cancelled, ledger.Find(request.ClientId, receipt.Id)!.Outcome!.Error);
        Assert.Empty(_port.Sent);
    }
}
