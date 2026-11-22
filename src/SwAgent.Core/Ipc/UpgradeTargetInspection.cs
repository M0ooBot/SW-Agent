using System.Text.Json;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Path-only inspection for the released upgrade script, whose write body is unsupported.</summary>
public static class UpgradeTargetInspection
{
    /// <summary>The released package script entry point.</summary>
    public const string ScriptId = "upgrade-file-version";

    /// <summary>The combined metadata and script digest of the released entry.</summary>
    public const string ScriptSha256 = "0e97e84e6486f430c63b56caf68e36cbbf5a32dfc7e3e514cc0fdc52d395eb16";

    /// <summary>An internal worker tool that only inspects ownership.</summary>
    public const string Tool = "inspect_upgrade_targets";

    /// <summary>Binds only the declared target list, omitting all script bytes.</summary>
    public static JsonElement Bind(JsonElement parameters, CallerInfo caller) =>
        JsonSerializer.SerializeToElement(new Scope(ReadTargets(parameters, caller)), IpcJsonContext.Default.UpgradeTargetScope);

    internal sealed record Scope(string[] Targets);

    /// <summary>Parses the same scope in the worker using the normalized Windows paths.</summary>
    public static string[] Parse(JsonElement payload) => ReadTargets(payload, CallerInfo.Windows);

    private static string[] ReadTargets(JsonElement payload, CallerInfo caller)
    {
        var fields = SnippetRequest.Fields(payload, VerifiedScriptRequest.PackageTool);
        var targets = fields.GetValueOrDefault("targets");
        if (fields.Count != 1 || targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() == 0)
            throw Invalid();
        return targets.EnumerateArray().Select(item =>
        {
            var source = SnippetRequest.Text(item, "targets", 32_767, VerifiedScriptRequest.PackageTool);
            if (!PathTranslator.TryToWindows(source, caller, out var path, out _) || path is null ||
                Path.GetExtension(path).ToUpperInvariant() is not (".SLDPRT" or ".SLDASM" or ".SLDDRW"))
                throw Invalid();
            return path;
        }).Distinct(PathIdentity.Comparer).ToArray();
    }

    private static ArgumentException Invalid() =>
        new("sw_run_script: upgrade-file-version requires explicit absolute paths to saved parts, assemblies or drawings.");
}
