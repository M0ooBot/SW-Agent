using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Study;
using SwAgent.Tests.Shared;
using SwAgent.Win32.Files;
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

        await using var service = await ConnectAsync(bridge, registration with
        {
            Versions = [99, ServiceProtocol.Version],
            Operations = ["exportStep", Operation, ServiceProtocol.RunQuery],
        });
        var denied = await RequestAsync(service,
            new ServiceSubmitMessage("export-001", "exportStep", JsonSerializer.SerializeToElement(new { })), Ct);
        Assert.False(denied.GetProperty("ok").GetBoolean());
        var delegated = await RequestAsync(service, new ServiceSubmitMessage("delegated-v1", ServiceProtocol.RunQuery,
            JsonSerializer.SerializeToElement(new { code = "OpenDocuments()" }), Grant: "unknown"), Ct);
        Assert.Contains("operation was not negotiated", delegated.GetRawText(), StringComparison.Ordinal);
        var legacyWithGrant = await RequestAsync(service, new ServiceSubmitMessage("grant-v1", Operation,
            JsonSerializer.SerializeToElement(new { }), Grant: "unknown"), Ct);
        Assert.Contains("operation does not accept a service grant", legacyWithGrant.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(bridge.Log.Lines, row => row.StartsWith("job.queued ", StringComparison.Ordinal));

        await using var agent = await bridge.ConnectAsync();
        var (status, isError) = await agent.CallAsync("sw_status");
        Assert.False(isError, status.ToJsonString());
        Assert.Equal("ready", status["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_submission_during_app_restart_does_not_consume_the_durable_request_key()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { InstallPackage = false });
        var registration = Registration();
        var request = new ServiceSubmitMessage("retry-after-app-restart", Operation, JsonSerializer.SerializeToElement(new { }));
        await using (var first = await ConnectAsync(bridge, registration))
        {
            var (admission, reason) = bridge.Host.TryReserveUpdate();
            Assert.Null(reason);
            Assert.NotNull(admission);
            using (admission)
            {
                var refused = await RequestAsync(first, request, Ct);
                Assert.Equal("bridge_unavailable", refused.GetProperty("error").GetProperty("code").GetString());
                Assert.False(Directory.Exists(bridge.DataRoot.ClientJobsDir));
            }
        }

        await using var reconnected = await ConnectAsync(bridge, registration);
        var accepted = await RequestAsync(reconnected, request, Ct);
        Assert.True(accepted.GetProperty("ok").GetBoolean(), accepted.GetRawText());
        Assert.NotNull(accepted.GetProperty("id").GetString());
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
    public async Task Capture_requires_exact_input_and_returns_a_durable_refusal_without_a_qualified_worker()
    {
        using var temp = new TempFolder();
        var setup = new BridgeSetup { ExistingDataRoot = new DataRoot(temp.Path), InstallPackage = false };
        var registration = Registration() with { Operations = [ServiceProtocol.CaptureStudy] };
        var submission = new ServiceSubmitMessage("capture-001", ServiceProtocol.CaptureStudy,
            JsonSerializer.SerializeToElement(new { source = @"C:\Work\master.sldasm", runFolder = @"C:\Work\run" }),
            "agent-session", "study-001");
        JobId id;
        await using (var bridge = await BridgeUnderTest.StartAsync(setup))
        {
            await using var service = await ConnectAsync(bridge, registration);
            var missingStudy = await RequestAsync(service, submission with { StudyId = null }, Ct);
            Assert.Equal("invalid_argument", missingStudy.GetProperty("error").GetProperty("code").GetString());
            Assert.False(Directory.Exists(bridge.DataRoot.ClientJobsDir));

            var refused = await RequestAsync(service, submission, Ct);
            id = JobId.Parse(refused.GetProperty("id").GetString()!);
            Assert.Equal("done", refused.GetProperty("state").GetString());
            Assert.False(refused.GetProperty("outcome").GetProperty("ok").GetBoolean());
            Assert.DoesNotContain(bridge.Log.Lines, row => row.StartsWith("job.queued ", StringComparison.Ordinal));
        }

        await using var restarted = await BridgeUnderTest.StartAsync(setup);
        await using var restored = await ConnectAsync(restarted, registration);
        var duplicate = await RequestAsync(restored, submission, Ct);
        Assert.Equal(id.Value, duplicate.GetProperty("id").GetString());
        var polled = await RequestAsync(restored, new ServicePollMessage(id), Ct);
        Assert.Equal(duplicate.GetRawText(), polled.GetRawText());
        var conflict = await RequestAsync(restored, submission with { StudyId = "other-study" }, Ct);
        Assert.Equal("invalid_argument", conflict.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(restarted.Log.Lines, row => row.StartsWith("job.queued ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("32.5.0")]
    [InlineData("33.3.0")]
    [InlineData("34.0.0")]
    [InlineData("34.1.2")]
    [InlineData("34.1.1")]
    public async Task Capture_refuses_other_majors_and_unqualified_native_shapes_before_approval(string revision)
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-revision", revision, "--fake-study-capture", "ineligible"],
            WriteApprovalPresenter = presenter,
        });
        await WaitForWriteWorker(bridge);
        await using var service = await ConnectAsync(bridge, Registration() with { Operations = [ServiceProtocol.CaptureStudy] });
        var submission = new ServiceSubmitMessage("unqualified", ServiceProtocol.CaptureStudy,
            JsonSerializer.SerializeToElement(new { source = @"C:\Work\master.sldasm", runFolder = @"C:\Work\run" }), StudyId: "study-001");
        var receipt = await RequestAsync(service, submission, Ct);
        var id = JobId.Parse(receipt.GetProperty("id").GetString()!);
        using var limit = Deadline(Ct);
        var outcome = await ServiceOutcome(service, id, limit.Token);
        Assert.Equal("preflight_failed", outcome.GetProperty("error").GetProperty("code").GetString());
        Assert.False(presenter.Shown.Task.IsCompleted);
        Assert.DoesNotContain(bridge.Log.Lines, line => line.StartsWith("job.queued ", StringComparison.Ordinal) &&
            line.Contains(StudyCaptureActRequest.Tool, StringComparison.Ordinal));
        // The 2026 SP1.1 evidence covers every 2026 service pack; other majors are refused at admission.
        if (StepRevisionQualification.Major(revision) != 34)
        {
            Assert.DoesNotContain(bridge.Log.Lines, line => line.StartsWith("job.queued ", StringComparison.Ordinal));
            Assert.Contains("not yet verified", outcome.GetProperty("error").GetProperty("message").GetString());
            var diagnostic = outcome.GetProperty("diagnostic");
            Assert.Equal(revision, diagnostic.GetProperty("revision").GetString());
            Assert.Equal(StudyCaptureActRequest.Capability, diagnostic.GetProperty("capability").GetString());
            Assert.False(diagnostic.GetProperty("approvalCouldProceed").GetBoolean());
        }
    }

    // Issue #18: the bridge verifies a capture receipt whole, so one over the result cap verifies. The change record keeps it
    // bounded, and the app's outcome keeps every handoff field it reads (tools/e3-public-study-capture.py); only the bulky worker log
    // is left out, to the service job's kept results file.
    [Fact]
    public async Task A_verified_capture_receipt_over_the_result_cap_keeps_every_handoff_field_for_the_app()
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-revision", "34.1.1", "--fake-study-capture", "ok", "--fake-large-receipts"],
            WriteApprovalPresenter = presenter,
        });
        await WaitForWriteWorker(bridge);
        var registration = Registration() with { Operations = [ServiceProtocol.CaptureStudy] };
        await using var service = await ConnectAsync(bridge, registration);
        var submitted = await RequestAsync(service, new ServiceSubmitMessage("capture-large", ServiceProtocol.CaptureStudy,
            JsonSerializer.SerializeToElement(new { source = @"C:\Work\master.sldasm", runFolder = @"C:\Work\run" }),
            "agent-session", "study-001"), Ct);
        var jobId = JobId.Parse(submitted.GetProperty("id").GetString()!);
        var changeId = submitted.GetProperty("changeId").GetString()!;
        using var limit = Deadline(Ct);
        _ = await presenter.Shown.Task.WaitAsync(limit.Token);
        presenter.Response.SetResult(true);

        var outcome = await ServiceOutcome(service, jobId, limit.Token);
        Assert.True(outcome.GetProperty("ok").GetBoolean(), outcome.GetRawText());
        Assert.Equal("ok", outcome.GetProperty("outcome").GetString());
        Assert.Equal(changeId, outcome.GetProperty("changeId").GetString());
        Assert.Equal(jobId.Value, outcome.GetProperty("serviceJobId").GetString());
        Assert.Equal("study-001", outcome.GetProperty("studyId").GetString());
        Assert.Equal(registration.Name, outcome.GetProperty("client").GetString());
        Assert.Equal(AgentSession.SessionRef("agent-session"), outcome.GetProperty("initiatingSession").GetString());
        Assert.Equal(64, outcome.GetProperty("planHash").GetString()!.Length);
        Assert.Equal(@"C:\Work\run\capture.json", outcome.GetProperty("manifest").GetString());
        Assert.Equal(@"C:\Work\run", outcome.GetProperty("runFolder").GetString());
        Assert.Equal(new string('F', 64), outcome.GetProperty("captureSha256").GetString());
        Assert.True(outcome.GetProperty("verification").GetProperty("referenceClosureVerified").GetBoolean());
        Assert.False(outcome.TryGetProperty("workerLog", out _));
        Assert.True(outcome.GetProperty("truncated").GetBoolean());
        var path = outcome.GetProperty("fullResultPath").GetString()!;
        Assert.Equal(bridge.DataRoot.ResultPath(jobId), path, ignoreCase: true);
        using var whole = JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct));
        Assert.Equal(30_000, whole.RootElement.GetProperty("workerLog").GetString()!.Length);
        Assert.True(bridge.Host.Changes.Find(changeId)!.Report!.ToJsonString().Length <= ResultText.MaxResultChars);
    }

    // Review item B: a study variant's act job runs under its service job's id, which also names the change's whole report. The
    // worker's receipt has its own file, so neither overwrites the other, and each id shows its own whole result.
    [Fact]
    public async Task A_variant_over_the_result_cap_keeps_its_handoff_and_its_worker_receipt_apart_from_its_report()
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-revision", "34.1.1", "--fake-study-capture", "ok"],
            StudyWorkerArgs = ["--fake-attached", "5555", "--fake-revision", "34.1.1", "--fake-study-variant", "ok", "--fake-large-receipts"],
            WriteApprovalPresenter = presenter,
        });
        await WaitForWriteWorker(bridge);
        var registration = Registration() with { Operations = [ServiceProtocol.CaptureStudy, ServiceProtocol.RebuildStudyVariant] };
        await using var service = await ConnectAsync(bridge, registration);
        var capture = new ServiceSubmitMessage("capture-for-large-variant", ServiceProtocol.CaptureStudy,
            JsonSerializer.SerializeToElement(new { source = @"C:\Work\master.sldasm", runFolder = @"C:\Work\run", authorizeVariants = true }),
            StudyId: "study-001");
        var captureId = JobId.Parse((await RequestAsync(service, capture, Ct)).GetProperty("id").GetString()!);
        using var limit = Deadline(Ct);
        _ = await presenter.Shown.Task.WaitAsync(limit.Token);
        presenter.Response.SetResult(true);
        var captured = await ServiceOutcome(service, captureId, limit.Token);
        Assert.True(captured.GetProperty("ok").GetBoolean(), captured.GetRawText());

        var input = new StudyVariantInput(captureId, captured.GetProperty("captureSha256").GetString()!, "captured-first.sldprt",
            .04, new("plane", "firewall", StudyAircraftDatum.FirewallBox, [20, 10, 0]), ["base-cap-near"]);
        var variantId = JobId.Parse((await RequestAsync(service, new ServiceSubmitMessage("large-variant",
            ServiceProtocol.RebuildStudyVariant, input.ToPayload(), "agent-session", "study-001"), Ct)).GetProperty("id").GetString()!);
        var outcome = await ServiceOutcome(service, variantId, limit.Token);

        Assert.True(outcome.GetProperty("ok").GetBoolean(), outcome.GetRawText());
        var changeId = outcome.GetProperty("changeId").GetString()!;
        foreach (var field in new[] { "stepPath", "stepSha256", "manifest", "captureChangeId", "serviceJobId" })
            Assert.True(outcome.TryGetProperty(field, out _), field);
        Assert.False(outcome.TryGetProperty("workerLog", out _));
        Assert.True(outcome.GetProperty("truncated").GetBoolean());
        var reportFile = outcome.GetProperty("fullResultPath").GetString()!;
        Assert.Equal(bridge.DataRoot.ResultPath(variantId), reportFile, ignoreCase: true);
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(reportFile, Ct));
        Assert.Equal(changeId, report.RootElement.GetProperty("changeId").GetString());
        Assert.Equal("ok", report.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(30_000, report.RootElement.GetProperty("workerLog").GetString()!.Length);

        var workerFile = Path.Combine(bridge.DataRoot.ResultsDir, variantId.Value + "-worker.json");
        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(workerFile, Ct));
        Assert.False(receipt.RootElement.TryGetProperty("outcome", out _));
        Assert.Equal("ok", receipt.RootElement.GetProperty("status").GetString());
        Assert.Equal(30_000, receipt.RootElement.GetProperty("workerLog").GetString()!.Length);
    }

    [Fact]
    public async Task A_verified_export_receipt_over_the_result_cap_keeps_every_handoff_field_for_the_app()
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step", "--fake-open-step-source", "valid", "--fake-step-restore",
                "--fake-revision", "34.1.1", "--fake-large-receipts"],
            WriteApprovalPresenter = presenter,
        });
        await WaitForWriteWorker(bridge);
        var submit = ExportSubmission(Guid.NewGuid().ToString());
        await using var initiator = await bridge.ConnectAsync(submit.InitiatingSessionId);
        await using var service = await ConnectAsync(bridge, ExportRegistration());
        var receipt = await RequestAsync(service, submit, Ct);
        Assert.True(receipt.GetProperty("ok").GetBoolean(), receipt.GetRawText());
        var jobId = JobId.Parse(receipt.GetProperty("id").GetString()!);
        var changeId = receipt.GetProperty("changeId").GetString()!;
        using var limit = Deadline(Ct);
        _ = await presenter.Shown.Task.WaitAsync(limit.Token);
        presenter.Response.SetResult(true);

        var outcome = await ServiceOutcome(service, jobId, limit.Token);
        Assert.True(outcome.GetProperty("ok").GetBoolean(), outcome.GetRawText());
        Assert.Equal(changeId, outcome.GetProperty("changeId").GetString());
        Assert.False(outcome.TryGetProperty("workerLog", out _));
        Assert.True(outcome.GetProperty("truncated").GetBoolean());
        // Every field of the export receipt except the bulky log reaches the app as the worker reported it.
        using var whole = JsonDocument.Parse(await File.ReadAllTextAsync(outcome.GetProperty("fullResultPath").GetString()!, Ct));
        foreach (var field in whole.RootElement.EnumerateObject().Where(field => field.Name is not ("workerLog" or "summary")))
            Assert.True(JsonElement.DeepEquals(field.Value, outcome.GetProperty(field.Name)), field.Name);
    }

    // Review item A: kept fields alone may be over the frame. Long receipt lists keep their first elements; an error alone over the
    // frame leaves only what identifies the outcome. Either way the reply is sent, and the whole outcome is in its file.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_service_reply_always_fits_its_frame(bool hugeError)
    {
        using var temp = new TempFolder();
        var replies = new ServicePipeSession(null!, null!, null!, null!, null!, new ResultCut(temp.Path, null), new MemoryLog(), () => { });
        var job = JobId.New();
        var request = new ClientJobRequest("owner", "key", ServiceProtocol.CaptureStudy, JsonSerializer.SerializeToElement(new { }),
            SlotId.User, "agent-session", "study-001", "Sim");
        var findings = new JsonArray([.. Enumerable.Range(0, 400).Select(i => (JsonNode)new JsonObject
            { ["kind"] = "artifactRetained", ["path"] = i + new string('p', 900) })]);
        string[] handoff = ["changeId", "outcome", "serviceJobId", "studyId", "client", "initiatingSession", "manifest", "manifestSha256",
            "captureSha256", "runFolder", "stepPath", "stepSha256"];
        var outcome = ToolResult.Failure(ErrorCode.VerifyIncomplete, hugeError ? new string('e', 300_000) : "Not verified.")
            .WithField("changeId", "c_" + new string('2', 26)).WithField("outcome", "partial").WithField("serviceJobId", job.Value)
            .WithField("studyId", "study-001").WithField("client", "Sim").WithField("initiatingSession", "s-0123456789ab")
            .WithField("manifest", @"C:\Work\run\capture.json").WithField("manifestSha256", new string('E', 64))
            .WithField("captureSha256", new string('F', 64)).WithField("runFolder", @"C:\Work\run")
            .WithField("stepPath", @"C:\Work\run\variant.step").WithField("stepSha256", new string('D', 64))
            .WithField("findings", findings);
        var reply = replies.Receipt(new ClientJobReceipt(request, job, JobStage.Done, outcome, null)).ToJson();

        Assert.True(IpcSerializer.Serialize(new ServiceReplyMessage(JsonElement.Parse(reply.ToJsonString()))).Length <= ServiceProtocol.MaxFrameBytes);
        var sent = reply["outcome"]!.AsObject();
        Assert.Equal("verify_incomplete", sent["error"]!["code"]!.GetValue<string>());
        foreach (var field in handoff)
            Assert.True(JsonNode.DeepEquals(outcome.ToJson()[field], sent[field]), field);
        Assert.True(sent["truncated"]!.GetValue<bool>());
        Assert.Equal(outcome.ToJsonString(), File.ReadAllText(sent["fullResultPath"]!.GetValue<string>()));
        if (hugeError)
            Assert.False(sent.ContainsKey("findings"));
        else
        {
            Assert.Equal("Not verified.", sent["error"]!["message"]!.GetValue<string>());
            Assert.Equal(400 - sent["findings"]!.AsArray().Count, sent["omittedElements"]!["findings"]!.GetValue<int>());
        }
    }

    // A service reply is the app's protocol, not an agent's view: an outcome over the agent cap is sent whole, and one over the
    // service frame leaves out only its bulk, never a handoff field.
    [Theory]
    [InlineData(100_000, false)]
    [InlineData(400_000, true)]
    public void A_service_outcome_is_held_to_its_frame_not_the_agent_cap(int logCharacters, bool overFrame)
    {
        using var temp = new TempFolder();
        var cut = new ResultCut(temp.Path, null);
        var replies = new ServicePipeSession(null!, null!, null!, null!, null!, cut, new MemoryLog(), () => { });
        var job = JobId.New();
        var request = new ClientJobRequest("owner", "key", ServiceProtocol.RebuildStudyVariant, JsonSerializer.SerializeToElement(new { }),
            SlotId.Study, "agent-session", "study-001", "Sim");
        var outcome = ToolResult.Success("Published the variant.", ("changeId", "c_" + new string('1', 26)), ("outcome", "ok"),
            ("serviceJobId", job.Value), ("stepPath", @"C:\Work\run\variant.step"), ("stepSha256", new string('D', 64)),
            ("manifest", @"C:\Work\run\geometry.json"), ("manifestSha256", new string('E', 64)), ("workerLog", new string('x', logCharacters)));
        var reply = replies.Receipt(new ClientJobReceipt(request, job, JobStage.Done, outcome, null)).ToJson();

        Assert.True(IpcSerializer.Serialize(new ServiceReplyMessage(JsonElement.Parse(reply.ToJsonString()))).Length <= ServiceProtocol.MaxFrameBytes);
        var sent = reply["outcome"]!.AsObject();
        foreach (var field in new[] { "changeId", "outcome", "serviceJobId", "stepPath", "stepSha256", "manifest", "manifestSha256" })
            Assert.True(JsonNode.DeepEquals(outcome.ToJson()[field], sent[field]), field);
        Assert.Equal(overFrame, !sent.ContainsKey("workerLog"));
        Assert.Equal(overFrame, sent["truncated"]?.GetValue<bool>() == true);
        if (overFrame)
            Assert.Equal(outcome.ToJsonString(), File.ReadAllText(sent["fullResultPath"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("ok", "ok")]
    [InlineData("published", "ok")]
    [InlineData("missing", "partial")]
    [InlineData("malformed-identity", "partial")]
    [InlineData("malformed-leaves", "partial")]
    public async Task Capture_requires_confirmation_and_reconciles_only_a_verified_publication(string mode, string expected)
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-revision", "34.1.1", "--fake-study-capture", mode],
            WriteApprovalPresenter = presenter,
        });
        await WaitForWriteWorker(bridge);
        var registration = Registration() with { Operations = [ServiceProtocol.CaptureStudy] };
        await using var service = await ConnectAsync(bridge, registration);
        var submission = new ServiceSubmitMessage("capture-002", ServiceProtocol.CaptureStudy,
            JsonSerializer.SerializeToElement(new
            {
                source = @"C:\Work\master.sldasm",
                runFolder = @"C:\Work\run",
                authorizeVariants = mode.StartsWith("malformed-", StringComparison.Ordinal),
            }),
            "agent-session", "study-001");
        var submitted = await RequestAsync(service, submission, Ct);
        var jobId = JobId.Parse(submitted.GetProperty("id").GetString()!);
        var changeId = submitted.GetProperty("changeId").GetString()!;
        using var limit = Deadline(Ct);
        var review = await presenter.Shown.Task.WaitAsync(limit.Token);
        Assert.Equal("Capture study copy", review.Action);
        Assert.Equal(@"C:\Work\run", review.Destination);
        Assert.Equal(4, review.Paths.Length);
        Assert.Contains(registration.Name, review.Owner, StringComparison.Ordinal);
        Assert.Contains("study-001", review.Owner, StringComparison.Ordinal);
        Assert.Equal(ChangeStage.Confirming, bridge.Host.Changes.Find(changeId)!.Stage);
        presenter.Response.SetResult(true);

        var outcome = await ServiceOutcome(service, jobId, limit.Token);
        Assert.Equal(expected, outcome.GetProperty("outcome").GetString());
        if (expected == "ok")
        {
            Assert.Equal(jobId.Value, outcome.GetProperty("serviceJobId").GetString());
            Assert.Equal("study-001", outcome.GetProperty("studyId").GetString());
            Assert.Equal(@"C:\Work\run\capture.json", outcome.GetProperty("manifest").GetString());
            // Any session can read the change report through sw_change: it names the initiator by label only.
            Assert.Equal(AgentSession.SessionRef("agent-session"), outcome.GetProperty("initiatingSession").GetString());
            Assert.False(outcome.TryGetProperty("initiatingSessionId", out _));
            Assert.DoesNotContain("agent-session", bridge.Host.Changes.Find(changeId)!.ToResult().ToJsonString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.False(outcome.GetProperty("ok").GetBoolean());
            Assert.False(outcome.TryGetProperty("manifest", out _));
        }
        var record = bridge.Host.Changes.Find(changeId)!;
        Assert.Contains(record.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.Contains(record.Stages, step => step.Stage == ChangeStage.Verifying);
        Assert.Equal(mode != "ok", record.Stages.Any(step => step.Stage == ChangeStage.NeedsRecovery));
        Assert.False(record.UndoAvailable);
        var duplicate = await RequestAsync(service, submission, Ct);
        Assert.Equal(outcome.GetRawText(), duplicate.GetProperty("outcome").GetRawText());
        if (mode == "ok")
        {
            await FakeWorkers.Until(() => bridge.Host.Observations.Snapshot("test").Calls!.Count(
                call => call.JobId == jobId.Value && call.IsWorkerObservation) == 2, TimeSpan.FromSeconds(5), "attributed capture worker spans");
            var calls = bridge.Host.Observations.Snapshot("test").Calls!.Where(call => call.JobId == jobId.Value).ToArray();
            var spans = calls.Where(call => call.IsWorkerObservation).ToArray();
            Assert.Equal(2, spans.Select(span => span.WorkerJobId).Distinct().Count());
            Assert.All(spans, span =>
            {
                Assert.Equal(new MonitorService(registration.Name, "study-001", "agent-session", jobId.Value), span.Service);
                Assert.Equal(changeId, span.ChangeId);
            });
            Assert.All(calls.Where(call => !call.IsWorkerObservation), call => Assert.Null(call.WorkerMs));
        }
    }

    [Theory]
    [InlineData(true, "recovery-only", "ok")]
    [InlineData(false, "recovery-only", "partial")]
    [InlineData(true, "", "needs_recovery")]
    [InlineData(true, "held-modal", "ok")]
    [InlineData(true, "verify-loss", "ok")]
    public async Task Restart_reconciles_capture_without_repeating_act_and_requires_the_verification_boundary(
        bool verifying, string recoveryMode, string expected)
    {
        const string source = @"C:\Work\master.sldasm";
        const string runFolder = @"C:\Work\run";
        var registration = Registration() with { Operations = [ServiceProtocol.CaptureStudy] };
        var submission = new ServiceSubmitMessage("capture-restart", ServiceProtocol.CaptureStudy,
            JsonSerializer.SerializeToElement(new { source, runFolder }), StudyId: "study-001");
        var jobId = JobId.New();
        var changeId = "c_" + jobId.Value[2..];
        var windows = new FakeWindows();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = recoveryMode switch
            {
                "" => [],
                "held-modal" => ["--fake-attached", "4242", "--fake-study-capture", recoveryMode],
                _ => ["--fake-study-capture", recoveryMode],
            },
            Windows = windows,
            IsRunning = (_, _) => true,
            BeforeStart = data =>
            {
                var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                    registration.Name + ":" + registration.OwnerToken)));
                var job = new ClientJobRequest(key, submission.RequestKey, submission.Operation, submission.Input,
                    SlotId.User, null, submission.StudyId, registration.Name);
                Directory.CreateDirectory(data.ClientJobsDir);
                File.WriteAllBytes(Path.Combine(data.ClientJobsDir, jobId.Value + ".json"),
                    JsonSerializer.SerializeToUtf8Bytes(new { id = jobId, request = job, changeId }, JsonSerializerOptions.Web));

                var instance = new InstanceRef(4242, DateTimeOffset.UnixEpoch);
                var owner = new ChangeOwner("service:" + jobId.Value, registration.Name,
                    new ServiceJobAttribution(registration.Name, null, submission.StudyId, jobId.Value), jobId);
                var sha = new string('A', 64);
                var inspection = new StudyCaptureInspection(instance, runFolder, new(1, 2, 3),
                    [
                        new(source, new(new(1, 2, 4), 10, sha), false, 1, sha),
                        new(@"C:\Work\child.sldprt", new(new(1, 2, 5), 10, sha), true, 2, sha),
                        new(@"C:\Work\sibling.sldprt", new(new(1, 2, 6), 10, sha), false, 3, sha),
                    ], sha);
                var approval = new StudyCaptureActRequest(changeId, owner.SessionId, Guid.NewGuid().ToString("N"),
                    "", inspection, jobId, registration.Name, submission.StudyId!);
                approval = approval with { PlanHash = approval.ComputePlanHash() };
                var changes = new ChangeHistory(data.ChangesDir, TimeProvider.System);
                Assert.True(changes.TryAdmit(owner, new ChangeInstance(instance.Pid, instance.Start), submission.Operation,
                    "Interrupted capture", submission.Input, out _, ChangePolicy.Admitted(SafetyMode.Guarded), reservedId: changeId));
                changes.Advance(changeId, ChangeStage.Queued, ChangeStage.Preflight);
                changes.Advance(changeId, ChangeStage.Preflight, ChangeStage.Confirming, approval.ToPayload());
                changes.Advance(changeId, ChangeStage.Confirming, ChangeStage.Backup);
                changes.Advance(changeId, ChangeStage.Backup, ChangeStage.Acting);
                if (verifying)
                    changes.Advance(changeId, ChangeStage.Acting, ChangeStage.Verifying);
            },
        });

        await using var service = await ConnectAsync(bridge, registration);
        var duplicate = await RequestAsync(service, submission, Ct);
        Assert.Equal(jobId.Value, duplicate.GetProperty("id").GetString());
        using var limit = Deadline(Ct);
        if (recoveryMode == "held-modal")
        {
            await FakeWorkers.Until(() => bridge.Log.Lines.Any(line => line.StartsWith("job.dispatched ", StringComparison.Ordinal) &&
                line.Contains(StudyCaptureRecoveryRequest.Tool, StringComparison.Ordinal)), TimeSpan.FromSeconds(5), "the first capture verifier");
            windows.Dialog(4242, "Pending SolidWorks dialog");
            await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().ModalDialog is not null,
                TimeSpan.FromSeconds(5), "the verifier scheduling modal");
            await Task.Delay(TimeSpan.FromSeconds(3), limit.Token);
            var pending = await RequestAsync(service, new ServicePollMessage(jobId), limit.Token);
            Assert.Equal("needs_recovery", pending.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, pending.GetProperty("outcome").ValueKind);
            windows.Close(4242);
        }
        if (recoveryMode.Length == 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(6), limit.Token);
            var pending = await RequestAsync(service, new ServicePollMessage(jobId), limit.Token);
            Assert.Equal("needs_recovery", pending.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, pending.GetProperty("outcome").ValueKind);
            Assert.DoesNotContain(bridge.Log.Lines, line => line.StartsWith("job.queued ", StringComparison.Ordinal));
            return;
        }
        var outcome = await ServiceOutcome(service, jobId, limit.Token);
        Assert.Equal(expected, outcome.GetProperty("outcome").GetString());
        Assert.Equal(verifying, outcome.TryGetProperty("captureSha256", out _));
        var final = bridge.Host.Changes.Find(changeId)!;
        Assert.Contains(final.Stages, step => step.Stage == ChangeStage.NeedsRecovery);
        Assert.False(final.UndoAvailable);
        var recoveryDispatches = bridge.Log.Lines.Where(line => line.StartsWith("job.dispatched ", StringComparison.Ordinal) &&
            line.Contains(StudyCaptureRecoveryRequest.Tool, StringComparison.Ordinal));
        Assert.Equal(recoveryMode is "held-modal" or "verify-loss" ? 2 : 1, recoveryDispatches.Count());
        if (recoveryMode == "recovery-only")
        {
            var worker = bridge.Host.Supervisor.Snapshot();
            Assert.Null(worker.Attached);
            Assert.Contains(StudyCaptureRecoveryRequest.Capability, worker.WriteCapabilities!);
            Assert.DoesNotContain(StudyCaptureActRequest.Capability, worker.WriteCapabilities!);
        }
        Assert.DoesNotContain(bridge.Log.Lines, line => line.StartsWith("job.queued ", StringComparison.Ordinal) &&
            line.Contains(StudyCaptureActRequest.Tool, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Variant_requires_same_owner_study_and_authorized_fingerprint_and_uses_only_the_study_slot(bool authorize)
    {
        using var temp = new TempFolder();
        var presenter = new ServiceExportApproval();
        var setup = new BridgeSetup
        {
            ExistingDataRoot = new DataRoot(temp.Path),
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-revision", "34.1.1", "--fake-study-capture", "ok"],
            StudyWorkerArgs = ["--fake-attached", "5555", "--fake-revision", "34.1.1", "--fake-study-variant", "ok-and-hold"],
            WriteApprovalPresenter = presenter,
        };
        var registration = Registration() with { Operations = [ServiceProtocol.CaptureStudy, ServiceProtocol.RebuildStudyVariant] };
        ServiceSubmitMessage submittedVariant;
        JobId variantId;
        JsonElement outcome;
        StudyVariantRequest? admitted = null;
        await using (var bridge = await BridgeUnderTest.StartAsync(setup))
        {
            await WaitForWriteWorker(bridge);
            await using var service = await ConnectAsync(bridge, registration);
            var capture = new ServiceSubmitMessage("capture-for-variant", ServiceProtocol.CaptureStudy,
                JsonSerializer.SerializeToElement(new
                {
                    source = @"C:\Work\master.sldasm",
                    runFolder = @"C:\Work\run",
                    authorizeVariants = authorize,
                }), StudyId: "study-001");
            var captureSubmitted = await RequestAsync(service, capture, Ct);
            var captureId = JobId.Parse(captureSubmitted.GetProperty("id").GetString()!);
            using var limit = Deadline(Ct);
            var review = await presenter.Shown.Task.WaitAsync(limit.Token);
            Assert.Equal(authorize, review.Purpose.Contains("Allow this client and study", StringComparison.Ordinal));
            presenter.Response.SetResult(true);
            var captured = await ServiceOutcome(service, captureId, limit.Token);
            Assert.True(captured.GetProperty("ok").GetBoolean(), captured.GetRawText());
            Assert.Equal(authorize, captured.GetProperty("authorizeVariants").GetBoolean());

            var input = new StudyVariantInput(captureId, captured.GetProperty("captureSha256").GetString()!, "captured-first.sldprt",
                .04, new("plane", "firewall", StudyAircraftDatum.FirewallBox, [20, 10, 0]), ["base-cap-near"]);
            submittedVariant = new ServiceSubmitMessage("variant", ServiceProtocol.RebuildStudyVariant,
                input.ToPayload(), "agent-session", capture.StudyId);
            var variantSubmitted = await RequestAsync(service, submittedVariant, Ct);
            variantId = JobId.Parse(variantSubmitted.GetProperty("id").GetString()!);
            Assert.Equal("study", variantSubmitted.GetProperty("slot").GetString());
            outcome = await ServiceOutcome(service, variantId, limit.Token);
            Assert.Equal(authorize, outcome.GetProperty("ok").GetBoolean());
            if (authorize)
            {
                var variantChange = outcome.GetProperty("changeId").GetString()!;
                Assert.Equal(captureSubmitted.GetProperty("changeId").GetString(), outcome.GetProperty("captureChangeId").GetString());
                Assert.Null(bridge.Host.Changes.Find(variantChange));
                var recorded = bridge.Host.StudyChanges.Find(variantChange)!;
                Assert.Equal(5555, recorded.Instance.Pid);
                admitted = StudyVariantRequest.Parse(recorded.Approval!.Value);
            }
            else
                Assert.Equal("stale_change", outcome.GetProperty("error").GetProperty("code").GetString());

            foreach (var denied in new[]
            {
                submittedVariant with { RequestKey = "other-study", StudyId = "study-002" },
                submittedVariant with { RequestKey = "wrong-hash", Input = (input with { CaptureSha256 = new string('A', 64) }).ToPayload() },
                submittedVariant with { RequestKey = "wrong-part", Input = (input with { PartLeaf = "child.sldprt" }).ToPayload() },
            })
                await AssertRefused(service, denied);

            await using var foreign = await ConnectAsync(bridge, Registration() with { Operations = [ServiceProtocol.RebuildStudyVariant] });
            await AssertRefused(foreign, submittedVariant with { RequestKey = "foreign-capture" });
            var strangerCancel = await RequestAsync(foreign, new ServiceCancelMessage(variantId), Ct);
            Assert.Equal("not_found", strangerCancel.GetProperty("error").GetProperty("code").GetString());

            var dispatches = bridge.Log.Lines.Count(line => line.StartsWith("job.dispatched ", StringComparison.Ordinal) &&
                line.Contains(StudyVariantRequest.Tool, StringComparison.Ordinal));
            Assert.Equal(authorize ? 1 : 0, dispatches);
            if (authorize)
            {
                var heldSubmit = submittedVariant with
                {
                    RequestKey = "hold-and-cancel",
                    Input = (input with { PartLeaf = "captured-second.sldprt" }).ToPayload(),
                };
                var pending = await RequestAsync(service, heldSubmit, limit.Token);
                var pendingId = JobId.Parse(pending.GetProperty("id").GetString()!);
                await FakeWorkers.Until(() => bridge.Host.StudyChanges.SlotStatus?.Service?.BridgeJobId == pendingId.Value,
                    TimeSpan.FromSeconds(10), "the study-only write to become active");
                await using (var monitor = await MonitorPipeTests.ConnectAsync(bridge))
                using (var reader = new StreamReader(monitor, leaveOpen: true))
                {
                    var state = await MonitorPipeTests.ReadAsync(reader);
                    while (state.State?.Slots[1].Running?.JobId != pendingId.Value)
                        state = await MonitorPipeTests.ReadAsync(reader);
                    var running = Assert.IsType<MonitorActivity>(state.State.Slots[1].Running);
                    Assert.Equal("agent-session", running.SessionId);
                    Assert.Equal(new MonitorService(registration.Name, "study-001", "agent-session", pendingId.Value), running.Service);
                }
                await using var agent = await bridge.ConnectAsync();
                var (status, error) = await agent.CallAsync("sw_status");
                Assert.False(error);
                Assert.Equal(pendingId.Value, status["studyWriteChange"]!["service"]!["jobId"]!.GetValue<string>());
                Assert.Null(status["writeChange"]);
                var blocked = await RequestAsync(foreign, new ServiceCancelMessage(pendingId), limit.Token);
                Assert.Equal("not_found", blocked.GetProperty("error").GetProperty("code").GetString());
                var stopped = await RequestAsync(service, new ServiceCancelMessage(pendingId), limit.Token);
                Assert.True(stopped.GetProperty("ok").GetBoolean());
                var cancelled = await ServiceOutcome(service, pendingId, limit.Token);
                Assert.Equal("verify_incomplete", cancelled.GetProperty("error").GetProperty("code").GetString());
                Assert.Equal("cancelled", cancelled.GetProperty("interruption").GetProperty("error").GetProperty("code").GetString());
            }

            async Task AssertRefused(FramedChannel pipe, ServiceSubmitMessage denied)
            {
                var receipt = await RequestAsync(pipe, denied, limit.Token);
                var id = JobId.Parse(receipt.GetProperty("id").GetString()!);
                var refused = await ServiceOutcome(pipe, id, limit.Token);
                Assert.Equal("stale_change", refused.GetProperty("error").GetProperty("code").GetString());
            }
        }

        var interruptedId = JobId.New();
        var interrupted = admitted is null ? null : admitted with { ServiceJobId = interruptedId };
        await using var restarted = await BridgeUnderTest.StartAsync(setup with
        {
            StudyWorkerArgs = null,
            BeforeStart = data =>
            {
                if (interrupted is not null)
                    SeedInterruptedVariant(data, registration, interrupted);
            },
        });
        await using var serviceAgain = await ConnectAsync(restarted, registration);
        var replay = await RequestAsync(serviceAgain, submittedVariant, Ct);
        Assert.Equal(variantId.Value, replay.GetProperty("id").GetString());
        Assert.Equal(outcome.GetRawText(), replay.GetProperty("outcome").GetRawText());
        if (interrupted is not null)
        {
            using var limit = Deadline(Ct);
            var recovered = await ServiceOutcome(serviceAgain, interruptedId, limit.Token);
            Assert.Equal("verify_incomplete", recovered.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(interrupted.ChangeId, recovered.GetProperty("changeId").GetString());
            Assert.DoesNotContain(restarted.Log.Lines, line => line.StartsWith("job.dispatched ", StringComparison.Ordinal));
        }
        Assert.DoesNotContain(restarted.Log.Lines, line => line.StartsWith("job.dispatched ", StringComparison.Ordinal) &&
            line.Contains(" " + StudyVariantRequest.Tool + " ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("committed", "ok")]
    [InlineData("classified-preflight", "ok")]
    [InlineData("unpublished-preflight", "preflight_failed")]
    [InlineData("answered-preflight", "preflight_failed")]
    [InlineData("delay", "ok")]
    [InlineData("unpublished", "sw_lost")]
    [InlineData("unpublished-live", "partial")]
    [InlineData("unmarked", "partial")]
    public async Task A_lost_variant_reply_reconciles_only_an_exact_committed_publication(string control, string expected)
    {
        using var temp = new TempFolder();
        var data = new DataRoot(Path.Combine(temp.Path, "data"));
        var runPath = Directory.CreateDirectory(Path.Combine(temp.Path, "capture")).FullName;
        var registration = Registration() with { Operations = [ServiceProtocol.RebuildStudyVariant] };
        var captureId = JobId.New();
        var input = SeedAuthorizedCapture(data, registration, captureId, runPath);
        Task? deferred = null;
        var setup = new BridgeSetup
        {
            ExistingDataRoot = data,
            InstallPackage = false,
            IsRunning = (_, _) => control is "unpublished-live" or "answered-preflight",
            StudyWorkerArgs = ["--fake-attached", "5555", "--fake-revision", "34.1.1", "--fake-study-variant",
                control == "answered-preflight" ? "preflight-failed" : "ok"],
            StudyOutcome = (_, result) =>
            {
                if (control == "answered-preflight")
                    return result;
                var history = new ChangeHistory(data.StudyChangesDir, TimeProvider.System);
                var approval = StudyVariantRequest.Parse(history.Active()!.Approval!.Value);
                if (control == "delay")
                    deferred = Task.Run(async () =>
                    {
                        await Task.Delay(200, Ct);
                        StageVariantPublication(data, approval, committed: true);
                    }, Ct);
                else if (control is "committed" or "classified-preflight" or "unmarked")
                    StageVariantPublication(data, approval, committed: control != "unmarked");
                var cause = control is "classified-preflight" or "unpublished-preflight" ? ErrorCode.PreflightFailed : ErrorCode.SwLost;
                return ToolResult.Failure(cause, "The worker failed after dispatch.");
            },
        };

        var request = new ServiceSubmitMessage("lost-variant", ServiceProtocol.RebuildStudyVariant, input.ToPayload(), StudyId: "study-proof");
        JobId id;
        JsonElement outcome;
        await using (var bridge = await BridgeUnderTest.StartAsync(setup))
        {
            await using var service = await ConnectAsync(bridge, registration);
            var receipt = await RequestAsync(service, request, Ct);
            id = JobId.Parse(receipt.GetProperty("id").GetString()!);
            using var limit = Deadline(Ct);
            outcome = await ServiceOutcome(service, id, limit.Token);
            if (deferred is not null)
                await deferred;
            Assert.Equal(expected, outcome.GetProperty("outcome").GetString());
            if (expected == "ok")
            {
                Assert.True(outcome.GetProperty("recovered").GetBoolean());
                Assert.Equal(id.Value, outcome.GetProperty("serviceJobId").GetString());
                Assert.True(File.Exists(outcome.GetProperty("stepPath").GetString()));
                Assert.True(File.Exists(outcome.GetProperty("manifest").GetString()));
            }
            else
            {
                Assert.False(outcome.TryGetProperty("manifest", out _));
                Assert.False(outcome.TryGetProperty("stepPath", out _));
            }
            Assert.Single(bridge.Log.Lines, line => line.StartsWith("job.dispatched ", StringComparison.Ordinal) &&
                line.Contains(" " + StudyVariantRequest.Tool + " ", StringComparison.Ordinal));
        }

        StudyVariantRequest? interrupted = null;
        if (control == "committed")
        {
            var original = new ChangeHistory(data.StudyChangesDir, TimeProvider.System).Find(outcome.GetProperty("changeId").GetString()!)!;
            interrupted = StudyVariantRequest.Parse(original.Approval!.Value) with { ServiceJobId = JobId.New() };
            SeedInterruptedVariant(data, registration, interrupted);
            StageVariantPublication(data, interrupted, committed: true);
        }
        await using var restarted = await BridgeUnderTest.StartAsync(setup with { StudyWorkerArgs = null, StudyOutcome = null });
        await using var restored = await ConnectAsync(restarted, registration);
        var replay = await RequestAsync(restored, request, Ct);
        Assert.Equal(id.Value, replay.GetProperty("id").GetString());
        Assert.Equal(outcome.GetRawText(), replay.GetProperty("outcome").GetRawText());
        if (interrupted is not null)
        {
            using var limit = Deadline(Ct);
            var recovered = await ServiceOutcome(restored, interrupted.ServiceJobId, limit.Token);
            Assert.Equal("ok", recovered.GetProperty("outcome").GetString());
            Assert.True(recovered.GetProperty("recovered").GetBoolean());
            Assert.Equal(interrupted.ChangeId, recovered.GetProperty("changeId").GetString());
        }
        Assert.DoesNotContain(restarted.Log.Lines, line => line.StartsWith("job.dispatched ", StringComparison.Ordinal));
    }

    private static void SeedInterruptedVariant(DataRoot data, ServiceClientRegistration registration, StudyVariantRequest interrupted)
    {
        var id = interrupted.ServiceJobId;
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            registration.Name + ":" + registration.OwnerToken)));
        var request = new ClientJobRequest(key, "interrupted-variant", ServiceProtocol.RebuildStudyVariant,
            interrupted.Input.ToPayload(), SlotId.Study, interrupted.InitiatingSessionId, interrupted.StudyId, interrupted.ClientId);
        File.WriteAllBytes(Path.Combine(data.ClientJobsDir, id.Value + ".json"),
            JsonSerializer.SerializeToUtf8Bytes(new { id, request, interrupted.ChangeId }, JsonSerializerOptions.Web));
        var history = new ChangeHistory(data.StudyChangesDir, TimeProvider.System);
        var owner = new ChangeOwner("service:" + id.Value, interrupted.ClientId,
            new ServiceJobAttribution(interrupted.ClientId, interrupted.InitiatingSessionId, interrupted.StudyId, id.Value), id);
        var instance = new ChangeInstance(interrupted.Instance.Pid, interrupted.Instance.Start);
        Assert.True(history.TryAdmit(owner, instance, ServiceProtocol.RebuildStudyVariant, "Interrupted variant", request.Input,
            out _, ChangePolicy.Admitted(SafetyMode.Guarded), reservedId: interrupted.ChangeId));
        history.Advance(interrupted.ChangeId, ChangeStage.Queued, ChangeStage.Preflight);
        history.Advance(interrupted.ChangeId, ChangeStage.Preflight, ChangeStage.Backup, interrupted.ToPayload());
        history.Advance(interrupted.ChangeId, ChangeStage.Backup, ChangeStage.Acting);
    }

    private static StudyVariantInput SeedAuthorizedCapture(DataRoot data, ServiceClientRegistration registration,
        JobId captureId, string runPath)
    {
        var captureChangeId = "c_" + captureId.Value[2..];
        var manifestPath = Path.Combine(runPath, "capture.json");
        var runIdentity = FileObjectIdentity.ReadDirectory(runPath);
        var parentIdentity = FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(runPath)!);
        const string study = "study-proof";
        const string part = "captured-first.sldprt";
        File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, verified = true, capturePublished = true, originalsPreserved = true,
            authorizeVariants = true, changeId = captureChangeId, serviceJobId = captureId.Value,
            clientId = registration.Name, studyId = study, runFolderIdentity = runIdentity, manifest = manifestPath,
        }));

        using var run = OutputDirectory.Pin(runPath, runIdentity);
        using var receipt = run.OpenForBackup("capture.json");
        var identity = receipt.State.Identity;
        var target = Path.Combine(Path.GetDirectoryName(runPath)!, "source.sldasm");
        var proof = new string('A', 64);
        var instance = new InstanceRef(4242, DateTimeOffset.UnixEpoch);
        var plan = new StudyCaptureInspection(instance, runPath, WriteId(parentIdentity),
            [
                new(target, new(new(1, 2, 4), 10, proof), false, 1, proof),
                new(@"C:\Work\user-original.sldprt", new(new(1, 2, 5), 10, proof), true, 2, proof),
                new(@"C:\Work\user-sibling.sldprt", new(new(1, 2, 6), 10, proof), false, 3, proof),
            ], proof);
        var captureOwner = new ChangeOwner("service:" + captureId.Value, registration.Name,
            new ServiceJobAttribution(registration.Name, null, study, captureId.Value), captureId);
        var approval = new StudyCaptureActRequest(captureChangeId, captureOwner.SessionId, Guid.NewGuid().ToString("N"),
            "", plan, captureId, registration.Name, study, AuthorizeVariants: true);
        approval = approval with { PlanHash = approval.ComputePlanHash() };
        var origin = JsonSerializer.SerializeToElement(new { source = target, runFolder = runPath, authorizeVariants = true });
        var ownerKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(registration.Name + ":" + registration.OwnerToken)));
        var job = new ClientJobRequest(ownerKey, "capture-proof", ServiceProtocol.CaptureStudy, origin, SlotId.User, null, study, registration.Name);
        Directory.CreateDirectory(data.ClientJobsDir);
        File.WriteAllBytes(Path.Combine(data.ClientJobsDir, captureId.Value + ".json"),
            JsonSerializer.SerializeToUtf8Bytes(new { id = captureId, request = job, changeId = captureChangeId }, JsonSerializerOptions.Web));

        var history = new ChangeHistory(data.ChangesDir, TimeProvider.System);
        Assert.True(history.TryAdmit(captureOwner, new ChangeInstance(instance.Pid, instance.Start), ServiceProtocol.CaptureStudy,
            "Verified capture", origin, out _, ChangePolicy.Admitted(SafetyMode.Guarded), reservedId: captureChangeId));
        history.Advance(captureChangeId, ChangeStage.Queued, ChangeStage.Preflight);
        history.Advance(captureChangeId, ChangeStage.Preflight, ChangeStage.Confirming, approval.ToPayload());
        history.Advance(captureChangeId, ChangeStage.Confirming, ChangeStage.Backup);
        history.Advance(captureChangeId, ChangeStage.Backup, ChangeStage.Acting);
        history.Advance(captureChangeId, ChangeStage.Acting, ChangeStage.Verifying);
        history.Finish(captureChangeId, ChangeStage.Verifying, "ok", undoAvailable: false,
            ToolResult.Success("Published capture.",
                ("captureSha256", receipt.State.Sha256), ("manifest", manifestPath),
                ("manifestIdentity", JsonSerializer.SerializeToNode(identity, JsonSerializerOptions.Web)),
                ("runFolderIdentity", JsonSerializer.SerializeToNode(runIdentity, JsonSerializerOptions.Web)),
                ("capturedPartLeaves", new JsonArray(part, "captured-second.sldprt"))));
        return new(captureId, receipt.State.Sha256, part, .04,
            new("plane", "firewall", StudyAircraftDatum.FirewallBox, [20, 10, 0]), ["base-cap-near"]);
    }

    private static void StageVariantPublication(DataRoot data, StudyVariantRequest request, bool committed)
    {
        var runFolder = Path.GetDirectoryName(request.CaptureManifest)!;
        using var run = OutputDirectory.Pin(runFolder, FileObjectIdentity.ReadDirectory(runFolder));
        StudyVariantPublicationProof.Authority authority;
        using (var stage = run.CreateChild("private-test-variant"))
        {
            File.WriteAllText(Path.Combine(stage.Path, StudyVariantPublicationProof.StepName), "synthetic verified STEP for receipt test");
            using var step = stage.OpenForBackup(StudyVariantPublicationProof.StepName);
            var hash = new string('B', 64);
            var companion = new StudyGeometryManifest(1, request.ServiceJobId, request.ChangeId, request.ClientId, request.StudyId,
                request.InitiatingSessionId, request.Input.CaptureJobId, request.CaptureChangeId, request.Input.CaptureSha256,
                request.CaptureManifestIdentity, request.RunFolderIdentity, request.Instance, "34.1.1", request.Input.PartLeaf,
                "D1@Boss-Extrude1", .03, request.Input.DimensionMetres, hash, hash, step.State.Sha256, "mm", request.Input.Datum,
                "+Z forward, +Y up, -X starboard", new([1, 0, 0, 0, 1, 0, 0, 0, 1], [-20, -10, 0]),
                [new("base-cap-near", new([0, 0, -1], 0, 800), "face", "feature", "Boss-Extrude1", "Boss")]);
            File.WriteAllBytes(Path.Combine(stage.Path, StudyVariantPublicationProof.ManifestName), companion.ToJson());
            using var manifest = stage.OpenForBackup(StudyVariantPublicationProof.ManifestName);
            authority = new(request.ComputeHash(), stage.Identity, step.State, manifest.State,
                new(1, 2, 3, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1)));
        }
        var directory = Directory.CreateDirectory(Path.Combine(data.StudyBackupsDir, request.ChangeId)).FullName;
        using var journal = OutputDirectory.Pin(directory, FileObjectIdentity.ReadDirectory(directory));
        var pending = Path.Combine(directory, StudyVariantPublicationProof.PendingName);
        File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(authority));
        run.PublishChild("private-test-variant", authority.Directory, StudyVariantPublicationProof.FinalName(request));
        if (committed)
            _ = StudyVariantPublicationProof.Commit(request, run, journal, authority, static () => { });
    }

    private static WriteFileIdentity WriteId(FileObjectIdentity id) => new(id.Volume, id.Low, id.High);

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
                Assert.Equal(jobId.Value, receipt.GetProperty("queueReceipt").GetProperty("jobId").GetString());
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
            Assert.Equal(AgentSession.SessionRef(submit.InitiatingSessionId!), attribution["initiatingSession"]!.GetValue<string>());
            Assert.DoesNotContain(submit.InitiatingSessionId!, status.ToJsonString(), StringComparison.Ordinal);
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
            var queueReceipt = outcome.GetProperty("queueReceipt");
            Assert.True(queueReceipt.GetProperty("workerDispatched").GetBoolean());
            Assert.Equal("succeeded", queueReceipt.GetProperty("outcome").GetString());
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
    [InlineData(false, "34.1.1")]
    [InlineData(true, "34.1.1")]
    [InlineData(true, "34.0.0")] // The 2026 SP1.1 service evidence covers every 2026 service pack.
    public async Task An_open_part_export_uses_one_durable_guarded_change_across_reconnects(bool approve, string revision)
    {
        using var temp = new TempFolder();
        var presenter = new ServiceExportApproval();
        var setup = new BridgeSetup
        {
            ExistingDataRoot = new DataRoot(temp.Path),
            InstallPackage = false,
            Instance = FakeWorkers.NewInstance(),
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step", "--fake-open-step-source", "valid", "--fake-step-restore",
                "--fake-revision", revision],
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
            // The tray in Auto: a service client still runs Guarded (SPEC/11 §5.2 item 6).
            Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Auto, confirmAuto: true));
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
            Assert.Equal("guarded", history.Policy!.Mode);
            Assert.Equal("guarded", history.Request.GetProperty("safetyMode").GetString());
            var bound = WriteActRequest.Parse(history.Approval!.Value);
            Assert.Equal(new ServiceOpenStepProvenance(job, revision), bound.Plan.ServiceOpenStep);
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
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step", "--fake-open-step-source", "closed", "--fake-step-restore", "--fake-revision", "34.1.1"],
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
    [InlineData("32.5.0")]
    [InlineData("33.3.0")]
    [InlineData("35.0.0")]
    public async Task A_service_export_is_refused_on_a_major_without_service_evidence(string revision)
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
        Assert.Equal("preflight_failed", receipt.GetProperty("outcome").GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(bridge.Log.Lines, row => row.StartsWith("job.queued ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task V2_grants_are_discoverable_only_in_developer_mode_and_authorize_the_first_owner()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { InstallPackage = false });
        await using var agent = await bridge.ConnectAsync(clientName: "Owner client");
        await using var stranger = await bridge.ConnectAsync(clientName: "Other client");
        var registration = DelegatedRegistration();
        await using var service = await ConnectAsync(bridge, registration);
        await using var sameName = await ConnectAsync(bridge, DelegatedRegistration());

        Assert.DoesNotContain(await agent.Mcp.ListToolsAsync(cancellationToken: Ct), tool => tool.Name == ServiceGrants.ToolName);
        var (hidden, _) = await agent.CallAsync(ServiceGrants.ToolName, new { service = registration.Name });
        Assert.Equal("not_found", hidden["error"]!["code"]!.GetValue<string>());
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var notification = stranger.Mcp.RegisterNotificationHandler(
            ModelContextProtocol.Protocol.NotificationMethods.ToolListChangedNotification, (_, _) =>
            {
                changed.TrySetResult();
                return ValueTask.CompletedTask;
            });
        bridge.Host.SetDeveloperExtensions(true);
        using var deadline = Deadline(Ct);
        await changed.Task.WaitAsync(deadline.Token);
        Assert.Contains(await stranger.Mcp.ListToolsAsync(cancellationToken: Ct), tool => tool.Name == ServiceGrants.ToolName);

        var token = await AskAsync(agent, registration.Name);
        var query = new ServiceSubmitMessage("first", ServiceProtocol.RunQuery,
            JsonSerializer.SerializeToElement(new { code = "sleep:2000" }), InitiatingSessionId: "ignored", Grant: token);
        var admitted = await RequestAsync(service, query, Ct);
        Assert.Equal("Owner client", admitted.GetProperty("sessionClient").GetString());
        Assert.StartsWith("s-", admitted.GetProperty("sessionLabel").GetString());
        Assert.Null(admitted.GetProperty("initiatingSessionId").GetString());
        Assert.DoesNotContain(token, admitted.GetRawText(), StringComparison.Ordinal);
        var embedded = await RequestAsync(service, query with
        {
            RequestKey = "embedded-grant",
            Input = JsonSerializer.SerializeToElement(new { code = $"// copied credential {token}" }),
        }, Ct);
        Assert.Contains("only in the submit frame", embedded.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(token, embedded.GetRawText(), StringComparison.Ordinal);
        var id = admitted.GetProperty("id").GetString()!;
        foreach (var (viewer, yours) in new[] { (agent, true), (stranger, false) })
        {
            var queue = (await viewer.CallAsync("sw_status")).Result["queue"]![0]!;
            var running = queue["running"];
            var entry = running?["jobId"]?.GetValue<string>() == id ? running :
                queue["waiting"]!.AsArray().Single(job => job!["jobId"]!.GetValue<string>() == id);
            Assert.Equal(yours, entry!["yours"]!.GetValue<bool>());
            Assert.Equal(registration.Name, entry["service"]!["client"]!.GetValue<string>());
        }

        var wrongOwner = await RequestAsync(sameName, query, Ct);
        Assert.Equal("invalid_argument", wrongOwner.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("another service owner", wrongOwner.GetRawText(), StringComparison.Ordinal);
        var overCeiling = await RequestAsync(service, CreateSubmission(token), Ct);
        Assert.Contains("effect ceiling", overCeiling.GetRawText(), StringComparison.Ordinal);
        var missing = await RequestAsync(service, CreateSubmission(null), Ct);
        Assert.Contains("requires a service grant", missing.GetRawText(), StringComparison.Ordinal);
        var otherService = DelegatedRegistration() with { Name = "OtherService" };
        await using var other = await ConnectAsync(bridge, otherService);
        var wrongService = await RequestAsync(other, query, Ct);
        Assert.Contains("another service", wrongService.GetRawText(), StringComparison.Ordinal);

        var deniedPoll = await stranger.CallAsync("sw_change", new { id, waitSeconds = 0 });
        Assert.Equal("not_owner", deniedPoll.Result["error"]!["code"]!.GetValue<string>());
        var polled = await agent.CallAsync("sw_change", new { id });
        Assert.False(polled.IsError, polled.Result.ToJsonString());
        var retrieved = await RequestAsync(service, query with { Grant = "unknown", InitiatingSessionId = null }, Ct);
        Assert.Equal(id, retrieved.GetProperty("id").GetString());
        Assert.DoesNotContain(Directory.EnumerateFiles(bridge.DataRoot.ClientJobsDir), path =>
            File.ReadAllText(path).Contains(token, StringComparison.Ordinal));
        var observed = bridge.Host.Observations.Snapshot("test").Calls!
            .First(call => call.JobId == id && call.Tool == "sw_query" && !call.IsWorkerObservation);
        Assert.Equal(admitted.GetProperty("sessionLabel").GetString(), observed.SessionLabel);
        Assert.Equal(observed.SessionLabel, observed.Service!.InitiatingSessionId);
        Assert.Equal("Owner client", admitted.GetProperty("sessionClient").GetString());

        var serviceOnly = await RequestAsync(service, query with { RequestKey = "service-only", Grant = null }, Ct);
        var serviceOnlyId = serviceOnly.GetProperty("id").GetString();
        foreach (var client in new[] { agent, stranger })
        {
            var read = await client.CallAsync("sw_change", new { id = serviceOnlyId });
            Assert.Equal("not_found", read.Result["error"]!["code"]!.GetValue<string>());
            var cancel = await client.CallAsync("sw_cancel", new { id = serviceOnlyId });
            Assert.Equal("not_found", cancel.Result["error"]!["code"]!.GetValue<string>());
        }

        bridge.Host.SetDeveloperExtensions(false);
        Assert.DoesNotContain(await agent.Mcp.ListToolsAsync(cancellationToken: Ct), tool => tool.Name == ServiceGrants.ToolName);
        var revoked = await RequestAsync(service, query with { RequestKey = "after-disable" }, Ct);
        Assert.Contains("grant was revoked", revoked.GetRawText(), StringComparison.Ordinal);
        bridge.Host.SetDeveloperExtensions(true);
        revoked = await RequestAsync(service, query with { RequestKey = "after-reenable" }, Ct);
        Assert.Contains("grant was revoked", revoked.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task V2_replays_a_request_after_restart_with_either_the_original_or_a_fresh_grant()
    {
        using var folder = new TempFolder();
        var setup = new BridgeSetup { InstallPackage = false, ExistingDataRoot = new DataRoot(folder.Path) };
        var registration = DelegatedRegistration();
        var session = Guid.NewGuid().ToString();
        string id;
        ServiceSubmitMessage query;
        await using (var first = await BridgeUnderTest.StartAsync(setup))
        {
            first.Host.SetDeveloperExtensions(true);
            await using var agent = await first.ConnectAsync(session);
            await using var service = await ConnectAsync(first, registration);
            query = new ServiceSubmitMessage("replay", ServiceProtocol.RunQuery,
                JsonSerializer.SerializeToElement(new { code = "OpenDocuments()" }), Grant: await AskAsync(agent, registration.Name));
            var submitted = await RequestAsync(service, query, Ct);
            id = submitted.GetProperty("id").GetString()!;
        }
        await using var restart = await BridgeUnderTest.StartAsync(setup);
        await using var resumed = await restart.ConnectAsync(session, resumed: true);
        await using var reconnected = await ConnectAsync(restart, registration);
        Assert.True(restart.Host.Grants.DeveloperEnabled);
        var fresh = await AskAsync(resumed, registration.Name);
        Assert.NotEqual(query.Grant, fresh);
        foreach (var token in new[] { query.Grant, fresh, null })
        {
            var replay = await RequestAsync(reconnected, query with { Grant = token }, Ct);
            Assert.Equal(id, replay.GetProperty("id").GetString());
        }
        var unknown = await RequestAsync(reconnected, query with { RequestKey = "new" }, Ct);
        Assert.Contains("Grants do not outlive the bridge", unknown.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(restart.Log.Lines, line => line.StartsWith("job.queued ", StringComparison.Ordinal));
        foreach (var path in Directory.EnumerateFiles(folder.Path, "*.json*", SearchOption.AllDirectories))
        {
            // The running bridge still writes its status atomically: a temporary file can be open for writing, or renamed away,
            // between the listing and the read (a sharing violation failed this test once). Sharing Delete keeps the read from
            // blocking the bridge's rename.
            string contents;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                contents = reader.ReadToEnd();
            }
            catch (FileNotFoundException) { continue; }
            // AtomicFile writes its temporary file without sharing; the final file it is renamed to carries the same bytes.
            catch (IOException) when (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) { continue; }
            Assert.DoesNotContain(query.Grant!, contents, StringComparison.Ordinal);
            Assert.DoesNotContain(fresh, contents, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_service_write_arriving_after_its_owner_expires_never_enters_preflight()
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4321", "--fake-agent-write", "live-ok"],
            WriteApprovalPresenter = presenter,
            SessionGrace = TimeSpan.FromMilliseconds(100),
        });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { Attached.Pid: 4321, State: BridgeState.Ready },
            TimeSpan.FromSeconds(10), "the delegated creation fixture");
        var hello = FakeShim.Hello();
        var registry = bridge.Host.Sessions;
        using var lease = registry.Open(hello, () => { });
        var job = JobId.New();
        var change = "c_" + job.Value[2..];
        var owner = new AgentSession(hello.SessionId, CallerInfo.Windows, hello.Client)
        {
            Lifetime = lease.Lifetime,
            ServiceDispatch = new(job, change, "Fixture", hello.SessionId, CallerInfo.Windows, _ => { }),
        };

        lease.Dispose();
        await FakeWorkers.Until(() => !registry.Snapshot().Any(session => session.SessionId == hello.SessionId),
            TimeSpan.FromSeconds(5), "the delegated write owner's grace period");
        var arguments = new AgentWriteArguments("/* create part */", "Test late admission", "edits-open-document", [],
            null, new(), "part", "restore", "agent-managed", 1);
        var admission = new WriteAdmission(bridge.Host.Changes, bridge.Host.UserSlot, bridge.Log, TimeProvider.System,
            bridge.DataRoot.BackupsDir, presenter, (_, _) => true);
        var result = await admission.RunAgentAsync(owner, arguments, null,
            JsonSerializer.SerializeToElement(new { }), TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(ErrorCode.Cancelled, result.Error);
        Assert.Null(bridge.Host.Changes.Find(change));
        Assert.False(presenter.Shown.Task.IsCompleted);
    }

    [Fact]
    public async Task V2_creation_uses_the_same_durable_write_gate_and_keeps_the_session_owner()
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4321", "--fake-agent-write", "live-ok"],
            WriteApprovalPresenter = presenter,
        });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().Attached is not null,
            TimeSpan.FromSeconds(10), "the write fixture worker attachment");
        bridge.Host.SetDeveloperExtensions(true);
        var ownerId = Guid.NewGuid().ToString();
        await using var agent = await bridge.ConnectAsync(ownerId, clientName: "Create owner");
        await using var other = await bridge.ConnectAsync(clientName: "Foreign session");
        var registration = DelegatedRegistration();
        await using var service = await ConnectAsync(bridge, registration);
        var (mint, _) = await agent.CallAsync(ServiceGrants.ToolName, new { service = registration.Name, effects = "edits-open-document" });
        var token = mint["grant"]!.GetValue<string>();
        var request = CreateSubmission(token);
        foreach (var (capability, declaration, reason) in new (string, Action<JsonObject>, string)[]
        {
            ("preferences", input => input["params"] = new JsonObject
            {
                ["preferences"] = new JsonArray(AgentWriteRequest.InputDimensionToggle),
            }, "lacks journaled preferences"),
            ("batch", input => input["batch"] = true, "lacks journaled batch support"),
        })
        {
            var input = JsonNode.Parse(request.Input.GetRawText())!.AsObject();
            declaration(input);
            var refused = await RequestAsync(service, request with
            {
                RequestKey = $"create-with-{capability}",
                Input = JsonSerializer.SerializeToElement(input),
            }, Ct);
            using var refusalDeadline = Deadline(Ct);
            var refusedId = JobId.Parse(refused.GetProperty("id").GetString()!);
            var outcome = await ServiceOutcome(service, refusedId, refusalDeadline.Token);
            Assert.Equal("preflight_failed", outcome.GetProperty("error").GetProperty("code").GetString());
            Assert.Contains(reason, outcome.GetRawText(), StringComparison.Ordinal);
            Assert.False(outcome.GetProperty("actDispatched").GetBoolean());
        }

        var submitted = await RequestAsync(service, request, Ct);
        var change = submitted.GetProperty("changeId").GetString()!;
        var id = submitted.GetProperty("id").GetString()!;
        using var completion = Deadline(Ct);
        await ServiceOutcome(service, JobId.Parse(id), completion.Token);
        var created = await agent.CallAsync("sw_change", new { id = change });
        Assert.False(created.IsError, created.Result.ToJsonString());
        Assert.Equal("success", created.Result["outcome"]!.GetValue<string>());
        Assert.DoesNotContain(ownerId, created.Result.ToJsonString(), StringComparison.Ordinal);
        Assert.False(presenter.Shown.Task.IsCompleted);
        Assert.Equal(ownerId, bridge.Host.Changes.Find(change)!.Owner.SessionId);
        var denied = await other.CallAsync("sw_cancel", new { id = change });
        Assert.Equal("not_owner", denied.Result["error"]!["code"]!.GetValue<string>());

        var replay = await RequestAsync(service, request with { Grant = "unknown" }, Ct);
        Assert.Equal(id, replay.GetProperty("id").GetString());
        Assert.Equal(change, replay.GetProperty("changeId").GetString());
        Assert.Equal("success", replay.GetProperty("outcome").GetProperty("outcome").GetString());
        Assert.DoesNotContain(token, File.ReadAllText(Path.Combine(bridge.DataRoot.ChangesDir, change + ".json")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public async Task V2_legacy_snippet_STEP_uses_the_normal_closed_source_route(bool? approve)
    {
        var presenter = new ServiceExportApproval();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step", "--fake-step-restore", "--fake-revision", "32.5.0"],
            WriteApprovalPresenter = presenter,
            SessionGrace = TimeSpan.FromMilliseconds(100),
        });
        await WaitForWriteWorker(bridge);
        bridge.Host.SetDeveloperExtensions(true);
        await using var agent = await bridge.ConnectAsync();
        var registration = DelegatedRegistration();
        await using var service = await ConnectAsync(bridge, registration);
        var (mint, _) = await agent.CallAsync(ServiceGrants.ToolName, new { service = registration.Name, effects = "writes-new-files" });
        string[] targets = [@"C:\Work\sample.sldprt"];
        var submission = new ServiceSubmitMessage("legacy-step", ServiceProtocol.RunSnippet,
            JsonSerializer.SerializeToElement(new
            {
                code = ClosedStepPlan.SupportedCode,
                purpose = "Test the regular legacy STEP profile on a closed source.",
                effects = "writes-new-files",
                targets,
                outputFolder = @"C:\Work\export",
                @params = new { fileName = "sample.step" },
            }), Grant: mint["grant"]!.GetValue<string>());
        var receipt = await RequestAsync(service, submission, Ct);
        var id = JobId.Parse(receipt.GetProperty("id").GetString()!);
        using var completion = Deadline(Ct);
        var review = await presenter.Shown.Task.WaitAsync(completion.Token);
        Assert.Equal(@"C:\Work\export\sample.step", review.Destination);
        if (approve is null)
            await agent.DisposeAsync();
        else
            presenter.Response.TrySetResult(approve.Value);
        var outcome = await ServiceOutcome(service, id, completion.Token);
        var change = bridge.Host.Changes.Find(receipt.GetProperty("changeId").GetString()!)!;
        Assert.False(change.Approval!.Value.GetProperty("plan").TryGetProperty("serviceOpenStep", out var provenance) &&
            provenance.ValueKind != JsonValueKind.Null);
        if (approve is null)
        {
            Assert.Equal("cancelled", outcome.GetProperty("error").GetProperty("code").GetString());
            Assert.False(presenter.Response.Task.IsCompleted);
            return;
        }
        if (!approve.Value)
        {
            Assert.Equal("not_confirmed", outcome.GetProperty("error").GetProperty("code").GetString());
            return;
        }
        Assert.True(outcome.GetProperty("ok").GetBoolean(), outcome.GetRawText());
        var windowsPath = outcome.GetProperty("backupDir").GetString()!;
        Assert.True(Path.IsPathFullyQualified(windowsPath));
        var (asWsl, isError) = await agent.CallAsync("sw_change", new { id = change.Id });
        Assert.False(isError, asWsl.ToJsonString());
        var wslPath = PathTranslator.ToCaller(windowsPath, new CallerInfo(CallerPlatform.Wsl, "Ubuntu", "/mnt"));
        Assert.Equal(wslPath, asWsl["backupDir"]!.GetValue<string>());
    }

    [Fact]
    public async Task V2_windows_service_and_wsl_owner_render_the_same_result_spill_in_their_own_style()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-large-service-read"],
        });
        bridge.Host.SetDeveloperExtensions(true);
        await using var wsl = await bridge.ConnectAsync(clientName: "WSL result owner");
        var registration = DelegatedRegistration();
        await using var service = await ConnectAsync(bridge, registration);
        var submit = new ServiceSubmitMessage("wsl-spill", ServiceProtocol.RunQuery,
            JsonSerializer.SerializeToElement(new { code = "OpenDocuments()" }), Grant: await AskAsync(wsl, registration.Name));
        var receipt = await RequestAsync(service, submit, Ct);
        var id = receipt.GetProperty("id").GetString()!;
        using var completion = Deadline(Ct);
        var outcome = await ServiceOutcome(service, JobId.Parse(id), completion.Token);
        var windowsPath = outcome.GetProperty("fullResultPath").GetString()!;
        Assert.True(Path.IsPathFullyQualified(windowsPath));
        var (asWsl, isError) = await wsl.CallAsync("sw_change", new { id });
        Assert.False(isError, asWsl.ToJsonString());
        var expected = PathTranslator.ToCaller(windowsPath, new CallerInfo(CallerPlatform.Wsl, "Ubuntu", "/mnt"));
        Assert.Equal(expected, asWsl["fullResultPath"]!.GetValue<string>());
    }

    [Fact]
    public void V2_injected_grants_bind_the_exact_connection_and_are_revocable()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var grants = new ServiceGrants(time);
        var agent = new AgentSession("private-owner-id", CallerInfo.Windows, "test");
        var connection = Guid.NewGuid();
        var token = grants.Inject(agent, "extension", "writes-new-files", time.GetUtcNow().AddMinutes(1), connection);
        var other = grants.Authorize(token, "extension", "owner", Guid.NewGuid(), "read-only");
        Assert.Contains("another service connection", other.Error!.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(agent.SessionId, other.Error.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(agent.SessionId, grants.Authorize(token, "extension", "owner", connection, "read-only").Session?.SessionId);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Contains("expired", grants.Authorize(token, "extension", "owner", connection, "read-only").Error!.ToJsonString(), StringComparison.Ordinal);
        var revoked = grants.Inject(agent, "extension", "read-only", time.GetUtcNow().AddMinutes(1), connection);
        grants.RevokeSession(agent.SessionId);
        Assert.Contains("revoked", grants.Authorize(revoked, "extension", "owner", connection, "read-only").Error!.ToJsonString(), StringComparison.Ordinal);
    }

    private static ServiceSubmitMessage CreateSubmission(string? token) =>
        new("create", ServiceProtocol.RunSnippet, JsonSerializer.SerializeToElement(new
        {
            code = "ctx.SetResult(true);",
            purpose = "Create a disposable part.",
            effects = "edits-open-document",
            writeContract = "agent-v1",
            recoveryPolicy = "agent-managed",
            newDocument = "part",
        }), Grant: token);

    private static async Task<string> AskAsync(BridgeUnderTest.Client agent, string service)
    {
        var (grant, isError) = await agent.CallAsync(ServiceGrants.ToolName, new { service });
        Assert.False(isError, grant.ToJsonString());
        return grant["grant"]!.GetValue<string>();
    }

    private static ServiceClientRegistration DelegatedRegistration() => Registration() with
    {
        Versions = [ServiceProtocol.Version, ServiceProtocol.DelegatedVersion],
        Operations = [ServiceProtocol.RunQuery, ServiceProtocol.RunSnippet, ServiceProtocol.DescribeDocument, ServiceProtocol.CleanupChange],
    };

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
            var version = registration.Versions.Contains(ServiceProtocol.DelegatedVersion) ? ServiceProtocol.DelegatedVersion : ServiceProtocol.Version;
            Assert.Equal(version, agreement.Version);
            Assert.Equal(registration.Operations.Where(operation => operation is Operation or ServiceProtocol.ExportOpenPartStep or
                ServiceProtocol.CaptureStudy or ServiceProtocol.RebuildStudyVariant || (version == ServiceProtocol.DelegatedVersion &&
                operation is ServiceProtocol.RunQuery or ServiceProtocol.RunSnippet or ServiceProtocol.DescribeDocument or
                    ServiceProtocol.CleanupChange)).Order(StringComparer.Ordinal),
                agreement.Operations.Order(StringComparer.Ordinal));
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
