using System.Text.Json;
using SwAgent.Core.Extensions;

namespace SwAgent.Extensions.Packaging;

/// <summary>Where to extract and which optional release, installation, and API bindings to check.</summary>
public sealed record VerifyOptions(string ExtractTo, ReleaseBinding? Release = null,
    IReadOnlyCollection<InstalledPackage>? Installed = null, int? ExtensionApi = null);

/// <summary>Trusted identity of a published asset.</summary>
public sealed record ReleaseBinding(string Owner, string FileName, long Size, string Sha256);

/// <summary>An installed extension and its reserved tool name prefix.</summary>
public sealed record InstalledPackage(string Id, string ToolPrefix);

/// <summary>A package refusal reason and its location, when known.</summary>
public sealed record PackageProblem(string Code, string Message, string? Path = null);

/// <summary>A verified tool definition and its routing metadata.</summary>
public sealed record ToolInfo(string Name, string Title, string Effect, int TimeoutMinutes, bool NeedsSolidWorks,
    JsonElement Definition);

/// <summary>
/// Verification evidence. Identity fields are null when the archive failed before that field could be read.
/// Accepted reports provide the executable's absolute path followed by its declared arguments.
/// </summary>
public sealed record PackageReport(bool Accepted, string? Id, string? Version, int? ExtensionApi, string? Sha256,
    string ExtractedRoot, IReadOnlyList<string> FrontEndCommand, IReadOnlyList<ToolInfo> Tools,
    IReadOnlyList<PackageProblem> Problems)
{
    internal ExtensionManifest? Manifest { get; init; }
    internal Dictionary<string, string>? WorkerHashes { get; init; }
    internal string? InventoryDigest { get; init; }
}
