using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Jobs;

internal sealed partial class WriteAdmission
{
    private PreparedWrite PrepareFirstSaveSet(RunningWrite running, AgentWritePlan plan, JsonElement payload, Guid nonce, string hash)
    {
        var scope = AgentFirstSaveSetScope.Read(plan);
        if (plan.Request.OutputFolder is not { } output || !Path.IsPathFullyQualified(output) ||
            plan.Request.OwnerSessionId != running.Session.SessionId)
            throw new ArgumentException("The first-save set lacks an output folder or a bound submitting owner.");
        var paths = new List<WriteApprovalPath>();
        var destinations = scope.Targets.Select(target => target.Destination).ToHashSet(PathIdentity.Comparer);
        foreach (var target in scope.Targets)
        {
            if (changes.Find(target.OriginatingChangeId) is not { Stage: ChangeStage.Done } origin ||
                origin.Owner.SessionId != running.Session.SessionId ||
                origin.Instance != new ChangeInstance(running.Instance.Pid, running.Instance.Start) ||
                !origin.Stages.Any(step => step.Stage == ChangeStage.Acting))
                throw new ArgumentException($"The originating change for '{target.Document.Title}' does not belong to this session and attachment.");
            var original = scope.Existing(target);
            paths.Add(new(original is null ? $"First save of {target.Document.Title}" : $"Back up and replace for {target.Document.Title}",
                target.Destination, original?.Sha256));
        }
        foreach (var entry in scope.OutputTree)
        {
            var path = Path.Combine(scope.OutputFolder, entry.RelativePath);
            if (!destinations.Contains(path))
                paths.Add(new(entry.IsDirectory ? "Record existing directory" : "Back up existing sibling", path, entry.Sha256));
        }

        var display = Approval(running, plan.Request.Effect,
            $"{plan.Request.Purpose} Each source will have a checked copy for manual recovery. Parts are saved before the assembly.",
            "Save", scope.Targets[0].Destination, plan.Request.ExtensionBinding is null ? plan.Request.Code : null,
            paths, scope.OutputFolder, hash) with
        {
            FirstSaveDocumentCount = scope.Targets.Length,
            UntitledDocumentKind = scope.Targets is [{ Document.Type: 2 }] ? "assembly" : null,
        };
        if (running.Agent?.Extension is { } extension)
            display = display.ForExtension(extension, running.Session);
        return new(AgentWriteActRequest.Tool, payload, nonce, hash, display);
    }

    private ToolResult FinishFirstSaveSet(RunningWrite running, ChangeStage stage, ToolResult result, AgentWritePlan plan, JsonObject receipt)
    {
        var progress = FirstSaveSetProgress(running.Id, plan, plan.ComputeHash(), stage is ChangeStage.Acting or ChangeStage.Verifying);
        if (result.Ok && (receipt["truncated"] is not null || ReceiptText(receipt, "route") != plan.Route ||
                receipt["verification"] is not JsonObject checks || !Flag(checks, "bystandersPreserved") ||
                !Flag(checks, "savedPathsAndLiveRemapsVerified") ||
                !JsonNode.DeepEquals(receipt["files"], progress) ||
                progress.Any(node => node is not JsonObject row || ReceiptText(row, "status") != "saved" || !Flag(row, "verified"))))
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The complete first-save set did not match its saved file and live remap evidence.")
                .WithField("observation", receipt);
        var body = result.ToJson();
        body["files"] = progress;
        if (stage is ChangeStage.Acting or ChangeStage.Verifying)
            body["outputObservation"] = AgentFirstSaveSetScope.OutputObservation;
        return FinishScopedAct(running, stage, ToolResult.FromPersisted(body, result.Error));
    }

    private JsonArray FirstSaveSetProgress(string id, AgentWritePlan plan, string hash, bool dispatched)
    {
        var scope = AgentFirstSaveSetScope.Read(plan);
        var root = Path.Combine(backupsDirectory, id);
        var intent = dispatched ? ReadEvidence(Path.Combine(root, "agent-first-save-set.json")) : null;
        var accepted = intent is not null && ReceiptText(intent, "changeId") == id && ReceiptText(intent, "planHash") == hash &&
            intent["files"] is JsonArray saved && saved.Count == scope.Targets.Length ? saved : null;
        var order = scope.SaveOrder().Select((target, index) => (target.Destination, Index: index + 1))
            .ToDictionary(item => item.Destination, item => item.Index, PathIdentity.Comparer);
        return new JsonArray([.. scope.Targets.Select((target, index) =>
        {
            var state = target.Document;
            if (accepted?[index] is JsonObject entry &&
                PathIdentity.Comparer.Equals(ReceiptText(entry, "destination"), target.Destination) &&
                ReceiptText(entry, "previousDocumentRef") == state.DocumentRef)
            {
                if (ReceiptText(entry, "status") is "not-saved" or "unverified")
                    return entry.DeepClone();
                var home = Path.Combine(root, order[target.Destination].ToString(CultureInfo.InvariantCulture));
                var copy = ReceiptText(entry, "checkpointCopy");
                var verifyingCopy = ReceiptText(entry, "savedVerificationCopy");
                var prior = ReceiptText(entry, "previousDestinationBackup");
                var original = scope.Existing(target);
                var correctExtension = Path.GetExtension(target.Destination);
                if (ReceiptText(entry, "status") == "saved" &&
                    ParseEvidence<AgentDocumentState>(entry["document"]) is { Dirty: false, Visible: true } current &&
                    current.DocumentRef == state.DocumentRef && current.Configuration == state.Configuration && current.Type == state.Type &&
                    PathIdentity.Comparer.Equals(current.Path, target.Destination) &&
                    ParseEvidence<WriteFileState>(entry["nativeFile"]) is { Length: > 0 } file && IsSha256(file.Sha256) &&
                    ReceiptText(entry, "nativeSha256") == file.Sha256 && copy is { Length: > 0 } &&
                    PathIdentity.Comparer.Equals(Path.GetExtension(copy), correctExtension) &&
                    WritePreflightPathContains(home, copy) &&
                    (original is null ? prior is null : PathIdentity.Comparer.Equals(Path.GetDirectoryName(prior), home)) &&
                    (!Flag(entry, "verified") || PathIdentity.Comparer.Equals(Path.GetDirectoryName(verifyingCopy), home) &&
                        PathIdentity.Comparer.Equals(Path.GetExtension(verifyingCopy), correctExtension)))
                    return entry.DeepClone();
            }
            return new JsonObject
            {
                ["destination"] = target.Destination,
                ["previousDocumentRef"] = state.DocumentRef,
                ["status"] = dispatched ? "unverified" : "not-saved",
            };
        })]);
    }

    private static bool WritePreflightPathContains(string parent, string path) =>
        Path.IsPathFullyQualified(path) && Path.GetFullPath(path).StartsWith(parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
}
