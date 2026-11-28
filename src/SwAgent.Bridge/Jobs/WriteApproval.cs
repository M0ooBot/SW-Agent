using System.Collections.Immutable;

namespace SwAgent.Bridge.Jobs;

/// <summary>Immutable review of the canonical scope and exact source offered to the user.</summary>
internal sealed record WriteApproval(string ChangeId, string Owner, string Caller, string Effect, string Purpose,
    string Action, string Destination, string? Code, ImmutableArray<WriteApprovalPath> Paths,
    string OutputFolder, string BackupDirectory, string PlanSha256, int PartCount = 0, string? LiveSourceToken = null)
{
    internal string? QualificationNotice { get; init; }
    internal bool LoadedParts { get; init; }
    internal string? UntitledDocumentKind { get; init; }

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
