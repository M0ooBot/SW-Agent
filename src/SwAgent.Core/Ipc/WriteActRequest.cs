using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Core.Jobs;

namespace SwAgent.Core.Ipc;

/// <summary>Volume and file ID evidence approved for a write path.</summary>
public sealed record WriteFileIdentity(ulong Volume, ulong Low, ulong High);

/// <summary>The approved identity and content of a file that already exists.</summary>
public sealed record WriteFileState(WriteFileIdentity Identity, long Length, string Sha256);

/// <summary>The approved scope and code of one compiled closed-part STEP export.</summary>
public sealed record ClosedStepPlan(InstanceRef Instance, string Code, string Source,
    WriteFileState SourceState, string OutputFolder, WriteFileIdentity OutputIdentity, string FileName,
    WriteFileState? ExistingOutput, string Configuration)
{
    /// <summary>The only snippet body accepted by this first file executor. It is compiled and invoked as C#.</summary>
    public const string SupportedCode = """Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));""";

    /// <summary>Hashes the exact approved plan, including the original code and resolved argument paths.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.ClosedStepPlan)));

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default ||
            !string.Equals(Code.Trim(), SupportedCode, StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(Source) || !Path.IsPathFullyQualified(OutputFolder) ||
            !string.Equals(Path.GetExtension(Source), ".sldprt", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Configuration, "Default", StringComparison.Ordinal) ||
            !IsStepLeaf(FileName) || !IsFingerprint(SourceState) ||
            (ExistingOutput is not null && !IsFingerprint(ExistingOutput)))
            throw new ArgumentException("The approved closed STEP scope or code is unsupported.");
    }

    /// <summary>Checks whether a file name alone denotes a STEP output.</summary>
    public static bool IsStepLeaf(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 255 && !value.EndsWith(' ') && !value.EndsWith('.') &&
        value.IndexOfAny(['\\', '/', ':', '<', '>', '"', '|', '?', '*']) < 0 &&
        !value.Any(char.IsControl) &&
        (value.EndsWith(".step", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".stp", StringComparison.OrdinalIgnoreCase));

    private static bool IsFingerprint(WriteFileState state) =>
        state.Length >= 0 && state.Sha256.Length == 64 && state.Sha256.All(char.IsAsciiHexDigit);
}

/// <summary>Immutable bridge-to-worker scope and handshake credentials for a confirmed write.</summary>
public sealed record WriteActRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, ClosedStepPlan Plan)
{
    /// <summary>Internal worker tool name, absent from public discovery.</summary>
    public const string Tool = "write_act";

    /// <summary>Writes the private worker payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.WriteActRequest);

    /// <summary>Validates the closed STEP plan and binds the exact approved hash.</summary>
    public static WriteActRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Count != 5)
            throw new ArgumentException("Unexpected confirmed write fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.WriteActRequest);
        if (request is null || !request.ChangeId.StartsWith("c_", StringComparison.Ordinal) ||
            !JobId.TryParse("j_" + request.ChangeId[2..], out _) ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out _) ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The confirmed write credentials do not match their plan.");
        request.Plan.Validate();
        return request;
    }
}
