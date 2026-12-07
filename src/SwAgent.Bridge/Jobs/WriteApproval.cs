using System.Collections.Immutable;
using SwAgent.Bridge.Mcp;
using SwAgent.Core.Extensions;

namespace SwAgent.Bridge.Jobs;

/// <summary>Immutable review of the canonical scope and exact source offered to the user.</summary>
internal sealed record WriteApproval(string ChangeId, string Owner, string Caller, string Effect, string Purpose,
    string Action, string Destination, string? Code, ImmutableArray<WriteApprovalPath> Paths,
    string OutputFolder, string BackupDirectory, string PlanSha256, int PartCount = 0, string? LiveSourceToken = null)
{
    internal string? QualificationNotice { get; init; }
    internal string? ExtensionJobData { get; init; }
    internal bool LoadedParts { get; init; }
    /// <summary>The word before "parts" in a several-part heading; null for "loaded" or "closed" from <see cref="LoadedParts"/>, empty for none (a batch that mixes them).</summary>
    internal string? PartsKind { get; init; }
    internal string? UntitledDocumentKind { get; init; }
    internal int FirstSaveDocumentCount { get; init; }
    /// <summary>How many documents a cleanup closes; the heading names their count instead of one title when it is more than one.</summary>
    internal int CloseDocumentCount { get; init; }

    internal WriteApproval ForExtension(ExtensionInvocation extension, AgentSession session)
    {
        var attribution = extension.Development ? "development copy" : $"extension, published by {AgentSession.SafeLabel(extension.Publisher)}";
        var client = AgentSession.SafeLabel(session.McpClientName);
        if (client.Length == 0)
            client = $"SW-Agent shim {AgentSession.SafeLabel(session.Client)}";
        var owner = $"{client} · {AgentSession.SessionRef(session.SessionId)}";
        return this with
        {
            Owner = $"{AgentSession.SafeLabel(extension.Name)} {extension.Version} ({attribution}) for {owner}",
            Code = string.Join('\n', [$"Entry · {extension.Entry}",
                extension.Development ? "Runs a development copy" : $"Runs the installed library {extension.Digest![..12]}",
                .. extension.Summary]),
            ExtensionJobData = extension.Job.GetRawText(),
        };
    }

#if DEBUG
    internal (Guid Nonce, SwAgent.Core.Ipc.InstanceRef Instance)? TestBinding { get; init; }
    internal TestCreatedDocumentApproval? TestCreatedDocument { get; init; }
#endif
}

#if DEBUG
internal sealed record TestCreatedDocumentApproval(string Kind, string PriorChangeId, string PriorProof);
#endif

internal sealed record WriteApprovalPath(string Role, string Path, string? BeforeSha256);

internal interface IWriteApprovalPresenter
{
    /// <summary>Close the review before completing the task, including on cancellation.</summary>
    Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken);
}
