#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Emulates a user's native equation edit on the exact bevel left open by Release input.</summary>
internal static class ReleasedBevelFixture
{
    internal const string EditAction = "editReleasedBevelFixture";
    internal const string ObserveAction = "observeReleasedBevelFixture";
    private const string ToothEquation = "\"No. of Teeth\"";
    private const string PatternEquation = "\"Count@Teeth\"";

    internal static JsonObject Run(AttachedInstance attached, DataRoot data, string? workerGeneration,
        JsonElement payload, CancellationToken cancel)
    {
        var args = new Payload(payload, AgentAcceptanceFixture.Job);
        var action = args.RequiredString("action");
        var edit = action == EditAction;
        var change = args.RequiredString("cleanupChangeId");
        var origin = args.RequiredString("originChangeId");
        var reference = args.RequiredString("artifactRef");
        var target = args.RequiredString("documentRef");
        var revision = args.RequiredString("revision");
        var jobText = args.RequiredString("actJobId");
        var digest = args.RequiredString("sha256");
        args.RejectUnknown();
        var pin = new InstanceRef(attached.Pid, attached.Started);
        if (action is not (EditAction or ObserveAction) || !OwnedStopAcceptance.IsPinned(data, pin) || workerGeneration is null ||
            data.Instance is not { Length: 23 } instance || !instance[11..].All(char.IsAsciiHexDigit) ||
            Path.GetFileName(data.Root) != $"{DataRoot.FolderName}-{instance}" || revision != attached.Revision ||
            attached.App is not ISldWorks app || !ChangeId(change) || !ChangeId(origin) || change == origin ||
            !AgentCleanupRequest.ValidArtifactRefs([reference]) || !JobId.TryParse(jobText, out var actJob) ||
            digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new ArgumentException("The edit requires the exact pinned private owned-stop run and cleanup identities.");

        var timing = CleanupTimingJournal.Read(data.ResultsDir, actJob, out var closed);
        var ownership = CleanupTimingJournal.ReadOwnershipInventory(data.ResultsDir, actJob);
        var interruption = (timing?["cleanupInterruptedArtifacts"] as JsonArray) is [JsonObject row] ? row : null;
        if (timing?["complete"]?.GetValue<bool>() != true || closed.Length != 0 ||
            timing["mutatingOwnedDocuments"] is not null ||
            interruption?["reason"]?.GetValue<string>() != "input-released" ||
            interruption["disposition"]?.GetValue<string>() != "not-closed" ||
            interruption["stage"]?.GetValue<string>() != "beforeClose.closeArtifact" ||
            interruption["artifactRef"]?.GetValue<string>() != reference ||
            interruption["documentRef"]?.GetValue<string>() != target ||
            interruption["checkpoint"]?.Deserialize<CleanupBudgetCheckpoint>(JsonSerializerOptions.Web) is not { } backup ||
            backup.ArtifactRef != reference || backup.Sha256 != digest ||
            !backup.CheckpointId.StartsWith("checkpoint-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(backup.CheckpointId.AsSpan(11), "N", out _) ||
            ownership is null || ownership.WorkerGeneration != workerGeneration ||
            ownership.Artifacts is not [var artifact] || artifact.ArtifactRef != reference ||
            artifact.ChangeId != origin || artifact.Document.DocumentRef != target)
            throw new IOException("The completed worker journal does not prove the exact still-owned released bevel and checkpoint.");

        var cleanupPath = Path.Combine(data.BackupsDir, change);
        using var cleanupFolder = OutputDirectory.Pin(cleanupPath, FileObjectIdentity.ReadDirectory(cleanupPath));
        using var cleanupPin = cleanupFolder.OpenForBackup("cleanup.json", 1024 * 1024);
        var cleanup = JsonNode.Parse(File.ReadAllText(Path.Combine(cleanupPath, "cleanup.json")));
        const string manifestLeaf = "checkpoint.json";
        var checkpointPath = Path.Combine(cleanupPath, backup.CheckpointId);
        var copyLeaf = backup.CheckpointId + ".sldprt";
        using var checkpointFolder = OutputDirectory.Pin(checkpointPath, FileObjectIdentity.ReadDirectory(checkpointPath));
        using var manifestPin = checkpointFolder.OpenForBackup(manifestLeaf, 1024 * 1024);
        using var copy = checkpointFolder.OpenForBackup(copyLeaf);
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(checkpointPath, manifestLeaf))) as JsonObject;
        if (cleanup?["changeId"]?.GetValue<string>() != change ||
            cleanup["plan"]?.Deserialize<AgentCleanupPlan>(JsonSerializerOptions.Web) is not { } plan ||
            plan.Instance != pin || plan.Request.PriorChangeId != origin || plan.Request.ArtifactRefs is not [var planned] ||
            planned != reference || !plan.OrderedArtifacts().SequenceEqual([artifact]) ||
            cleanup["checkpoints"] is not JsonArray { Count: 1 } checkpoints ||
            !JsonNode.DeepEquals(cleanup["checkpoint"], checkpoints[0]) ||
            manifest?["artifactRef"]?.GetValue<string>() != reference || !manifest.Remove("artifactRef") ||
            !JsonNode.DeepEquals(manifest, checkpoints[0]) ||
            manifest.Deserialize<AgentDocumentCheckpoint>(JsonSerializerOptions.Web) is not { } checkpoint ||
            checkpoint.Document != artifact.Document || checkpoint.SourceDisk is not null ||
            checkpoint.CheckpointId != backup.CheckpointId || checkpoint.CopyPath != backup.CopyPath ||
            checkpoint.CopyPath != Path.Combine(checkpointPath, copyLeaf) ||
            backup.ManifestPath != Path.Combine(checkpointPath, manifestLeaf) ||
            checkpoint.Sha256 != digest || copy.State.Sha256 != digest)
            throw new IOException("The private cleanup plan, checkpoint identity, manifests or native copy digest do not agree.");

        if (InteractivePrecheck.FindBusy(app, attached.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot edit the released bevel right now: {busy}");
        if (AgentDocuments.Inventory(app) is not [var before] ||
            before != artifact.Document with { Stamp = before.Stamp } ||
            before is not { Path.Length: 0, Visible: true, Dirty: true })
            throw new IOException("The exact released dirty untitled bevel must be the sole open document.");
        if (edit)
        {
            var unchanged = AgentDocuments.InspectCleanup(app, new(pin, origin, [reference]), null, null, cancel);
            if (unchanged.Artifact != artifact)
                throw new IOException("The ordinary owned cleanup proof no longer identifies the released bevel.");
            AgentDocuments.ValidateCheckpoint(app, checkpoint, ownedArtifact: true, cancel);
        }
        using var live = AgentDocuments.Resolve(app, target);
        if (live.Model is not PartDoc part || AgentDocuments.BodyCount(part) != 1)
            throw new IOException("The released bevel must have one native body.");
        AgentDocuments.RequireCheckpointPart(live.Model, live.State);

        var equations = live.Model.GetEquationMgr() ??
            throw new IOException("SolidWorks did not expose the released bevel equation manager.");
        try
        {
            var tooth = FindEquation(equations, ToothEquation);
            var pattern = FindEquation(equations, PatternEquation);
            var beforeText = equations.get_Equation(tooth);
            var expected = edit ? 35 : 20;
            var count = ReadPatternCount(live.Model);
            if (!equations.get_GlobalVariable(tooth) || Compact(beforeText) != FormattableString.Invariant($"{ToothEquation}={expected}") ||
                Compact(equations.get_Equation(pattern)) != PatternEquation + "=" + ToothEquation ||
                equations.get_Value(tooth) != expected || count != expected)
                throw new IOException($"The released model does not have the expected {expected}-tooth bevel drive.");
            if (!edit)
            {
                if (AgentDocuments.Inventory(app) is not [var observed] || observed != before ||
                    copy.ReadCurrentState() != copy.State)
                    throw new IOException("The edited bevel or checkpoint changed during the observation.");
                return JsonSerializer.SerializeToNode(new
                {
                    artifactRef = reference,
                    checkpointSha256 = digest,
                    document = observed,
                    equation = beforeText,
                    patternCount = count,
                    healthy = true,
                }, JsonSerializerOptions.Web)!.AsObject();
            }
            cancel.ThrowIfCancellationRequested();
            if (AgentDocuments.Inventory(app) is not [var immediate] || immediate != before)
                throw new IOException("The released bevel changed immediately before the fixture edit.");

            // Restore the pinned fixture's original qualified tooth count through the native Equation Manager.
            const string requested = ToothEquation + "= 20";
            equations.set_Equation(tooth, requested);
            if (!live.Model.ForceRebuild3(false))
                throw new IOException("The native variable was edited, but SolidWorks could not rebuild. The bevel was retained.");
            var afterText = equations.get_Equation(tooth);
            var toothValue = equations.get_Value(tooth);
            var patternCount = ReadPatternCount(live.Model);
            var after = AgentDocuments.Observe(app, live.Model);
            AgentDocuments.RequireCheckpointPart(live.Model, after);
            if (Compact(afterText) != Compact(requested) || toothValue != 20 || patternCount != 20 ||
                after != before with { Stamp = after.Stamp } || AgentDocuments.Inventory(app) is not [var only] ||
                only != after || AgentDocuments.BodyCount(part) != 1 || copy.ReadCurrentState() != copy.State)
                throw new IOException("The edited equation, pattern, document health or preserved native copy did not verify. The bevel was retained.");
            return JsonSerializer.SerializeToNode(new
            {
                cleanupChangeId = change,
                artifactRef = reference,
                checkpointSha256 = digest,
                before,
                after,
                equationBefore = beforeText,
                equationAfter = afterText,
                patternBefore = 35,
                patternAfter = patternCount,
                healthy = true,
            }, JsonSerializerOptions.Web)!.AsObject();
        }
        finally { ComObjects.Release(equations); }
    }

    private static bool ChangeId(string text) =>
        text.StartsWith("c_", StringComparison.Ordinal) && JobId.TryParse("j_" + text[2..], out _);

    private static int FindEquation(EquationMgr equations, string lhs)
    {
        var matches = Enumerable.Range(0, equations.GetCount())
            .Where(index => equations.get_Equation(index).Split('=', 2)[0].Trim() == lhs).ToArray();
        return matches is [var index] ? index : throw new IOException($"The bevel does not have exactly one equation for {lhs}.");
    }

    internal static double ReadPatternCount(ModelDoc2 model)
    {
        var parameter = model.Parameter("Count@Teeth");
        try
        {
            if (parameter is Dimension dimension &&
                dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is double[] { Length: 1 } values)
                return values[0];
            throw new IOException("The bevel pattern dimension did not provide an unambiguous count.");
        }
        finally { ComObjects.Release(parameter); }
    }

    private static string Compact(string equation) =>
        string.Join("=", equation.Split('=', 2).Select(side => side.Trim()));
}
#endif