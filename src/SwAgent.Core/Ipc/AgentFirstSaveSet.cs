using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Exact source and destination for a first save within an approved owned document set.</summary>
/// <remarks>
/// RecoveryLevel (SPEC/11 §6.5, #22): <c>unverified-copy</c> for a part whose geometry the checkpoint comparison cannot verify,
/// decided in preflight by the content probe once the backup rule is waived. Such a part has no content evidence: it saves from an
/// unverified copy, and its copy and saved file are compared by body count and solid only. Null for every other member.
/// </remarks>
public sealed record AgentFirstSaveSetTarget(string Target, string Destination, AgentDocumentState Document,
    string ArtifactRef, string OriginatingChangeId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentFirstSaveSetPartEvidence? PartEvidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RecoveryLevel = null);

/// <summary>Deterministic preflight evidence. Full content is retained only until the change ends.</summary>
public sealed record AgentFirstSaveSetPartEvidence(string ContentSha256, int BodyCount);

/// <summary>Ordered first-save bindings and the approved output baseline.</summary>
public sealed record AgentFirstSaveSetScope(string OutputFolder, WriteFileIdentity OutputIdentity,
    WriteOutputEntry[] OutputTree, AgentFirstSaveSetTarget[] Targets,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CaptureMilliseconds = null)
{
    /// <summary>Private worker payload field that binds temporary content to a durable change.</summary>
    public const string PreflightChangeField = "saveSetChangeId";

    /// <summary>Private subdirectory containing transient save-set content, keyed by change ID.</summary>
    public const string PreflightFolderName = "save-set-preflight";

    /// <summary>Full preflight part content within the change directory.</summary>
    public const string PreflightContentName = "part-content.json";

    /// <summary>Get the private directory for a change with a validated identifier.</summary>
    public static string PreflightDirectory(string dataRoot, string changeId)
    {
        if (!WriteActRequest.IsChangeId(changeId))
            throw new ArgumentException("The save-set preflight has no valid change identifier.", nameof(changeId));
        return Path.Combine(dataRoot, PreflightFolderName, changeId);
    }

    /// <summary>Temporal coverage of the output inventory and any native lock entry.</summary>
    public const string OutputObservation = "The output root is watched between native saves. " +
        "Unrelated transient entries at the root may go undetected during the reservation and native save through post-save file and lock admission. " +
        "Sibling files and descendant directories remain under continuous observation. A newly observed hidden lock is checked " +
        "by type, identity and link count. Its creator and contents are undetermined.";

    /// <summary>Identify set-style requests before routing single-part saves and exports.</summary>
    public static bool IsRequested(string effect, JsonObject parameters) =>
        effect == "writes-new-files" &&
        (parameters.ContainsKey("fileNames") && !StepExportBatch.IsRequested(effect, parameters) ||
         parameters["fileName"] is JsonValue value && value.TryGetValue<string>(out var leaf) && ClosedStepPlan.IsAssemblyLeaf(leaf));

    /// <summary>Read one distinct native filename leaf per submitted target.</summary>
    public static string[] FileNames(AgentWriteRequest request)
    {
        var parameters = request.Params;
        string[] names;
        if (parameters.TryGetPropertyValue("fileNames", out var declaration))
        {
            if (parameters.ContainsKey("fileName") || declaration is not JsonArray array ||
                array.Any(item => item is not JsonValue value || !value.TryGetValue<string>(out _)))
                throw new ArgumentException("Declare the native leaves as a single string array in params.fileNames.");
            names = [.. array.Select(item => item!.GetValue<string>())];
        }
        else if (parameters["fileName"] is JsonValue value && value.TryGetValue<string>(out var leaf))
            names = [leaf];
        else
            throw new ArgumentException("Declare an explicit native leaf for every target.");
        if (names.Length == 0 || names.Length != request.Targets.Length ||
            names.Any(name => !ClosedStepPlan.IsPartLeaf(name) && !ClosedStepPlan.IsAssemblyLeaf(name)) ||
            names.Count(ClosedStepPlan.IsAssemblyLeaf) > 1 ||
            names.Distinct(PathIdentity.Comparer).Count() != names.Length ||
            names.Select(Path.GetFileNameWithoutExtension).Distinct(PathIdentity.Comparer).Count() != names.Length ||
            names.Any(name => name.Length > 253 || name.StartsWith("~$", StringComparison.Ordinal)))
            throw new ArgumentException("Supply distinct native part leaves, with at most one assembly leaf, in target order. Native leaves must leave room for the two-character lock prefix.");
        if (parameters.TryGetPropertyValue("overwrite", out var overwrite) &&
            (overwrite is not JsonValue flag || !flag.TryGetValue<bool>(out _)))
            throw new ArgumentException("params.overwrite must be a boolean.");
        return names;
    }

    /// <summary>Encode the immutable output and ownership bindings into the approval.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.AgentFirstSaveSetScope)!;

    /// <summary>Check the worker evidence against the original declaration before rendering the approval.</summary>
    public static AgentFirstSaveSetScope Read(AgentWritePlan plan, bool requirePartEvidence = false)
    {
        var request = plan.Request;
        var scope = plan.Evidence["saveSet"]?.Deserialize(IpcJsonContext.Default.AgentFirstSaveSetScope)
            ?? throw new ArgumentException("The first-save set has no output and ownership evidence.");
        var names = FileNames(request);
        if (scope.Targets is null || scope.Targets.Length != names.Length || scope.OutputTree is null ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || string.IsNullOrWhiteSpace(scope.OutputFolder) ||
            !Path.IsPathFullyQualified(scope.OutputFolder) || !ClosedStepPlan.IsIdentity(scope.OutputIdentity))
            throw new ArgumentException("The first-save set evidence is incomplete.");
        WriteOutputTree.Validate(scope.OutputTree, scope.OutputIdentity);
        var assemblyCount = 0;
        for (var index = 0; index < names.Length; index++)
        {
            var target = scope.Targets[index];
            var name = names[index];
            var previous = scope.Existing(target);
            var isAssembly = ClosedStepPlan.IsAssemblyLeaf(name);
            if (target.Target != request.Targets[index] ||
                !PathIdentity.Comparer.Equals(Path.Combine(scope.OutputFolder, name), target.Destination) ||
                target.Document is not { Visible: true, Path.Length: 0 } document ||
                document.Type != (isAssembly ? 2 : 1) ||
                (target.PartEvidence is { } part
                    ? isAssembly || part.BodyCount is < 0 or > 1 || part.ContentSha256 is not { Length: 64 } ||
                        !part.ContentSha256.All(char.IsAsciiHexDigitLower) || target.RecoveryLevel is not null
                    : requirePartEvidence && !isAssembly && target.RecoveryLevel is null) ||
                target.RecoveryLevel is not (null or Safety.RecoveryLevels.UnverifiedCopy) ||
                target.RecoveryLevel is not null && isAssembly ||
                !document.DocumentRef.StartsWith("document:", StringComparison.Ordinal) ||
                document.Configuration is not { Length: > 0 } ||
                string.IsNullOrWhiteSpace(target.ArtifactRef) || !WriteActRequest.IsChangeId(target.OriginatingChangeId) ||
                scope.OutputTree.Any(entry => PathIdentity.Comparer.Equals(entry.RelativePath, "~$" + name)) ||
                previous is not null && (previous.IsDirectory || previous.Sha256 is null || request.Params["overwrite"]?.GetValue<bool>() != true))
                throw new ArgumentException("A first-save destination or source does not match the declared scope.");
            if (isAssembly)
                assemblyCount++;
        }
        if (scope.Targets.Any(target => target.RecoveryLevel is not null) != (plan.RecoveryLevel == Safety.RecoveryLevels.UnverifiedCopy))
            throw new ArgumentException("The first-save set's recovery level does not match its members.");
        if (assemblyCount > 1 ||
            scope.Targets.Select(target => target.Document.DocumentRef).Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new ArgumentException("The first-save set must have distinct sources and at most one assembly.");
        return scope;
    }

    /// <summary>Approved original inventory entry, if the destination is occupied.</summary>
    public WriteOutputEntry? Existing(AgentFirstSaveSetTarget target) => OutputTree.SingleOrDefault(entry =>
        PathIdentity.Comparer.Equals(entry.RelativePath, Path.GetFileName(target.Destination)));

    /// <summary>Native execution order is parts in request order, followed by the optional assembly.</summary>
    public IEnumerable<AgentFirstSaveSetTarget> SaveOrder() => Targets.OrderBy(target => target.Document.Type);
}
