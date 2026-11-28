using System.Text.Json;
using SwAgent.Bridge.Jobs;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

/// <summary>Queue receipts name what a refused call waited behind (issue #2).</summary>
public sealed class QueueJobReceiptTests
{
    private static readonly DateTimeOffset When = new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);

    private static readonly QueueHolder Holder = new("job", When, 4200, "j_01HOLDER", "c_01CHANGE", "sw_run_snippet",
        "agent_write_act", "acting", "session-a", "Claude Code", "wsl");

    [Fact]
    public void A_change_names_the_holder_of_its_latest_refused_job()
    {
        QueueJobReceipt[] jobs =
        [
            new("j_01PREFLIGHT", "user", "preflight", 3, 40, 30, true, "succeeded"),
            new("j_01ACT", "user", "act", 5000, null, null, false, "sw_busy", Holder),
        ];

        var receipt = QueueJobReceipt.ForChange("c_01OWN", "user", jobs, "failed");

        Assert.Equal("j_01HOLDER", receipt["blockedBy"]!["jobId"]!.GetValue<string>());
        Assert.Equal(4200, receipt["blockedBy"]!["elapsedMs"]!.GetValue<long>());
        Assert.Equal("c_01CHANGE", receipt["jobs"]![1]!["blockedBy"]!["changeId"]!.GetValue<string>());
        Assert.Null(receipt["jobs"]![0]!["blockedBy"]);
    }

    [Fact]
    public void A_change_whose_latest_job_was_not_refused_has_no_top_level_holder()
    {
        QueueJobReceipt[] jobs =
        [
            new("j_01PREFLIGHT", "user", "preflight", 5000, null, null, false, "sw_busy", Holder),
            new("j_01RETRY", "user", "preflight", 3, 40, 30, true, "succeeded"),
        ];

        var receipt = QueueJobReceipt.ForChange("c_01OWN", "user", jobs, "succeeded");

        Assert.False(receipt.ContainsKey("blockedBy"));
        Assert.NotNull(receipt["jobs"]![0]!["blockedBy"]);
    }

    [Fact]
    public void A_write_slot_refusal_names_its_resource_and_holder()
    {
        var change = new HeldWrite("session-a", "Codex", "c_01HELD", "confirming", When) { Tool = "sw_run_snippet" };

        var receipt = QueueJobReceipt.ForRefusal("user", "write_busy", QueueHolder.ForChange(change, null, When.AddSeconds(90)));

        Assert.Equal("write-slot", receipt["resource"]!.GetValue<string>());
        var holder = receipt["blockedBy"]!;
        Assert.Equal(("change", "c_01HELD", "sw_run_snippet", "confirming", "session-a", "Codex"),
            (holder["kind"]!.GetValue<string>(), holder["changeId"]!.GetValue<string>(), holder["tool"]!.GetValue<string>(),
                holder["stage"]!.GetValue<string>(), holder["sessionId"]!.GetValue<string>(), holder["agent"]!.GetValue<string>()));
        Assert.Equal(90_000, holder["elapsedMs"]!.GetValue<long>());
        Assert.Null(holder["jobId"]);
    }

    [Fact]
    public void A_service_holder_is_named_by_its_service_not_its_internal_session()
    {
        var service = new ServiceJobAttribution("workbench", "session-b", "study-1", "j_01SERVICE");
        var change = new HeldWrite("service:j_01SERVICE", "workbench", "c_01STUDY", "acting", When, service);

        var holder = QueueHolder.ForChange(change, "j_01SERVICE", When).ToJson();

        Assert.Null(holder["sessionId"]);
        Assert.Equal("workbench", holder["service"]!["client"]!.GetValue<string>());
        Assert.Equal("session-b", holder["service"]!["initiatingSessionId"]!.GetValue<string>());
        Assert.Equal("j_01SERVICE", holder["jobId"]!.GetValue<string>());
    }

    [Fact]
    public void A_persisted_receipt_keeps_its_holder()
    {
        var receipt = new QueueJobReceipt("j_01ACT", "user", "act", 5000, null, null, false, "sw_busy",
            Holder with { Service = new("workbench", "session-b", null) });

        var json = JsonSerializer.Serialize(receipt, JsonSerializerOptions.Web);
        var read = JsonSerializer.Deserialize<QueueJobReceipt>(json, JsonSerializerOptions.Web)!;

        Assert.Equal(receipt, read);
    }
}
