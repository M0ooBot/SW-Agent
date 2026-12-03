using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SwAgent.Core.Ipc;

namespace SwAgent.Core.Extensions;

/// <summary>Accepted extension manifest, persisted alongside the immutable worker hashes.</summary>
public sealed record ExtensionManifest(int Schema, string Id, string Name, string Version, ExtensionPublisher Publisher,
    string Description, ExtensionRequirements Requires, string[] VerifiedOn, string ToolPrefix,
    ExtensionWorker Worker, ExtensionFrontend Frontend, string Tools, string? Skill);

/// <summary>Manifest publisher declaration.</summary>
public sealed record ExtensionPublisher(string Name, string Github);

/// <summary>Manifest compatibility requirements.</summary>
public sealed record ExtensionRequirements(int ExtensionApi, string SwAgent, string Kit);

/// <summary>The entry assembly path relative to the package, and its declared jobs.</summary>
public sealed record ExtensionWorker(string Assembly, ExtensionEntry[] Entries);

/// <summary>A reviewed worker entry and its maximum scope.</summary>
public sealed record ExtensionEntry(string Name, string Type, string[] Effects, string[]? NewDocument = null, string[]? Preferences = null);

/// <summary>Manifest front end configuration.</summary>
public sealed record ExtensionFrontend(string[] Command, string Service, int StartupSeconds);

/// <summary>The user-accepted package identity and file hashes, keyed relative to worker/.</summary>
public sealed record InstalledExtension(string Id, string Version, string? Source, string Digest, ExtensionManifest Manifest,
    Dictionary<string, string> WorkerHashes, bool Enabled, DateTimeOffset InstalledAt, string[] AcceptedEffects,
    string? InventoryDigest = null, string? DisabledReason = null);

/// <summary>Shared on-disk extension registry.</summary>
public sealed record ExtensionRegistry(int Schema, InstalledExtension[] Extensions, InstalledExtension[]? Previous = null);

/// <summary>Private bridge-to-worker invocation. Public snippet arguments cannot supply this record.</summary>
public sealed partial record ExtensionInvocation(string Id, string Name, string Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Digest, string Publisher,
    string Entry, string Type, string WorkerDirectory, string Assembly, Dictionary<string, string> WorkerHashes,
    JsonElement Job, string JobHash, string[] Summary, bool Development, string[] VerifiedOn)
{
    /// <summary>The inert source stub used solely to bind existing snippet arguments.</summary>
    public const string SourceStub = "/* installed extension job */";

    /// <summary>The SHA-256 of the compact IPC JSON encoding, retaining array and object member ordering.</summary>
    public static string HashJob(JsonElement job) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(job, IpcJsonContext.Default.JsonElement)));

    /// <summary>Fingerprints the package and its exact pinned dependencies for the approval plan.</summary>
    public string ApprovalBinding() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.ExtensionInvocation)));

    /// <summary>Reads the private worker descriptor.</summary>
    public static ExtensionInvocation Parse(JsonElement value)
    {
        var invocation = value.Deserialize(IpcJsonContext.Default.ExtensionInvocation)
            ?? throw new ArgumentException("An extension descriptor is required.");
        invocation.Validate();
        return invocation;
    }

    /// <summary>Checks the immutable job data and package identity on the private worker boundary.</summary>
    public void Validate()
    {
        if (!IsId(Id) || !IsVersion(Version) || !Path.IsPathFullyQualified(WorkerDirectory) ||
            (!Development && (Digest is null || !ValidHash().IsMatch(Digest))) ||
            (Development && Digest is not null) || Job.ValueKind == JsonValueKind.Undefined ||
            !string.Equals(JobHash, HashJob(Job), StringComparison.Ordinal) ||
            !WorkerHashes.ContainsKey(Assembly) || WorkerHashes.Any(file => !ValidWorkerPath(file.Key) ||
                !ValidHash().IsMatch(file.Value)))
            throw new ArgumentException("The extension invocation has an invalid package or job binding.");
    }

    /// <summary>Validates an id before using it as part of a directory path.</summary>
    public static bool IsId(string? value) => value is not null && ValidId().IsMatch(value) && !DeviceName().IsMatch(value);

    /// <summary>Validates a package version before using it as a directory name.</summary>
    public static bool IsVersion(string? value) => value is { Length: <= 128 } && ValidVersion().IsMatch(value);

    /// <summary>Checks that a worker-relative path consists of ordinary assembly path segments.</summary>
    public static bool ValidWorkerPath(string path) => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
        path.Split('/').All(part => part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' ') &&
            !part.Any(c => char.IsControl(c) || c is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\\') &&
            !DeviceName().IsMatch(part));

    [GeneratedRegex(@"\A(?:con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(?:\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,39}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidId();

    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:[-+][a-zA-Z0-9][a-zA-Z0-9.+-]*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidVersion();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidHash();
}
