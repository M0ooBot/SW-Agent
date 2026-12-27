using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Jobs;

/// <summary>
/// The bridge's half of the observed read (SPEC/11 §6.1): which verification a read-only snippet runs under the user's mode, the
/// refusal when the mode does not allow it, and the result fields that say it ran observed.
/// </summary>
internal static class ObservedReads
{
    /// <summary>What the bridge decided for one read-only snippet.</summary>
    /// <param name="Verification">What the worker is told: verified (the field is left out), observed, or auto (Auto mode only).</param>
    /// <param name="Refusal">The refusal, when the request cannot run as asked; then nothing is sent.</param>
    /// <param name="Asks">Whether the observed read runs only after the user allows it in the tray (Ask mode, SPEC/11 §6.1 item 7).</param>
    internal sealed record Decision(ReadVerification Verification, ToolResult? Refusal, bool Asks = false);

    /// <summary>
    /// The verification a read-only snippet runs with (SPEC/11 §6.1 item 1). Guarded runs verified only and refuses observed with
    /// <c>mode.observed-read</c>, overridable. Ask treats auto as verified and asks the user before an observed read (§6.1 item 7).
    /// Auto defaults to auto and runs observed when asked.
    /// </summary>
    /// <param name="requested">The request's <c>verification</c>, or null when it has none.</param>
    /// <param name="mode">The mode the read runs under: Guarded for extensions and service clients (SPEC/11 §5.2 item 6).</param>
    /// <param name="workerRunsObserved">Whether the attached worker advertises <see cref="ReadVerifications.ObservedReadCapability"/>.</param>
    /// <returns>The decision.</returns>
    internal static Decision Decide(ReadVerification? requested, SafetyMode mode, bool workerRunsObserved)
    {
        var decision = SafetyPolicy.Decide(SafetyRules.Find(SafetyRules.ModeObservedRead), mode);
        var wanted = requested ?? (decision == SafetyDecision.Warn ? ReadVerification.Auto : ReadVerification.Verified);
        switch (wanted)
        {
            case ReadVerification.Verified:
                return new(ReadVerification.Verified, null);
            case ReadVerification.Auto:
                // Auto falls back to the verified read wherever an observed one cannot run; it never refuses.
                return new(decision == SafetyDecision.Warn && workerRunsObserved ? ReadVerification.Auto : ReadVerification.Verified, null);
        }
        if (decision is not (SafetyDecision.Warn or SafetyDecision.Ask))
        {
            return new(ReadVerification.Verified, SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed,
                "sw_run_snippet: observed reads run only when the user's safety mode allows them. No read was started."),
                SafetyRules.ModeObservedRead));
        }
        if (!workerRunsObserved)
        {
            return new(ReadVerification.Verified, SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed,
                "sw_run_snippet: the attached worker does not run observed reads. Check sw_status.writeCapabilities. No read was started."),
                SafetyRules.PlumbingWorkerCapability));
        }
        return new(ReadVerification.Observed, null, Asks: decision == SafetyDecision.Ask);
    }

    /// <summary>The worker payload for a decision: the request without <c>verification</c>, or with the decided value.</summary>
    /// <param name="payload">The request's arguments.</param>
    /// <param name="verification">The decision.</param>
    /// <returns>The payload.</returns>
    internal static JsonElement Payload(JsonElement payload, ReadVerification verification)
    {
        var body = JsonNode.Parse(payload.GetRawText())!.AsObject();
        body.Remove(ReadVerifications.Field);
        if (verification != ReadVerification.Verified)
            body[ReadVerifications.Field] = verification.ToWire();
        return JsonSerializer.SerializeToElement(body);
    }

    /// <summary>Whether a worker's waivers say the read ran observed.</summary>
    /// <param name="waivers">The result's or the error's waivers.</param>
    /// <returns>True when one is <c>mode.observed-read</c>.</returns>
    internal static bool RanObserved(IReadOnlyList<SafetyWaiver>? waivers) =>
        waivers?.Any(waiver => waiver.RuleId == SafetyRules.ModeObservedRead) == true;

    /// <summary>
    /// A read-only snippet's result with <c>verification</c> (SPEC/11 §6.1 item 5), and for an observed read its <c>waivers</c> and
    /// <c>waived: true</c> (§9 item 2). Each waiver is recorded as the mode's own decision. Only a result that succeeded, of a
    /// job not announced as observed, says <c>verified</c>: a failure says <c>observed</c> when it ran observed, and otherwise has no
    /// field, since nothing was verified.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="waivers">The worker's waivers.</param>
    /// <param name="ranObserved">Whether the worker said the job runs observed, for a failure that carries no waiver.</param>
    /// <returns>The result.</returns>
    internal static ToolResult WithVerification(ToolResult result, IReadOnlyList<SafetyWaiver>? waivers, bool ranObserved)
    {
        if (!RanObserved(waivers))
        {
            // A job announced as observed is never verified, whatever its result carries.
            if (ranObserved)
                return result.WithField(ReadVerifications.Field, JsonValue.Create("observed")!);
            return result.Ok ? result.WithField(ReadVerifications.Field, JsonValue.Create("verified")!) : result;
        }
        var rows = new JsonArray([.. waivers!.Select(waiver => (JsonNode?)JsonSerializer.SerializeToNode(
            ChangeWaiver.From(waiver, RuleDiscovery.Preflight, ChangeWaiver.DecisionAuto), JsonSerializerOptions.Web))]);
        return result.WithField(ReadVerifications.Field, JsonValue.Create("observed")!)
            .WithField("waivers", rows)
            .WithField("waived", JsonValue.Create(true)!);
    }

    /// <summary>The summary of an observed read that returned its value.</summary>
    internal const string ObservedSummary =
        "The snippet finished as an observed read: SW-Agent compared the open documents before and after it instead of verifying it. Check findings for differences.";
}
