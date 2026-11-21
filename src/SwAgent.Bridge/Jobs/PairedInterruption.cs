using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Jobs;

/// <summary>Reads historical paired observations without attesting current open-model state.</summary>
internal static class PairedInterruption
{
    internal static bool HasVerifiedFirstMemberOnly(JsonObject proof) =>
        Text(proof, "phase") == "running" && proof["members"] is JsonArray
        {
            Count: 2,
        } members && members[0] is JsonObject first && members[1] is JsonObject second &&
        first["inFlight"] is null && second["inFlight"] is null &&
        Text(first, "lastVerified") == "expected" && Text(second, "lastVerified") == "original" &&
        first["attempted"] is JsonValue firstAttempt && firstAttempt.TryGetValue<bool>(out var started) && started &&
        second["attempted"] is JsonValue secondAttempt && secondAttempt.TryGetValue<bool>(out var next) && !next;

    internal static JsonObject? Read(string directory, PairedStandaloneWriteRequest approved)
    {
        try
        {
            var progress = ReadBounded(Path.Combine(directory, "paired-standalone-progress.json"), 16_384);
            if (JsonNode.Parse(progress) is not JsonObject proof ||
                Text(proof, "changeId") != approved.ChangeId || Text(proof, "planHash") != approved.PlanHash ||
                proof["instance"]?.Deserialize<InstanceRef>(JsonSerializerOptions.Web) != approved.Plan.Scope.Instance ||
                Text(proof, "phase") is not { } phase || phase is not ("prepared" or "running" or "verified") ||
                Text(proof, "manifestSha256") is not { Length: 64 } seal ||
                proof["members"] is not JsonArray { Count: 2 } members)
                return null;
            var manifest = ReadBounded(Path.Combine(directory, "paired-standalone-manifest.json"), 32_768);
            if (Convert.ToHexString(SHA256.HashData(manifest)) != seal ||
                JsonNode.Parse(manifest) is not JsonObject archive ||
                Text(archive, "changeId") != approved.ChangeId || Text(archive, "planHash") != approved.PlanHash ||
                archive["instance"]?.Deserialize<InstanceRef>(JsonSerializerOptions.Web) != approved.Plan.Scope.Instance ||
                archive["parts"] is not JsonArray { Count: 2 } archives)
                return null;
            for (var index = 0; index < 2; index++)
            {
                var plan = approved.Plan;
                var target = index == 0 ? plan.Scope.Edit.First : plan.Scope.Edit.Second;
                var original = plan.Current[index];
                if (archives[index] is not JsonObject retained || Text(retained, "path") != target.Target ||
                    retained["disk"]?.Deserialize<WriteFileState>(JsonSerializerOptions.Web) != original.Disk ||
                    members[index] is not JsonObject item || Text(item, "path") != target.Target ||
                    Text(item, "lastVerified") is not { } endpoint || endpoint is not ("original" or "expected") ||
                    item["attempted"] is not JsonValue attempt || !attempt.TryGetValue<bool>(out var attempted) ||
                    item["inFlight"] is not null && (!attempted || Text(item, "inFlight") is not ("applying" or "compensating")) ||
                    phase == "prepared" && (endpoint != "original" || attempted) ||
                    phase == "verified" && (endpoint != "expected" || item["inFlight"] is not null) ||
                    item["model"] is not JsonObject model || Text(model, "contentSha256") is not { Length: 64 } content ||
                    !content.All(char.IsAsciiHexDigit) ||
                    model["dirty"] is not JsonValue flag || !flag.TryGetValue<bool>(out var dirty) ||
                    model["metres"] is not JsonValue number || !number.TryGetValue<double>(out var metres) ||
                    !double.IsFinite(metres))
                    return null;
                if (endpoint == "original")
                {
                    if (content != original.ContentSha256 || dirty != original.Dirty || metres != original.Metres)
                        return null;
                }
                else
                {
                    var desired = plan.Desired?[index];
                    if (retained["expectedResult"] is not JsonObject expected || Text(expected, "contentSha256") != content ||
                        (desired is not null && desired.ContentSha256 != content) ||
                        dirty != (desired?.Dirty ?? true) || Math.Abs(metres - (desired?.Metres ?? target.Metres)) > 1e-10)
                        return null;
                }
            }
            return proof;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject obj, string property) =>
        obj[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static byte[] ReadBounded(string path, int maximum)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 || file.Length > maximum)
            throw new IOException("The paired observation receipt has an invalid length.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }
}
