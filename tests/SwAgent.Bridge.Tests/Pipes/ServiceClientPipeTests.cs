using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Pipes;

/// <summary>The service contract alongside MCP, over the secured Windows pipe and the fake worker.</summary>
public sealed class ServiceClientPipeTests
{
    private const string Operation = ServiceProtocol.ListOpenDocuments;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_the_intersection_of_versions_and_operations_is_negotiated()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { InstallPackage = false });
        var registration = Registration();
        var unsupportedVersion = await ExchangeHelloAsync(bridge, registration with { Versions = [99] });
        Assert.False(unsupportedVersion.Ok);
        Assert.Null(unsupportedVersion.Service);

        var unsupportedOperation = await ExchangeHelloAsync(bridge, registration with { Operations = ["exportStep"] });
        Assert.False(unsupportedOperation.Ok);
        Assert.Null(unsupportedOperation.Service);
        var unsupportedCapture = await ExchangeHelloAsync(bridge, registration with { Operations = ["captureStudy"] });
        Assert.False(unsupportedCapture.Ok);
        Assert.Null(unsupportedCapture.Service);

        await using var service = await ConnectAsync(bridge, registration with
        {
            Versions = [99, ServiceProtocol.Version],
            Operations = ["exportStep", Operation],
        });
        var denied = await RequestAsync(service,
            new ServiceSubmitMessage("export-001", "exportStep", JsonSerializer.SerializeToElement(new { })), Ct);
        Assert.False(denied.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain(bridge.Log.Lines, row => row.StartsWith("job.queued ", StringComparison.Ordinal));

        await using var agent = await bridge.ConnectAsync();
        var (status, isError) = await agent.CallAsync("sw_status");
        Assert.False(isError, status.ToJsonString());
        Assert.Equal("ready", status["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Invalid_service_export_input_does_not_create_a_job_or_start_preflight()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { InstallPackage = false });
        await using var service = await ConnectAsync(bridge, Registration() with
        {
            Operations = [ServiceProtocol.ExportOpenPartStep],
        });
        string[] invalidInputs =
        [
            """{"source":"C:\\Work\\sample.sldasm","outputFolder":"C:\\Work\\export","fileName":"sample.step"}""",
            """{"source":"sample.sldprt","outputFolder":"C:\\Work\\export","fileName":"sample.step"}""",
            """{"source":"C:\\Work\\sample.sldprt","outputFolder":"C:\\Work\\export","fileName":"sub/sample.step"}""",
            """{"source":"C:\\Work\\sample.sldprt","outputFolder":"C:\\Work\\export","fileName":"sample.step","code":"anything"}""",
        ];
        foreach (var input in invalidInputs)
        {
            var operation = new ServiceSubmitMessage("invalid-request", ServiceProtocol.ExportOpenPartStep, JsonElement.Parse(input));
            var rejected = await RequestAsync(service, operation, Ct);
            Assert.Equal("invalid_argument", rejected.GetProperty("error").GetProperty("code").GetString());
        }
        Assert.False(Directory.Exists(bridge.DataRoot.ClientJobsDir));
        Assert.DoesNotContain(bridge.Log.Lines, line => line.StartsWith("job.queued ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_job_is_observed_after_reconnect_and_bridge_restart_without_dispatching_again()
    {
        using var temp = new TempFolder();
        var setup = new BridgeSetup
        {
            ExistingDataRoot = new DataRoot(temp.Path),
            InstallPackage = false,
            Instance = FakeWorkers.NewInstance(),
            WorkerArgs = ["--fake-hold-service-read"],
        };
        var registration = Registration();
        var submit = new ServiceSubmitMessage("read-001", Operation, JsonSerializer.SerializeToElement(new { }),
            Guid.NewGuid().ToString(), "study-001");
        JobId jobId;
        JsonElement outcome;
        await using (var bridge = await BridgeUnderTest.StartAsync(setup))
        {
            await using (var initiator = await bridge.ConnectAsync(submit.InitiatingSessionId))
            await using (var first = await ConnectAsync(bridge, registration))
            {
                var receipt = await RequestAsync(first, submit, Ct);
                Assert.True(JobId.TryParse(receipt.GetProperty("id").GetString(), out jobId), receipt.GetRawText());
                Assert.Equal("user", receipt.GetProperty("slot").GetString());
                Assert.Equal(submit.InitiatingSessionId, receipt.GetProperty("initiatingSessionId").GetString());
                Assert.Equal(submit.StudyId, receipt.GetProperty("studyId").GetString());
                Assert.True(File.Exists(Path.Combine(bridge.DataRoot.ClientJobsDir, jobId.Value + ".json")));
                await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().HoldOffDeadline is not null,
                    TimeSpan.FromSeconds(10), "the service read to reach the fake worker's hold");
            }

            await using var second = await ConnectAsync(bridge, registration);
            var duplicate = await RequestAsync(second, submit, Ct);
            Assert.Equal(jobId.Value, duplicate.GetProperty("id").GetString());

            var conflict = await RequestAsync(second, submit with { StudyId = "study-002" }, Ct);
            Assert.False(conflict.GetProperty("ok").GetBoolean());

            await using var reader = await ConnectAsync(bridge, Registration());
            var ownerPoll = new ServicePollMessage(jobId);
            var foreignPoll = await RequestAsync(reader, ownerPoll, Ct);
            Assert.Equal("not_found", foreignPoll.GetProperty("error").GetProperty("code").GetString());
            var foreignCancel = await RequestAsync(reader, new ServiceCancelMessage(jobId), Ct);
            Assert.Equal("not_found", foreignCancel.GetProperty("error").GetProperty("code").GetString());

            await using var agent = await bridge.ConnectAsync(submit.InitiatingSessionId);
            var (status, statusError) = await agent.CallAsync("sw_status");
            Assert.False(statusError, status.ToJsonString());
            var attribution = status["running"]!["service"]!;
            Assert.Equal(registration.Name, attribution["client"]!.GetValue<string>());
            Assert.Equal(submit.InitiatingSessionId, attribution["initiatingSessionId"]!.GetValue<string>());
            Assert.Equal(submit.StudyId, attribution["studyId"]!.GetValue<string>());
            await FakeWorkers.Until(() =>
                StatusJsonFile.Read(bridge.DataRoot.StatusJsonPath)?["running"]?["service"]?["studyId"]?.GetValue<string>() == submit.StudyId,
                TimeSpan.FromSeconds(10), "the service attribution in status.json");
            var (_, agentCancelError) = await agent.CallAsync("sw_cancel", new { id = jobId.Value });
            Assert.True(agentCancelError);

            var running = bridge.Host.Supervisor.Snapshot();
            Assert.Equal(jobId, running.RunningJob);
            Assert.True(await bridge.Host.Supervisor.ReleaseInputAsync(jobId, running.WorkerGeneration!));

            using var completion = Deadline(Ct);
            while (true)
            {
                var current = await RequestAsync(second, ownerPoll, completion.Token);
                Assert.Equal(jobId.Value, current.GetProperty("id").GetString());
                if (current.TryGetProperty("outcome", out outcome) && outcome.ValueKind == JsonValueKind.Object)
                    break;
                await Task.Delay(100, completion.Token);
            }

            Assert.True(outcome.GetProperty("ok").GetBoolean(), outcome.GetRawText());
            Assert.Equal("job continued after release", outcome.GetProperty("value").GetString());
            Assert.Single(bridge.Log.Lines, row => row.StartsWith($"job.dispatched {jobId.Value} ", StringComparison.Ordinal));
        }

        await using var restarted = await BridgeUnderTest.StartAsync(setup);
        await using var restored = await ConnectAsync(restarted, registration);
        var poll = await RequestAsync(restored, new ServicePollMessage(jobId), Ct);
        Assert.Equal(outcome.GetRawText(), poll.GetProperty("outcome").GetRawText());
        var resumed = await RequestAsync(restored, submit, Ct);
        Assert.Equal(jobId.Value, resumed.GetProperty("id").GetString());
        Assert.Equal(outcome.GetRawText(), resumed.GetProperty("outcome").GetRawText());
        Assert.DoesNotContain(restarted.Log.Lines, row => row.StartsWith("job.queued ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_prunes_old_agent_results_and_keeps_the_full_durable_service_outcome()
    {
        using var temp = new TempFolder();
        var dataRoot = new DataRoot(temp.Path);
        var setup = new BridgeSetup
        {
            ExistingDataRoot = dataRoot,
            InstallPackage = false,
            Instance = FakeWorkers.NewInstance(),
            WorkerArgs = ["--fake-large-service-read"],
        };
        var registration = Registration();
        var submit = new ServiceSubmitMessage("large-read", Operation, JsonSerializer.SerializeToElement(new { }));
        JobId jobId;
        string servicePath;
        string agentPath;
        await using (var bridge = await BridgeUnderTest.StartAsync(setup))
        {
            await using var service = await ConnectAsync(bridge, registration);
            var submitted = await RequestAsync(service, submit, Ct);
            jobId = JobId.Parse(submitted.GetProperty("id").GetString()!);
            using var completion = Deadline(Ct);
            JsonElement outcome;
            while (true)
            {
                var receipt = await RequestAsync(service, new ServicePollMessage(jobId), completion.Token);
                if (receipt.GetProperty("outcome") is { ValueKind: JsonValueKind.Object } finished)
                {
                    outcome = finished;
                    break;
                }
                await Task.Delay(100, completion.Token);
            }

            Assert.True(outcome.GetProperty("ok").GetBoolean(), outcome.GetRawText());
            Assert.True(outcome.GetProperty("truncated").GetBoolean());
            servicePath = outcome.GetProperty("fullResultPath").GetString()!;
            Assert.Equal(dataRoot.ResultPath(jobId), servicePath, ignoreCase: true);
            Assert.True(File.Exists(servicePath));

            await using var agent = await bridge.ConnectAsync();
            var (agentResult, agentError) = await agent.CallAsync("sw_feature_tree", new { file = @"C:\big.sldprt" });
            Assert.False(agentError, agentResult.ToJsonString());
            Assert.True(agentResult["truncated"]!.GetValue<bool>());
            agentPath = PathTranslator.ToWindows(agentResult["fullResultPath"]!.GetValue<string>(), CallerInfo.Wsl("Ubuntu"));
            Assert.True(File.Exists(agentPath));
        }

        var old = DateTime.UtcNow - BridgeHost.ResultRetention - TimeSpan.FromDays(1);
        File.SetLastWriteTimeUtc(servicePath, old);
        File.SetLastWriteTimeUtc(agentPath, old);

        await using var restarted = await BridgeUnderTest.StartAsync(setup);
        Assert.False(File.Exists(agentPath));
        await using var reconnected = await ConnectAsync(restarted, registration);
        var persisted = await RequestAsync(reconnected, new ServicePollMessage(jobId), Ct);
        var retainedPath = persisted.GetProperty("outcome").GetProperty("fullResultPath").GetString();
        Assert.Equal(servicePath, retainedPath);
        using var full = JsonDocument.Parse(await File.ReadAllTextAsync(retainedPath!, Ct));
        var documents = full.RootElement.GetProperty("value");
        Assert.Equal(2000, documents.GetArrayLength());
        Assert.Equal("Part1999.sldprt", documents[1999].GetString());
        Assert.DoesNotContain(restarted.Log.Lines, row => row.StartsWith("job.queued ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_open_part_export_uses_one_durable_guarded_change_across_reconnects(bool approve)
    {
        using var temp = new TempFolder();
        var presenter = new ServiceExportApproval();
        var setup = new BridgeSetup
        {
            ExistingDataRoot = new DataRoot(temp.Path),
            InstallPackage = false,
            Instance = FakeWorkers.NewInstance(),
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step", "--fake-open-step-source", "valid", "--fake-step-restore"],
            WriteApprovalPresenter = presenter,
            SessionGrace = TimeSpan.FromMilliseconds(100),
        };
        var registration = ExportRegistration();
        var submit = ExportSubmission(Guid.NewGuid().ToString());
        JobId job;
        string change;
        JsonElement outcome;

        await using (var bridge = await BridgeUnderTest.StartAsync(setup))
        {
            await WaitForWriteWorker(bridge);
            await using (var initiator = await bridge.ConnectAsync(submit.InitiatingSessionId))
            await using (var service = await ConnectAsync(bridge, registration))
            {
                var receipt = await RequestAsync(service, submit, Ct);
                Assert.True(receipt.GetProperty("ok").GetBoolean(), receipt.GetRawText());
                job = JobId.Parse(receipt.GetProperty("id").GetString()!);
                change = receipt.GetProperty("changeId").GetString()!;
                Assert.True(ChangeHistory.IsId(change));
            }

            using var completion = Deadline(Ct);
            var approval = await presenter.Shown.Task.WaitAsync(completion.Token);
            Assert.Contains("Sim", approval.Owner, StringComparison.Ordinal);
            Assert.Contains(submit.InitiatingSessionId!, approval.Owner, StringComparison.Ordinal);
            Assert.Contains(submit.StudyId!, approval.Owner, StringComparison.Ordinal);
            Assert.Equal(new string('c', 64), approval.LiveSourceToken);

            await using var serviceOwner = await ConnectAsync(bridge, registration);
            var repeated = await RequestAsync(serviceOwner, submit, completion.Token);
            Assert.Equal(job.Value, repeated.GetProperty("id").GetString());
            Assert.Equal(change, repeated.GetProperty("changeId").GetString());
            Assert.Equal("confirming", repeated.GetProperty("state").GetString());
            await using var foreign = await ConnectAsync(bridge, ExportRegistration());
            var foreignCancel = await RequestAsync(foreign, new ServiceCancelMessage(job), completion.Token);
            Assert.Equal("not_found", foreignCancel.GetProperty("error").GetProperty("code").GetString());

            await using var agent = await bridge.ConnectAsync(submit.InitiatingSessionId);
            var (denied, deniedError) = await agent.CallAsync("sw_cancel", new { id = change });
            Assert.True(deniedError);
            Assert.Equal("not_owner", denied["error"]!["code"]!.GetValue<string>());
            var (status, statusError) = await agent.CallAsync("sw_status");
            Assert.False(statusError);
            Assert.Equal(job.Value, status["writeChange"]!["service"]!["jobId"]!.GetValue<string>());

            if (approve)
                presenter.Response.SetResult(true);
            else
                Assert.True((await RequestAsync(serviceOwner, new ServiceCancelMessage(job), completion.Token)).GetProperty("ok").GetBoolean());
            outcome = await ServiceOutcome(serviceOwner, job, completion.Token);
            Assert.Equal(approve, outcome.GetProperty("ok").GetBoolean());
            if (!approve)
                Assert.Equal("cancelled", outcome.GetProperty("error").GetProperty("code").GetString());
            var history = bridge.Host.Changes.Find(change)!;
            Assert.Equal(job, history.Owner.ServiceJobId);
            var bound = WriteActRequest.Parse(history.Approval!.Value);
            Assert.Equal(new ServiceOpenStepProvenance(job, "34.0.0"), bound.Plan.ServiceOpenStep);
            Assert.Equal(approval.PlanSha256, bound.PlanHash);
            Assert.Equal(approve ? 1 : 0, history.Stages.Count(step => step.Stage == ChangeStage.Acting));
        }

        await using var restarted = await BridgeUnderTest.StartAsync(setup);
        await using var reconnected = await ConnectAsync(restarted, registration);
        var existing = await RequestAsync(reconnected, submit, Ct);
        Assert.Equal(job.Value, existing.GetProperty("id").GetString());
        Assert.Equal(change, existing.GetProperty("changeId").GetString());
        Assert.Equal(outcome.GetRawText(), existing.GetProperty("outcome").GetRawText());
        Assert.DoesNotContain(restarted.Log.Lines, row => row.StartsWith("job.queued ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_service_export_refuses_a_closed_source_without_confirmation_or_act()
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step", "--fake-open-step-source", "closed", "--fake-step-restore"],
            WriteApprovalPresenter = presenter,
        });
        await WaitForWriteWorker(bridge);
        await using var service = await ConnectAsync(bridge, ExportRegistration());
        var receipt = await RequestAsync(service, ExportSubmission(), Ct);
        Assert.True(receipt.GetProperty("ok").GetBoolean(), receipt.GetRawText());
        var job = JobId.Parse(receipt.GetProperty("id").GetString()!);
        using var completion = Deadline(Ct);
        var outcome = await ServiceOutcome(service, job, completion.Token);
        Assert.Equal("preflight_failed", outcome.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("must still be open", outcome.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.False(presenter.Shown.Task.IsCompleted);
        var change = bridge.Host.Changes.Find(receipt.GetProperty("changeId").GetString()!)!;
        Assert.DoesNotContain(change.Stages, step => step.Stage == ChangeStage.Acting);
    }

    private static async Task<JsonElement> ServiceOutcome(FramedChannel service, JobId job, CancellationToken cancellationToken)
    {
        while (true)
        {
            var receipt = await RequestAsync(service, new ServicePollMessage(job), cancellationToken);
            if (receipt.GetProperty("outcome") is { ValueKind: JsonValueKind.Object } outcome)
                return outcome;
            await Task.Delay(100, cancellationToken);
        }
    }

    private static Task WaitForWriteWorker(BridgeUnderTest bridge) =>
        FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { Attached.Pid: 4242, State: BridgeState.Ready },
            TimeSpan.FromSeconds(10), "the write-capable fake worker");

    [Theory]
    [InlineData("34.1.1")]
    [InlineData("34.1.2")]
    public async Task A_service_export_does_not_qualify_an_ordinary_bridge_on_a_new_revision(string revision)
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4321", "--fake-closed-step", "--fake-open-step-source", "valid", "--fake-revision", revision],
            WriteApprovalPresenter = presenter,
        });
        await using var service = await ConnectAsync(bridge, ExportRegistration());
        var receipt = await RequestAsync(service, ExportSubmission(), Ct);

        Assert.Equal("done", receipt.GetProperty("state").GetString());
        Assert.Equal("bridge_unavailable", receipt.GetProperty("outcome").GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(bridge.Log.Lines, row => row.StartsWith("job.queued ", StringComparison.Ordinal));
    }

    private static ServiceSubmitMessage ExportSubmission(string? initiatingSession = null) =>
        new("write-001", ServiceProtocol.ExportOpenPartStep, JsonSerializer.SerializeToElement(new
        {
            source = @"C:\Work\sample.sldprt",
            outputFolder = @"C:\Work\export",
            fileName = "sample.step",
        }), initiatingSession, "study-001");

    private static ServiceClientRegistration ExportRegistration() =>
        Registration() with { Operations = [ServiceProtocol.ExportOpenPartStep] };

    private sealed class ServiceExportApproval : IWriteApprovalPresenter
    {
        public TaskCompletionSource<WriteApproval> Shown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            Shown.TrySetResult(approval);
            return Response.Task.WaitAsync(cancellationToken);
        }
    }

    private static ServiceClientRegistration Registration() =>
        new("Sim", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), [ServiceProtocol.Version], [Operation]);

    private static CancellationTokenSource Deadline(CancellationToken cancellationToken)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        return limit;
    }

    private static AgentHello Hello(ServiceClientRegistration registration) =>
        new(ClientRole.App, HelloLine.ProtocolVersion, "0.1.0", Guid.NewGuid().ToString(), CallerPlatform.Windows, Service: registration);

    private static async Task<HelloReply> ExchangeHelloAsync(BridgeUnderTest bridge, ServiceClientRegistration registration)
    {
        using var limit = Deadline(Ct);
        await using var pipe = await FakeShim.ConnectAsync(bridge.PipeName, limit.Token);
        await HelloLine.WriteAsync(pipe, Hello(registration), limit.Token);
        return await HelloLine.ReadReplyAsync(pipe, limit.Token);
    }

    private static async Task<FramedChannel> ConnectAsync(BridgeUnderTest bridge, ServiceClientRegistration registration)
    {
        using var limit = Deadline(Ct);
        var pipe = await FakeShim.ConnectAsync(bridge.PipeName, limit.Token);
        try
        {
            await HelloLine.WriteAsync(pipe, Hello(registration), limit.Token);
            var reply = await HelloLine.ReadReplyAsync(pipe, limit.Token);
            Assert.True(reply.Ok, reply.Reason);
            var agreement = Assert.IsType<ServiceClientAgreement>(reply.Service);
            Assert.Equal(ServiceProtocol.Version, agreement.Version);
            Assert.Equal(Assert.Single(registration.Operations, operation => operation is Operation or ServiceProtocol.ExportOpenPartStep), Assert.Single(agreement.Operations));
            return new FramedChannel(pipe, maxFrameBytes: ServiceProtocol.MaxFrameBytes);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    private static async Task<JsonElement> RequestAsync(FramedChannel connection, IpcMessage request, CancellationToken cancellationToken)
    {
        using var limit = Deadline(cancellationToken);
        await connection.SendAsync(request, limit.Token);
        var reply = Assert.IsType<ServiceReplyMessage>(await connection.ReceiveAsync(limit.Token));
        return reply.Result;
    }
}