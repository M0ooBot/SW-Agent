using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>
/// The declared scope of an unrestricted snippet (SPEC/11 §7.1): agent C# with full <c>ISldWorks</c> access, run on the worker STA
/// inside the write slot. The targets and output folder are what the hard floor is checked on at admission (§7.4); the snippet itself
/// is not limited to them.
/// </summary>
/// <param name="Instance">The attached SolidWorks process generation.</param>
/// <param name="WorkerGeneration">The worker that inspected the scope.</param>
/// <param name="Code">The snippet's C# statements.</param>
/// <param name="Purpose">Why the agent runs it.</param>
/// <param name="Targets">Declared documents: Windows paths, <c>doc:Title</c> or documentRefs. <c>ctx.Document</c> is the first one.</param>
/// <param name="OutputFolder">An existing folder the snippet may write new files into, or null.</param>
/// <param name="Params">Named primitive values or string arrays.</param>
/// <param name="TimeoutMinutes">The act's deadline.</param>
/// <param name="OwnerSessionId">The agent session that owns the change.</param>
public sealed record UnrestrictedSnippetRequest(InstanceRef Instance, string WorkerGeneration, string Code, string Purpose,
    string[] Targets, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? OutputFolder, JsonObject Params,
    int TimeoutMinutes, string OwnerSessionId)
{
    /// <summary>Worker handshake capability.</summary>
    public const string Capability = "unrestricted-snippet-v1";
    /// <summary>The public <c>effects</c> value.</summary>
    public const string Effect = "unrestricted";
    /// <summary>The change record's route.</summary>
    public const string Route = "unrestricted";
    /// <summary>Private preflight worker tool.</summary>
    public const string Tool = "unrestricted_snippet_preflight";
    /// <summary>The most declared targets.</summary>
    public const int MaxTargets = 32;
    /// <summary>The longest deadline, in minutes.</summary>
    public const int MaxTimeoutMinutes = 120;

    /// <summary>Serialize the request for the worker.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.UnrestrictedSnippetRequest);

    /// <summary>Parse and validate the private preflight payload.</summary>
    public static UnrestrictedSnippetRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.UnrestrictedSnippetRequest)
            ?? throw new ArgumentException("An unrestricted snippet request is required.", nameof(payload));
        request.Validate();
        return request;
    }

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default ||
            string.IsNullOrWhiteSpace(Code) || Code.Length > VerifiedScriptRequest.MaxCodeLength ||
            string.IsNullOrWhiteSpace(Purpose) || Purpose.Length > 4096 || string.IsNullOrWhiteSpace(WorkerGeneration) ||
            string.IsNullOrWhiteSpace(OwnerSessionId) || Params is null ||
            Targets is null || Targets.Length > MaxTargets || Targets.Any(target => string.IsNullOrWhiteSpace(target) || target.Any(char.IsControl)) ||
            Targets.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Targets.Length ||
            OutputFolder is { } folder && (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) ||
            TimeoutMinutes is < 1 or > MaxTimeoutMinutes)
            throw new ArgumentException("Invalid unrestricted snippet scope.");
        if (Params.Any(field => field.Key.Equals("targets", StringComparison.OrdinalIgnoreCase) ||
            field.Key.Equals("output", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("params.targets and params.output are reserved: SW-Agent sets them from targets and outputFolder.");
    }
}

/// <summary>
/// The worker-observed scope of an unrestricted snippet, bound to dispatch (and to the user's answer in Ask, SPEC/11 §8): the
/// declared targets as resolved, and the open documents when it was inspected.
/// </summary>
/// <param name="Request">The request.</param>
/// <param name="Revision">The SolidWorks revision.</param>
/// <param name="OpenTargets">Declared targets that are open, in declaration order with the closed ones left out.</param>
/// <param name="ClosedTargets">Declared targets that are saved files no open document holds.</param>
/// <param name="Documents">Every open document at preflight.</param>
public sealed record UnrestrictedSnippetPlan(UnrestrictedSnippetRequest Request, string Revision, AgentDocumentState[] OpenTargets,
    string[] ClosedTargets, AgentDocumentState[] Documents)
{
    /// <summary>The field of the preflight result that holds the plan.</summary>
    public const string Field = "unrestrictedPlan";

    /// <summary>Serialize the plan.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.UnrestrictedSnippetPlan)!;

    /// <summary>Parse a plan.</summary>
    public static UnrestrictedSnippetPlan Parse(JsonNode node)
    {
        var plan = node.Deserialize(IpcJsonContext.Default.UnrestrictedSnippetPlan)
            ?? throw new ArgumentException("An unrestricted snippet plan is required.", nameof(node));
        plan.Request.Validate();
        if (string.IsNullOrWhiteSpace(plan.Revision) || plan.OpenTargets is null || plan.ClosedTargets is null || plan.Documents is null ||
            plan.OpenTargets.Length + plan.ClosedTargets.Length != plan.Request.Targets.Length)
            throw new ArgumentException("The unrestricted snippet plan does not cover its declared targets.", nameof(node));
        return plan;
    }

    /// <summary>Hash the exact plan bound to dispatch.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.UnrestrictedSnippetPlan)));
}

/// <summary>Dispatch of an exact unrestricted snippet plan.</summary>
/// <param name="ChangeId">The change.</param>
/// <param name="OwnerSessionId">The owning session.</param>
/// <param name="Nonce">The dispatch nonce the write boundary binds.</param>
/// <param name="PlanHash">The hash of <paramref name="Plan"/>.</param>
/// <param name="Plan">The plan.</param>
public sealed record UnrestrictedSnippetActRequest(string ChangeId, string OwnerSessionId, string Nonce, string PlanHash,
    UnrestrictedSnippetPlan Plan)
{
    /// <summary>Private worker dispatch tool.</summary>
    public const string Tool = "unrestricted_snippet_act";

    /// <summary>Serialize the dispatch payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.UnrestrictedSnippetActRequest);

    /// <summary>Parse the payload and validate its binding.</summary>
    public static UnrestrictedSnippetActRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.UnrestrictedSnippetActRequest)
            ?? throw new ArgumentException("An unrestricted snippet dispatch is required.", nameof(payload));
        _ = UnrestrictedSnippetPlan.Parse(request.Plan.ToJson());
        if (!WriteActRequest.IsChangeId(request.ChangeId) || request.OwnerSessionId != request.Plan.Request.OwnerSessionId ||
            !Guid.TryParseExact(request.Nonce, "N", out var nonce) || nonce == Guid.Empty ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The unrestricted snippet dispatch has an invalid binding.", nameof(payload));
        return request;
    }
}

/// <summary>
/// The best-effort copies an unrestricted snippet took before it ran (SPEC/11 §7.3 items 1 and 2), written to
/// <c>backups\&lt;changeId&gt;\copies.json</c> before the act boundary, so an interrupted change can still name them (§7.5).
/// </summary>
/// <param name="ChangeId">The change.</param>
/// <param name="Live">One row per document that had unsaved changes.</param>
/// <param name="Disk">The saved files copied.</param>
/// <param name="DiskLimited">Whether the 2 GB limit left out the saved files of clean documents that are not targets.</param>
/// <param name="DiskFailures">The saved files that could not be copied, each with the reason.</param>
/// <param name="LiveSkipped">Why no live copy was taken (the backup volume lacked room), or null.</param>
/// <param name="DiskSkipped">Why no disk copy was taken (the backup volume lacked room), or null.</param>
/// <param name="Output">The output folder's files before the snippet ran, or null without an output folder.</param>
/// <param name="OutputTruncated">Whether the output folder held more entries than the listing keeps.</param>
public sealed record UnrestrictedCopies(string ChangeId, UnrestrictedLiveCopy[] Live, UnrestrictedDiskCopy[] Disk, bool DiskLimited,
    string[] DiskFailures, string? LiveSkipped = null, string? DiskSkipped = null, UnrestrictedOutputFile[]? Output = null,
    bool OutputTruncated = false)
{
    /// <summary>The manifest's file name in the change's backup folder.</summary>
    public const string FileName = "copies.json";
    /// <summary>The live copies' subfolder.</summary>
    public const string LiveFolder = "live";
    /// <summary>The disk backup's subfolder.</summary>
    public const string DiskFolder = "disk";
    /// <summary>Above this total, only targets, dirty documents and output-folder files get a disk copy.</summary>
    public const long DiskLimitBytes = 2L * 1024 * 1024 * 1024;
    /// <summary>The most output-folder entries listed.</summary>
    public const int OutputListLimit = 2000;
    /// <summary>Output-folder files up to this size are hashed in the listing.</summary>
    public const long OutputHashLimitBytes = 64L * 1024 * 1024;

    /// <summary>Every dirty document was copied.</summary>
    public const string UnverifiedCopy = "unverified-copy";
    /// <summary>Only saved files were copied.</summary>
    public const string DiskBackup = "disk-backup";
    /// <summary>Nothing could be copied.</summary>
    public const string NoRecovery = "none";

    /// <summary>The recovery level these copies give (SPEC/11 §7.3 item 5).</summary>
    [JsonIgnore]
    public string RecoveryLevel => Live.Length != 0 && Live.All(copy => copy.Copy is not null) ? UnverifiedCopy :
        Disk.Length != 0 ? DiskBackup : NoRecovery;

    /// <summary>Serialize the manifest.</summary>
    public byte[] ToUtf8() => JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.UnrestrictedCopies);

    /// <summary>Parse a manifest.</summary>
    public static UnrestrictedCopies Parse(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize(utf8, IpcJsonContext.Default.UnrestrictedCopies)
            ?? throw new JsonException("The unrestricted snippet copy manifest is empty.");

    /// <summary>The manifest as the change record shows it.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.UnrestrictedCopies)!;
}

/// <summary>A live copy of a document that had unsaved changes before the snippet ran.</summary>
/// <param name="DocumentRef">The worker's reference.</param>
/// <param name="Title">The window title.</param>
/// <param name="Path">The saved path, or empty for an untitled document.</param>
/// <param name="Copy">The copy, or null when it failed.</param>
/// <param name="Error">Why the copy failed.</param>
/// <param name="Type">The SolidWorks document type (1 part, 2 assembly, 3 drawing).</param>
/// <param name="References">
/// For an assembly or drawing copy: each referenced document that had unsaved changes too, and whether the copy now points at
/// that document's live copy.
/// </param>
public sealed record UnrestrictedLiveCopy(string DocumentRef, string Title, string Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Copy, string? Error = null, int Type = 0,
    UnrestrictedCopyReference[]? References = null);

/// <summary>A reference of an assembly or drawing live copy to a document that had unsaved changes.</summary>
/// <param name="Original">The referenced document's saved path.</param>
/// <param name="Copy">Its live copy.</param>
/// <param name="Repointed">Whether the assembly or drawing copy was changed to reference the live copy.</param>
public sealed record UnrestrictedCopyReference(string Original, string Copy, bool Repointed);

/// <summary>One file of the output folder as the snippet found it.</summary>
/// <param name="RelativePath">The path below the output folder.</param>
/// <param name="Length">Its length.</param>
/// <param name="LastWriteUtc">Its last write time.</param>
/// <param name="Sha256">Its hash, when it is small enough to hash.</param>
public sealed record UnrestrictedOutputFile(string RelativePath, long Length, DateTime LastWriteUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Sha256 = null);

/// <summary>A plain file copy of a saved document.</summary>
/// <param name="Source">The saved file.</param>
/// <param name="Copy">The copy.</param>
/// <param name="Length">Its length.</param>
/// <param name="Sha256">Its hash.</param>
/// <param name="Target">Whether the file is a declared target.</param>
/// <param name="Output">Whether the file was in the output folder.</param>
public sealed record UnrestrictedDiskCopy(string Source, string Copy, long Length, string Sha256, bool Target, bool Output = false);
