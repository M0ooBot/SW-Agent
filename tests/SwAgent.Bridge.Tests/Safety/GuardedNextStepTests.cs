using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>
/// The Guarded next step (SPEC/11 S6) asks the user to switch the tray mode, so it is given only where the tray mode decides the
/// request: never to an extension or a service client, which keep Guarded in every mode (SPEC/11 §5.2 item 6).
/// </summary>
public sealed class GuardedNextStepTests
{
    private const string Rule = SafetyRules.ScopeLiveTargetHidden;

    private static ToolResult Refusal() =>
        SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed, "live-part: The live target must be one visible, writable part."), Rule);

    [Fact]
    public void An_agent_refusal_in_Guarded_gets_the_mode_next_step_and_a_service_refusal_does_not()
    {
        var agent = SafetyRefusals.Annotate(Refusal(), SafetyMode.Guarded).ToJson()["error"]!;
        Assert.Equal(SafetyRefusals.GuardedOverridable, agent["nextStep"]!.GetValue<string>());

        var service = SafetyRefusals.Annotate(Refusal(), SafetyMode.Guarded, tool: null, userModeApplies: false).ToJson()["error"]!;
        Assert.Equal(Rule, service["ruleId"]!.GetValue<string>());
        Assert.Null(service["nextStep"]);

        // Ask and Auto relax the rule instead of refusing it; a refusal read back under them gets no Guarded step either.
        Assert.Null(SafetyRefusals.Annotate(Refusal(), SafetyMode.Auto).ToJson()["error"]!["nextStep"]);
    }

    [Fact]
    public void A_finished_service_change_is_annotated_without_the_mode_next_step()
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        var job = SwAgent.Core.Jobs.JobId.New();
        var service = new ServiceJobAttribution("Extension host", "owner", null, job.Value) { Extension = "echo" };
        Assert.True(history.TryAdmit(new ChangeOwner("service:" + job.Value, "Extension host", service, job),
            new ChangeInstance(4242, DateTimeOffset.UtcNow), "sw_run_snippet", "Extension write", JsonSerializer.SerializeToElement(new { }),
            out var serviceRecord, ChangePolicy.Admitted(SafetyMode.Guarded), "c_" + job.Value[2..]));
        history.Advance(serviceRecord.Id, ChangeStage.Queued, ChangeStage.Preflight);
        var finished = history.Finish(serviceRecord.Id, ChangeStage.Preflight, "failed", undoAvailable: false, Refusal());
        Assert.Null(finished.ToResult().ToJson()["error"]!["nextStep"]);

        Assert.True(history.TryAdmit(new ChangeOwner("S1", "agent"), new ChangeInstance(4242, DateTimeOffset.UtcNow), "sw_run_snippet",
            "Agent write", JsonSerializer.SerializeToElement(new { }), out var agentRecord, ChangePolicy.Admitted(SafetyMode.Guarded)));
        history.Advance(agentRecord.Id, ChangeStage.Queued, ChangeStage.Preflight);
        var agentFinished = history.Finish(agentRecord.Id, ChangeStage.Preflight, "failed", undoAvailable: false, Refusal());
        Assert.Equal(SafetyRefusals.GuardedOverridable, agentFinished.ToResult().ToJson()["error"]!["nextStep"]!.GetValue<string>());
    }
}
