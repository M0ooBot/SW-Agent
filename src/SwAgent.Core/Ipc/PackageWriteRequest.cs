using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>The checked bytes and bound arguments of the pinned convert-step script.</summary>
public sealed record PackageWriteBinding(string PackageVersion, string ManifestSha256, string ScriptSha256,
    string Code, string Metadata, JsonElement Parameters, bool DryRun)
{
    /// <summary>The supported script identifier from the reviewed manifest.</summary>
    public const string SupportedId = "convert-step";
    /// <summary>The release version of the supported script.</summary>
    public const string SupportedVersion = "2.0.0";
    /// <summary>The expected SHA-256 of the installed release manifest.</summary>
    public const string SupportedManifestSha256 = "bcf00cd57071df560db3a5cb66d2977d24c26e05a00be2874f3738902dfeefb6";
    /// <summary>The expected SHA-256 of metadata followed by source bytes.</summary>
    public const string SupportedScriptSha256 = "5734b9ecd4c0597655ecb8d99c8dfa20dd0c60437a93cdb127a7f12a4f57e32e";
    private const string CodeSha256 = "62f460d0e05436e857b2ea3a24a1a7e02580f91f60df068ac5ad2938b28ed451";
    private const string MetadataSha256 = "8b0d77546ca56b30d397c3818faf0a3f09397db09300861f600e5713a49c64b7";

    /// <summary>Requires the exact reviewed files and fully bound dry-run arguments.</summary>
    public void Validate()
    {
        if (!DryRun || PackageVersion != SupportedVersion || ManifestSha256 != SupportedManifestSha256 ||
            ScriptSha256 != SupportedScriptSha256 || Code is null || Metadata is null ||
            Digest(Code) != CodeSha256 || Digest(Metadata) != MetadataSha256)
            throw new ArgumentException("Only the pinned convert-step script and metadata are supported for this dry run.");
        var bound = BindParameters(Parameters, CallerInfo.Windows);
        var fields = SnippetRequest.Fields(Parameters, VerifiedScriptRequest.PackageTool);
        if (fields.Count != 3 || bound.GetProperty("sourceFolder").GetString() != fields["sourceFolder"].GetString() ||
            bound.GetProperty("outputFolder").GetString() != fields["outputFolder"].GetString())
            throw new ArgumentException("Packaged write arguments must be completely bound to Windows paths.");
    }

    /// <summary>Validates caller parameters, translates folders and applies the pinned recurse default.</summary>
    public static JsonElement BindParameters(JsonElement parameters, CallerInfo caller)
    {
        var fields = SnippetRequest.Fields(parameters, VerifiedScriptRequest.PackageTool);
        if (fields.Keys.Any(key => key is not ("sourceFolder" or "outputFolder" or "recurse")))
            throw new ArgumentException("sw_run_script: convert-step accepts sourceFolder, outputFolder and recurse.");
        var recurse = fields.GetValueOrDefault("recurse").ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ArgumentException("sw_run_script: recurse must be true or false."),
        };
        var source = BindFolder(fields, "sourceFolder", caller);
        var output = BindFolder(fields, "outputFolder", caller);
        return JsonSerializer.SerializeToElement(new PackageFolders(source, output, recurse), IpcJsonContext.Default.PackageFolders);
    }

    private static string BindFolder(Dictionary<string, JsonElement> fields, string name, CallerInfo caller)
    {
        var path = SnippetRequest.Text(fields.GetValueOrDefault(name), name, 32767, VerifiedScriptRequest.PackageTool);
        if (!PathTranslator.TryToWindows(path, caller, out var windows, out var message))
            throw new ArgumentException($"sw_run_script: Invalid {name}. {SnippetWireLimits.Clip(message, 512)}");
        return windows!;
    }

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

internal sealed record PackageFolders(string SourceFolder, string OutputFolder, bool Recurse);

/// <summary>Worker-side preflight for a bound packaged dry run.</summary>
public sealed record PackageDryRunPreflightRequest(InstanceRef Instance, PackageWriteBinding Package)
{
    /// <summary>Internal worker tool name.</summary>
    public const string Tool = "write_package_preflight";
    /// <summary>Serializes the worker's preflight payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.PackageDryRunPreflightRequest);

    /// <summary>Reads and validates an exact pinned dry-run preflight request.</summary>
    public static PackageDryRunPreflightRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        var request = payload.Deserialize(IpcJsonContext.Default.PackageDryRunPreflightRequest);
        if (fields.Count != 2 || request is not { Instance: { Pid: > 0, Start: var start }, Package: not null } || start == default)
            throw new ArgumentException("Invalid packaged dry-run preflight request.");
        request.Package.Validate();
        return request;
    }
}

/// <summary>The pinned package, process generation and exact scope the worker observed.</summary>
public sealed record PackageDryRunPlan(InstanceRef Instance, PackageWriteBinding Package, JsonElement Scope)
{
    /// <summary>Hashes the exact package, bound arguments and worker-observed scope.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.PackageDryRunPlan)));

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default || Package is null ||
            Scope.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Invalid packaged dry-run plan.");
        Package.Validate();
    }
}

/// <summary>Credentials for one worker to run a backed-up dry run under the bridge's write gate.</summary>
public sealed record PackageDryRunActRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, PackageDryRunPlan Plan)
{
    /// <summary>Internal worker tool name.</summary>
    public const string Tool = "write_package_dry_run";
    /// <summary>Serializes the worker's authorized dry-run payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.PackageDryRunActRequest);

    /// <summary>Validates the supplied package scope and its credentials.</summary>
    public static PackageDryRunActRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        var request = payload.Deserialize(IpcJsonContext.Default.PackageDryRunActRequest);
        if (fields.Count != 5 || request?.Plan is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out _))
            throw new ArgumentException("Invalid packaged dry-run credentials.");
        request.Plan.Validate();
        if (request.PlanHash != request.Plan.ComputeHash())
            throw new ArgumentException("The packaged dry-run credentials do not match their plan.");
        return request;
    }
}
