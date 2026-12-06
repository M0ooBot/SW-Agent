using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

public sealed class ServiceWriteRestartTests
{
    private const string Source = @"C:\Work\sample.SLDPRT";
    private const string Output = @"C:\Work\export";
    private const string Leaf = "sample.step";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("intent", "bridge_restarted")]
    [InlineData("confirming", "cancelled")]
    [InlineData("acting", "restored")]
    public async Task Startup_reconciles_the_last_committed_records_without_resubmitting_the_export(string boundary, string terminal)
    {
        var jobId = JobId.New();
        var changeId = "c_" + jobId.Value[2..];
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var registration = new ServiceClientRegistration("Sim", secret, [1], [ServiceProtocol.ExportOpenPartStep]);
        var input = JsonSerializer.SerializeToElement(new { source = Source, outputFolder = Output, fileName = Leaf });
        var submit = new ServiceSubmitMessage("retry-key", ServiceProtocol.ExportOpenPartStep, input, "agent-session", "study-1");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-step-recover", "restored", "--fake-open-step-source", "valid"],
            BeforeStart = data =>
            {
                // Simulate a process exit after the selected atomic write, without a graceful shutdown rewriting the records.
                var ownerKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(registration.Name + ":" + secret)));
                var request = new ClientJobRequest(ownerKey, submit.RequestKey, submit.Operation, input, SlotId.User,
                    submit.InitiatingSessionId, submit.StudyId, registration.Name);
                Directory.CreateDirectory(data.ClientJobsDir);
                File.WriteAllBytes(Path.Combine(data.ClientJobsDir, jobId.Value + ".json"),
                    JsonSerializer.SerializeToUtf8Bytes(new { id = jobId, request, changeId }, JsonSerializerOptions.Web));

                if (boundary != "intent")
                    SeedChange(data, changeId, new ChangeOwner("service:" + jobId.Value, registration.Name,
                        new ServiceJobAttribution(registration.Name, submit.InitiatingSessionId, submit.StudyId, jobId.Value), jobId),
                        acting: boundary == "acting", open: true);
            },
        });
        var pipe = await FakeShim.ConnectAsync(bridge.PipeName, Ct);
        await using var channel = new FramedChannel(pipe, maxFrameBytes: ServiceProtocol.MaxFrameBytes);
        await HelloLine.WriteAsync(pipe, new AgentHello(ClientRole.App, HelloLine.ProtocolVersion, "1", Guid.NewGuid().ToString(),
            CallerPlatform.Windows, Service: registration), Ct);
        Assert.True((await HelloLine.ReadReplyAsync(pipe, Ct)).Ok);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var reply = await Exchange(submit);
        Assert.Equal(jobId.Value, reply.GetProperty("id").GetString());
        while (reply.GetProperty("state").GetString() != "done")
        {
            await Task.Delay(50, limit.Token);
            reply = await Exchange(new ServicePollMessage(jobId));
        }

        var outcome = reply.GetProperty("outcome");
        if (boundary == "intent")
        {
            Assert.Equal(terminal, outcome.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(JsonValueKind.Null, reply.GetProperty("changeId").ValueKind);
            Assert.Null(bridge.Host.Changes.Find(changeId));
        }
        else
        {
            Assert.Equal(terminal, outcome.GetProperty("outcome").GetString());
            Assert.Equal(changeId, reply.GetProperty("changeId").GetString());
            var record = bridge.Host.Changes.Find(changeId)!;
            Assert.Equal(ChangeStage.Done, record.Stage);
            Assert.Equal(boundary == "acting", record.Stages.Any(step => step.Stage == ChangeStage.RestorePending));
        }
        var replay = await Exchange(submit);
        Assert.Equal(reply.GetRawText(), replay.GetRawText());
        Assert.DoesNotContain(bridge.Log.Lines, line =>
            line.StartsWith("job.queued ", StringComparison.Ordinal) &&
            (line.Contains(" " + WritePreflightRequest.Tool + " ", StringComparison.Ordinal) ||
                line.Contains(" " + WriteActRequest.Tool + " ", StringComparison.Ordinal)));

        async Task<JsonElement> Exchange(IpcMessage message)
        {
            await channel.SendAsync(message, limit.Token);
            return Assert.IsType<ServiceReplyMessage>(await channel.ReceiveAsync(limit.Token)).Result;
        }
    }

    [Fact]
    public async Task Startup_still_cancels_an_agent_change_waiting_for_confirmation()
    {
        var changeId = "c_" + JobId.New().Value[2..];
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            BeforeStart = data => SeedChange(data, changeId, new ChangeOwner("agent-session", "original agent"),
                acting: false, open: false),
        });
        await using var client = await bridge.ConnectAsync();
        var (report, isError) = await client.CallAsync("sw_change", new { id = changeId });
        Assert.True(isError, report.ToJsonString());
        Assert.Equal("cancelled", report["error"]!["code"]!.GetValue<string>());
        var record = bridge.Host.Changes.Find(changeId)!;
        Assert.Null(record.Owner.Service);
        Assert.DoesNotContain(record.Stages, step => step.Stage is ChangeStage.Backup or ChangeStage.Acting);
    }

    private static void SeedChange(DataRoot data, string changeId, ChangeOwner owner, bool acting, bool open)
    {
        var changes = new ChangeHistory(data.ChangesDir, TimeProvider.System);
        var instance = new InstanceRef(4242, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero));
        Assert.True(changes.TryAdmit(owner, new ChangeInstance(instance.Pid, instance.Start), SnippetRequest.Tool,
            "Interrupted export", JsonElement.Parse("{}"), out _, ChangePolicy.Admitted(SafetyMode.Guarded), reservedId: changeId));
        var plan = new ClosedStepPlan(instance, ClosedStepPlan.SupportedCode, Source,
            new WriteFileState(new WriteFileIdentity(1, 2, 3), 1, new string('a', 64)),
            Output, new WriteFileIdentity(1, 4, 5), Leaf, null, "Default",
            OutputTree: open ? [] : null, LiveSourceToken: open ? new string('c', 64) : null);
        var approval = new WriteActRequest(changeId, owner.SessionId, Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        changes.Advance(changeId, ChangeStage.Queued, ChangeStage.Preflight);
        changes.Advance(changeId, ChangeStage.Preflight, ChangeStage.Confirming, approval.ToPayload());
        if (acting)
        {
            changes.Advance(changeId, ChangeStage.Confirming, ChangeStage.Backup);
            changes.Advance(changeId, ChangeStage.Backup, ChangeStage.Acting);
        }
    }
}
