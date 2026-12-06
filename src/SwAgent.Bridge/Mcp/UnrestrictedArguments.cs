using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

/// <summary>
/// The public call of an unrestricted snippet (SPEC/11 §7.1), normalized before it is bound to a change: <c>effects</c>
/// "unrestricted", <c>code</c>, <c>purpose</c> and optional <c>targets</c>, <c>outputFolder</c>, <c>params</c>, <c>timeoutMinutes</c>
/// and <c>requestKey</c>. There is no write contract or recovery policy: the copies of §7.3 fix the recovery level.
/// </summary>
internal sealed record UnrestrictedArguments(string Code, string Purpose, string[] Targets, string? OutputFolder, JsonObject Parameters,
    int TimeoutMinutes)
{
    // Fields that belong to the scoped routes and mean nothing here: refused rather than ignored.
    private static readonly string[] Unsupported = ["writeContract", "recoveryPolicy", "newDocument", "batch", "expectedState", "scriptId"];

    public static UnrestrictedArguments Bind(ToolArguments args, CallerInfo caller)
    {
        if (Unsupported.FirstOrDefault(args.Has) is { } field)
            throw new ArgumentException($"{field} does not apply to effects \"unrestricted\": the unrestricted snippet has no write contract, " +
                "and its recovery is the best-effort copies SW-Agent takes before it runs.");
        if (args.String("activeConfiguration") != "restore")
            throw new ArgumentException("activeConfiguration does not apply to effects \"unrestricted\". Switch configurations in the snippet if needed.");
        var code = args.String("code")!;
        var purpose = args.String("purpose")!;
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(purpose))
            throw new ArgumentException("Code and purpose must be nonblank.");
        var targets = args.Strings("targets")?.Select(target => AgentWriteArguments.Target(target, caller)).ToArray() ?? [];
        if (targets.Length > UnrestrictedSnippetRequest.MaxTargets)
            throw new ArgumentException($"Declare at most {UnrestrictedSnippetRequest.MaxTargets} targets.");
        if (targets.Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length)
            throw new ArgumentException("Declare each target once.");
        var folder = args.String("outputFolder") is { } output ? PathTranslator.ToWindows(output, caller) : null;
        var minutes = args.Int("timeoutMinutes", 10);
        if (minutes is < 1 or > UnrestrictedSnippetRequest.MaxTimeoutMinutes)
            throw new ArgumentException($"timeoutMinutes must be between 1 and {UnrestrictedSnippetRequest.MaxTimeoutMinutes} for an unrestricted snippet.");
        return new(code, purpose, targets, folder, AgentWriteArguments.NormalizeParameters(args), minutes);
    }

    public UnrestrictedSnippetRequest ForWorker(InstanceRef instance, string generation, string ownerSessionId) =>
        new(instance, generation, Code, Purpose, Targets, OutputFolder, Parameters, TimeoutMinutes, ownerSessionId);

    public ChangeRequestBinding? BindKey(string? key)
    {
        if (key is null)
            return null;
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
            throw new ArgumentException("requestKey must be nonblank and contain no control characters.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Effect = UnrestrictedSnippetRequest.Effect, Arguments = this })));
        return new(CurrentUser.Sid(), key, hash);
    }
}
