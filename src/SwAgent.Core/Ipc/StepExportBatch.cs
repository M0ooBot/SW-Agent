using System.Text.Json.Nodes;

namespace SwAgent.Core.Ipc;

/// <summary>
/// A STEP export of several targets in one change (SPEC/11 §6.3 item 5): <c>writes-new-files</c> with one STEP leaf per target in
/// <c>params.fileNames</c>. It runs only with <c>scope.export-batch</c> waived, writes new files only, and reports a result per
/// target; a target that fails does not stop the others.
/// </summary>
public static class StepExportBatch
{
    /// <summary>The most targets one batch exports.</summary>
    public const int MaxTargets = 32;

    /// <summary>Whether a request asks for a STEP export batch: params.fileNames holds only STEP leaves.</summary>
    /// <param name="effect">The declared effect.</param>
    /// <param name="parameters">The request parameters.</param>
    /// <returns>Whether it is a batch export.</returns>
    public static bool IsRequested(string effect, JsonObject parameters) =>
        effect == "writes-new-files" && parameters["fileNames"] is JsonArray { Count: > 0 } names &&
        names.All(name => name is JsonValue value && value.TryGetValue<string>(out var leaf) && ClosedStepPlan.IsStepLeaf(leaf));

    /// <summary>The STEP leaf of each target, in target order, validated.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The leaves.</returns>
    /// <exception cref="ArgumentException">The declaration is not one distinct STEP leaf per target, for 2 to 32 targets.</exception>
    public static string[] FileNames(AgentWriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Params.ContainsKey("fileName") || request.Params["fileNames"] is not JsonArray declared)
            throw new ArgumentException("Declare the STEP leaves as one string array in params.fileNames, without params.fileName.");
        var names = declared.Select(name => name is JsonValue value && value.TryGetValue<string>(out var leaf) ? leaf : "").ToArray();
        if (request.Targets.Length is < 2 or > MaxTargets || names.Length != request.Targets.Length ||
            names.Any(name => !ClosedStepPlan.IsStepLeaf(name) || Path.GetFileName(name) != name) ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ArgumentException($"A STEP export batch needs 2 to {MaxTargets} targets and one distinct STEP leaf per target in params.fileNames.");
        if (request.Params["overwrite"] is JsonValue overwrite && overwrite.TryGetValue<bool>(out var replace) && replace)
            throw new ArgumentException("A STEP export batch writes new files only. Choose vacant file names, or export the file to replace on its own.");
        return names;
    }
}
