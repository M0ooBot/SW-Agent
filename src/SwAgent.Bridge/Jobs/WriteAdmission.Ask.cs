using System.Globalization;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Jobs;

/// <summary>
/// Ask mode for changes (SPEC/11 §8): the override review of a change whose plan carries waivers, or of an unrestricted snippet,
/// shown once per change, with the write review in the same window when the change also needs today's confirmation. A session
/// allowance answers it without a window; a decline is final for the change and releases its request key (§5.3).
/// </summary>
internal sealed partial class WriteAdmission
{
    /// <summary>The next step after a review the user's move to a stricter mode withdrew.</summary>
    internal const string WithdrawnNextStep =
        "The user switched SW-Agent to a stricter safety mode while this change waited for their answer, so nothing ran. Do not " +
        "resubmit it to get past the new mode: report the ruleId to the user and ask what they want.";

    // Asks the user about the change's waivers, or lets a session allowance answer. Returns the result that ends the change, or the
    // stage it waits at and how its approval was settled.
    private async Task<(ToolResult? Ended, ChangeStage Stage, string? Consent)> ReviewOverridesAsync(RunningWrite running, PreparedWrite prepared,
        ModeWaiver[] asked, RevisionDisclosure? qualification)
    {
        var waivers = asked.Select(item => item.Waiver).ToArray();
        var rules = waivers.Select(waiver => waiver.RuleId).Distinct(StringComparer.Ordinal).ToArray();
        var expected = ChangeStage.Preflight;
        var operation = OperationName(running);
        if (Reviews is { } reviews && reviews.Covering(running.Session.SessionId, rules) is { } covering)
        {
            // SPEC/11 §8.3: the session's allowance answers for these rules. Today's confirmation is not a waiver and still asks.
            log.Event("write.allowanceUsed", $"{running.Id}: {string.Join(",", rules)} allowed by {string.Join(",", covering.Select(item => item.Id))}");
            if (prepared.Display is not { } display)
            {
                if (!reviews.IsCurrent(running.AdmittedTightenings))
                    return (Withdrawn(), expected, null);
                changes.RecordWaivers(running.Id, expected, [.. asked.Select(item => item.Record(ChangeWaiver.DecisionAllowance))]);
                return (null, expected, ChangePolicy.ConsentAllowance);
            }
            if (presenter is null)
                return (DiscardsUnsaved(running)
                    ? SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed,
                        "This change would discard unsaved changes, which always needs the user's answer in the SW-Agent tray, and no tray is available to ask."),
                        SafetyRules.FloorAskDiscardUnsaved)
                    : ToolResult.Failure(ErrorCode.PreflightFailed, "The required tray approval is unavailable."), expected, null);
            lock (_gate)
            {
                if (running.Cancellation.IsCancellationRequested)
                    return (Cancelled(), expected, null);
                changes.Advance(running.Id, expected, ChangeStage.Confirming, prepared.Payload, qualification: qualification);
            }
            display = ForReview(running, prepared, display, qualification) with
            {
                Purpose = display.Purpose + " Checks this agent session may skip (session allowance): " +
                    string.Join(" ", rules.Select(rule => SafetyRules.Find(rule)?.Summary ?? rule)),
            };
            // The confirmation closes when the user moves to a stricter mode, as the review would; and the allowance must still be in
            // force once the user confirmed (a mode change revokes it), before its waivers are recorded.
            using (var withdrawal = reviews.Watch(running.AdmittedTightenings))
            {
                if (withdrawal is null)
                    return (Withdrawn(), ChangeStage.Confirming, null);
                if (await RequestApprovalAsync(running, display, withdrawal, Withdrawn).ConfigureAwait(false) is { } dismissed)
                    return (dismissed, ChangeStage.Confirming, null);
            }
            if (!reviews.IsCurrent(running.AdmittedTightenings) || reviews.Covering(running.Session.SessionId, rules) is null)
                return (Withdrawn(), ChangeStage.Confirming, null);
            changes.RecordWaivers(running.Id, ChangeStage.Confirming, [.. asked.Select(item => item.Record(ChangeWaiver.DecisionAllowance))]);
            return (null, ChangeStage.Confirming, ChangePolicy.ConsentUser);
        }
        if (Reviews is not { CanAsk: true } gate)
            return (Unanswered(ErrorCode.PreflightFailed,
                $"This {operation} needs the user's answer in the SW-Agent tray (the safety mode is Ask), and no tray is available to ask."),
                expected, null);
        lock (_gate)
        {
            if (running.Cancellation.IsCancellationRequested)
                return (Cancelled(), expected, null);
            changes.Advance(running.Id, expected, ChangeStage.Confirming, prepared.Payload, qualification: qualification);
        }
        var review = Review(running, prepared, asked, qualification);
        var (outcome, _) = await gate.AskAsync(review, running.Session, running.AdmittedTightenings, running.Cancellation.Token).ConfigureAwait(false);
        switch (outcome)
        {
            case OverrideOutcome.AllowedOnce or OverrideOutcome.AllowedForSession:
                changes.RecordWaivers(running.Id, ChangeStage.Confirming, [.. asked.Select(item => item.Record(ChangeWaiver.DecisionAsked))]);
                return (null, ChangeStage.Confirming, ChangePolicy.ConsentUser);
            case OverrideOutcome.Cancelled:
                return (Cancelled(), ChangeStage.Confirming, null);
            case OverrideOutcome.Declined:
                return (Unanswered(ErrorCode.NotConfirmed, $"The {operation}{SafetyRefusals.DeclinedEnding}").WithField("declined", JsonValue.Create(true)!),
                    ChangeStage.Confirming, null);
            case OverrideOutcome.Expired:
                return (Unanswered(ErrorCode.NotConfirmed, $"The {operation}{ExpiredEnding}", "The user did not answer the SW-Agent review within " +
                    "10 minutes, so nothing ran. Ask the user whether they still want it, then submit it again; the same requestKey asks again.")
                    .WithField("expired", JsonValue.Create(true)!), ChangeStage.Confirming, null);
            case OverrideOutcome.Withdrawn:
                return (Withdrawn(), ChangeStage.Confirming, null);
            default:
                return (Unanswered(ErrorCode.NotConfirmed, $"The {operation}{NotShownEnding}"), ChangeStage.Confirming, null);
        }

        ToolResult Withdrawn() => Unanswered(ErrorCode.NotConfirmed, $"The {operation}{SafetyRefusals.WithdrawnEnding}", WithdrawnNextStep)
            .WithField("withdrawn", JsonValue.Create(true)!);

        // Not confirmed, with the first waiver's rule and every waiver listed (SPEC/11 §8.2 item 4).
        ToolResult Unanswered(ErrorCode code, string message, string? nextStep = null) =>
            SafetyRefusals.WithRule(ToolResult.Failure(code, message), waivers[0].RuleId, nextStep)
                .WithField(SafetyRefusals.WaiversField, SafetyRefusals.ToJson(waivers));
    }

    // A change the override review ended before backup: not_confirmed when the user declined, it expired or was withdrawn.
    private ToolResult FinishUnreviewed(RunningWrite running, ChangeStage stage, ToolResult ended) =>
        running.Agent is not null && ended.Error == ErrorCode.NotConfirmed
            ? FinishScopedAct(running, stage, ended, outcome: "not_confirmed")
            : Finish(running, stage, ended);

    // The write review as the tray shows it: the revision notice, and in Debug the binding a test driver must match.
    private static WriteApproval ForReview(RunningWrite running, PreparedWrite prepared, WriteApproval display, RevisionDisclosure? qualification)
    {
        if (qualification is not null)
        {
            var title = running.AgentPlan?.Route == AgentWritePlan.Export ||
                running.Export is { NativeEdit: null, NeutralSource: null } ? "export route" : "route";
            // Evidence counts per major version, so the notice names the verified release years.
            var verified = string.Join(" and ", qualification.VerifiedOn.Select(StepRevisionQualification.Year).OfType<int>()
                .Distinct().Select(year => year.ToString(CultureInfo.InvariantCulture)));
            var release = qualification.Release ?? qualification.Revision;
            display = display with { QualificationNotice = $"This {title} has been verified on SolidWorks {verified}. You are on {release}." };
        }
#if DEBUG
        display = display with
        {
            TestBinding = (prepared.Nonce, running.Instance),
            TestCreatedDocument = running.CreatedPart is { Kind: { } type, PriorChangeId: { } prior } createdScope
                ? new(type, prior, createdScope.PriorLease?.ToString("D") ?? createdScope.PriorManifestHash!) : display.TestCreatedDocument,
        };
#else
        _ = prepared;
#endif
        return display;
    }

    // SPEC/11 §8.1: who asks and why, what it touches, each waiver, the recovery and verification, the code, and the write review.
    private static OverrideReview Review(RunningWrite running, PreparedWrite prepared, ModeWaiver[] asked, RevisionDisclosure? qualification)
    {
        var originating = running.Session.Caller;
        var caller = originating.Kind == CallerPlatform.Wsl ? $"WSL · {originating.Distro}" : "Windows";
        var owner = $"{running.Session.DisplayClient} · session {Mcp.AgentSession.SessionRef(running.Session.SessionId)}";
        var write = prepared.Display is { } display ? ForReview(running, prepared, display, qualification) : null;
        List<string> targets = [];
        string purpose, recovery, verification;
        string? code;
        OverrideReviewKind kind;
        if (running.Unrestricted is { } unrestricted)
        {
            kind = OverrideReviewKind.Unrestricted;
            (purpose, code) = (unrestricted.Purpose, unrestricted.Code);
            targets.AddRange(unrestricted.Targets.Select(target => "Target · " + target));
            if (targets.Count == 0)
                targets.Add("Target · the active document (no targets declared)");
            if (unrestricted.OutputFolder is { } folder)
                targets.Add("Output folder · " + folder);
            recovery = "Best-effort copies: unsaved documents are copied and saved files backed up before it runs. Nothing is restored automatically.";
            verification = "Reduced: SW-Agent reports what the snippet saved, closed, opened or dirtied, but cannot check what it changed inside a document.";
        }
        else if (running.Cleanup is not null)
        {
            // A cleanup (SPEC/11 §6.6) runs no code: it closes the listed documents, each checked against its recorded proof unless
            // a waiver below skips that check. PrepareCleanup always builds its write review, which names every document.
            var cleanupWrite = write ?? throw new InvalidOperationException("A cleanup's override review needs its write review.");
            var plan = running.CleanupPlan ?? throw new InvalidOperationException("A cleanup's override review needs its plan.");
            kind = OverrideReviewKind.Write;
            (purpose, code) = (cleanupWrite.Purpose, null);
            targets.AddRange(cleanupWrite.Paths.Select(path => path.Role + " · " + path.Path));
            recovery = plan.AssemblyEditEvidence is not null ? RecoveryWords("manual-assembly-copy")
                : plan.RecoveryLevel == RecoveryLevels.None ? "None: " + CleanupRecoveryWords(plan.RecoveryLevel)
                : (plan.RecoveryLevel == RecoveryLevels.UnverifiedCopy ? "Unverified copies: " : "Checked copies: ") +
                    CleanupRecoveryWords(plan.RecoveryLevel) + " SW-Agent does not reopen a closed document; the copies are for manual recovery.";
            verification = "Full where SW-Agent recorded proof of a document; each waiver below names a check that is skipped.";
        }
        else
        {
            var request = running.Agent!;
            var plan = running.AgentPlan!;
            kind = OverrideReviewKind.Write;
            (purpose, code) = (request.Purpose, request.Code);
            if (write is not null)
                targets.AddRange(write.Paths.Select(path => path.Role + " · " + path.Path));
            else
            {
                targets.AddRange(request.Targets.Select(target => "Target · " + target));
                if (plan.Destination is { } destination)
                    targets.Add("Write destination · " + destination);
            }
            if (request.OutputFolder is { } folder && !targets.Any(line => line.EndsWith(" · " + folder, StringComparison.OrdinalIgnoreCase)))
                targets.Add("Output folder · " + folder);
            recovery = RecoveryWords(plan.RecoveryGuarantee);
            verification = "Full: SW-Agent verifies the result against the approved plan.";
        }
        return new(running.Id, kind, owner, caller, purpose, [.. targets],
            [.. asked.Select(item => OverrideWaiver.From(item.Waiver, item.CarriedFrom))], recovery, verification, code, write, prepared.PlanHash)
        {
#if DEBUG
            TestBinding = running.Instance,
#endif
        };
    }

    // The recovery a plan's guarantee gives, for the user.
    internal static string RecoveryWords(string? guarantee) => guarantee switch
    {
        "backup-restore" => "Verified backup: the files are backed up first, and sw_undo_change restores them.",
        "manual-checked-copy" => "Checked copy: a verified copy of the document is kept for manual recovery.",
        "manual-assembly-copy" => "Checked assembly copy: a verified copy of the assembly is kept for manual recovery.",
        "retain-artifacts" => "New documents only: they are kept for cleanup with sw_cleanup_change.",
        "none" => "New files only: nothing is undone automatically; the result lists each new file to remove by hand.",
        null or "" => "None.",
        _ => guarantee,
    };
}
