using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Jobs;

namespace SwAgent.Core.Ipc;

/// <summary>A service instance's registration and the versions and operations it can use.</summary>
/// <param name="Name">The service label shown to the user.</param>
/// <param name="OwnerToken">A persistent, random 32-byte secret encoded as 64 hexadecimal characters.</param>
/// <param name="Versions">The service protocol versions the client supports, independent of the agent pipe hello.</param>
/// <param name="Operations">The exact, case-sensitive CAD operations the client wants to use.</param>
/// <param name="LaunchToken">The ephemeral token supplied only to a bridge-launched extension.</param>
public sealed record ServiceClientRegistration(
    string Name, string OwnerToken, IReadOnlyList<int> Versions, IReadOnlyList<string> Operations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LaunchToken = null)
{
    internal void Validate()
    {
        Wire.Require(ServiceProtocol.IsIdentifier(Name), "service registration: invalid name.");
        Wire.Require(OwnerToken is { Length: 64 } && OwnerToken.All(Uri.IsHexDigit),
            "service registration: ownerToken must encode 32 bytes as hexadecimal.");
        Wire.Require(Versions is { Count: > 0 and <= 16 } && Versions.All(version => version >= 1) &&
            Versions.Distinct().Count() == Versions.Count, "service registration: invalid versions.");
        Wire.Require(ServiceProtocol.ValidOperations(Operations), "service registration: invalid operations.");
        Wire.Require(LaunchToken is null || LaunchToken is { Length: 64 } && LaunchToken.All(Uri.IsHexDigit),
            "service registration: launchToken must encode 32 bytes as hexadecimal.");
    }

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>The service version and operations selected for this connection.</summary>
public sealed record ServiceClientAgreement(int Version, IReadOnlyList<string> Operations)
{
    internal void Validate()
    {
        Wire.Require(Version >= 1, "service agreement: invalid version.");
        Wire.Require(ServiceProtocol.ValidOperations(Operations), "service agreement: invalid operations.");
    }
}

/// <summary>The service-client contract on the agent pipe.</summary>
public static class ServiceProtocol
{
    /// <summary>The version of the original fixed service operations.</summary>
    public const int Version = 1;

    /// <summary>The version that supports generic jobs and session grants.</summary>
    public const int DelegatedVersion = 2;

    /// <summary>Submits a query through the same admission path as sw_query.</summary>
    public const string RunQuery = "runQuery";

    /// <summary>Submits a snippet through the same admission path as sw_run_snippet.</summary>
    public const string RunSnippet = "runSnippet";

    /// <summary>Runs one installed extension entry using the service's delegated authority.</summary>
    public const string RunExtensionJob = "runExtensionJob";

    /// <summary>Inspects a live document through sw_describe_document admission.</summary>
    public const string DescribeDocument = "describeDocument";

    /// <summary>Cleans up an owned artifact through sw_cleanup_change admission.</summary>
    public const string CleanupChange = "cleanupChange";

    /// <summary>The maximum frame payload, including JSON metadata.</summary>
    public const int MaxFrameBytes = 256 * 1024;

    /// <summary>Reads the live open-document list from the user slot.</summary>
    public const string ListOpenDocuments = "listOpenDocuments";

    /// <summary>Exports a supported open part through the user's confirmation and backup gate.</summary>
    public const string ExportOpenPartStep = "exportOpenPartStep";

    /// <summary>Captures a qualified live assembly as an independently verified native study copy.</summary>
    public const string CaptureStudy = "captureStudy";

    /// <summary>Produces a verified STEP and companion from an authorized native capture.</summary>
    public const string RebuildStudyVariant = "rebuildStudyVariant";

    internal static bool IsIdentifier(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    internal static bool ValidOperations(IReadOnlyList<string>? operations) =>
        operations is { Count: > 0 and <= 32 } && operations.All(IsIdentifier) &&
        operations.Distinct(StringComparer.Ordinal).Count() == operations.Count;
}

/// <summary>Submits one CAD request. The owner and allowed operations come from the hello.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ServiceSubmitMessage(
    string RequestKey, string Operation, JsonElement Input, string? InitiatingSessionId = null,
    string? StudyId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Grant = null) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Require(ServiceProtocol.IsIdentifier(RequestKey), "service submit: invalid requestKey.");
        Wire.Require(ServiceProtocol.IsIdentifier(Operation), "service submit: invalid operation.");
        Wire.Require(Input.ValueKind == JsonValueKind.Object, "service submit: input must be an object.");
        Wire.Require(Grant is not null || InitiatingSessionId is null || ServiceProtocol.IsIdentifier(InitiatingSessionId),
            "service submit: invalid initiatingSessionId.");
        Wire.Require(StudyId is null || ServiceProtocol.IsIdentifier(StudyId), "service submit: invalid studyId.");
    }

    /// <inheritdoc/>
    public override string ToString() => $"ServiceSubmitMessage {{ RequestKey = {RequestKey}, Operation = {Operation} }}";
}

/// <summary>Retrieves the persisted state of one job owned by this service instance.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ServicePollMessage(JobId JobId) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate() => Wire.Assigned(JobId, "service poll");
}

/// <summary>Requests cancellation of one job owned by this service instance.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ServiceCancelMessage(JobId JobId) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate() => Wire.Assigned(JobId, "service cancel");
}

/// <summary>The response to one service request. A job receipt or a request error uses the normal result JSON shape.</summary>
public sealed record ServiceReplyMessage(JsonElement Result) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate() =>
        Wire.Require(Result.ValueKind == JsonValueKind.Object, "service reply: result must be an object.");
}
