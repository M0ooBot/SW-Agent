using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Extensions;

namespace SwAgent.Bridge.Mcp;

internal sealed record ExtensionFaultStatus(DateTimeOffset[] WorkerLosses, string? Disabled, DateTimeOffset? SolidWorksFault,
    DateTimeOffset[]? FrontendLosses = null);

/// <summary>Keeps the disable decision across bridge restarts, separately from publisher metadata.</summary>
internal static class ExtensionFaults
{
    private static readonly Lock Gate = new();
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    internal static string? Disabled(string root, string extension)
    {
        lock (Gate)
            return Read(root).GetValueOrDefault(extension)?.Disabled;
    }

    internal static DateTimeOffset? LastSolidWorksFault(string root, string extension)
    {
        lock (Gate)
            return Read(root).GetValueOrDefault(extension)?.SolidWorksFault;
    }

    internal static void ClearQuarantine(string root, string extension)
    {
        lock (Gate)
        {
            var state = Read(root);
            if (!state.TryGetValue(extension, out var previous))
                return;
            state[extension] = previous with { Disabled = null, WorkerLosses = [], FrontendLosses = [] };
            Write(root, state);
        }
    }

    internal static string? RecordFrontend(string root, string extension, DateTimeOffset now)
    {
        lock (Gate)
        {
            var state = Read(root);
            var previous = state.GetValueOrDefault(extension) ?? new([], null, null);
            var losses = (previous.FrontendLosses ?? []).Where(at => now - at <= Window).Append(now).TakeLast(5).ToArray();
            var notice = losses.Length >= 5 && previous.Disabled is null
                ? $"Extension '{extension}' was disabled after five front-end failures in ten minutes."
                : null;
            state[extension] = previous with { FrontendLosses = losses, Disabled = previous.Disabled ?? notice };
            Write(root, state);
            return notice;
        }
    }

    internal static string? Record(string root, string extension, DateTimeOffset now, bool solidWorks)
    {
        lock (Gate)
        {
            var state = Read(root);
            var previous = state.GetValueOrDefault(extension) ?? new([], null, null);
            var losses = previous.WorkerLosses.Where(at => now - at <= Window).ToList();
            if (!solidWorks)
                losses.Add(now);
            var disabled = previous.Disabled;
            string? notice = null;
            if (solidWorks)
                notice = $"SolidWorks stopped responding during an '{extension}' job. This is recorded in extension status.";
            else if (losses.Count >= 3 && disabled is null)
                notice = disabled = $"Extension '{extension}' was disabled after three worker losses in ten minutes.";
            state[extension] = previous with
            {
                WorkerLosses = [.. losses.TakeLast(3)], Disabled = disabled,
                SolidWorksFault = solidWorks ? now : previous.SolidWorksFault,
            };
            Write(root, state);
            return notice;
        }
    }

    internal static JsonArray Status(string root, bool developerEnabled, int currentApi)
    {
        Dictionary<string, ExtensionFaultStatus> faults;
        lock (Gate)
            faults = Read(root);
        var list = new JsonArray();
        var installed = ExtensionJobs.ReadRegistry(root).Extensions;
        foreach (var package in installed)
            Add(package.Manifest, package.Enabled, development: false, package.DisabledReason);
        foreach (var item in ExtensionJobs.DevelopmentPaths(root))
        {
            if (installed.Any(package => package.Id == item.Key))
                continue;
            try
            {
                var manifest = ExtensionJobs.ReadManifest(item.Value);
                if (manifest.Id == item.Key)
                    Add(manifest, developerEnabled, development: true);
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                list.Add(new JsonObject
                {
                    ["id"] = item.Key, ["development"] = true, ["enabled"] = developerEnabled, ["usable"] = false,
                    ["reason"] = $"Cannot read development manifest. {error.Message}",
                });
            }
        }
        return list;

        void Add(ExtensionManifest manifest, bool enabled, bool development, string? disabledReason = null)
        {
            var history = faults.GetValueOrDefault(manifest.Id);
            var reason = history?.Disabled ?? disabledReason ?? ExtensionJobs.Compatibility(manifest, currentApi) ?? (!enabled ? "Disabled" : null);
            list.Add(new JsonObject
            {
                ["id"] = manifest.Id,
                ["version"] = manifest.Version,
                ["extensionApi"] = manifest.Requires?.ExtensionApi,
                ["enabled"] = enabled && history?.Disabled is null,
                ["development"] = development,
                ["kind"] = development ? "development" : "release",
                ["usable"] = reason is null,
                ["reason"] = reason,
                ["lastSolidWorksFault"] = history?.SolidWorksFault,
            });
        }
    }

    internal static string? ReadWorkerFault(string root, int pid)
    {
        var path = Path.Combine(root, "inflight", $"extension-fault-{pid.ToString(CultureInfo.InvariantCulture)}.txt");
        if (!File.Exists(path))
            return null;
        var recent = DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromMinutes(1);
        var id = File.ReadAllText(path);
        File.Delete(path);
        return recent && ExtensionInvocation.IsId(id) ? id : null;
    }

    private static string StatePath(string root) => Path.Combine(root, "extensions", "faults.json");

    private static void Write(string root, Dictionary<string, ExtensionFaultStatus> state)
    {
        Directory.CreateDirectory(Path.Combine(root, "extensions"));
        AtomicFile.WriteAllowingSharedReplacement(StatePath(root),
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, JsonSerializerOptions.Web)));
    }

    private static Dictionary<string, ExtensionFaultStatus> Read(string root)
    {
        var path = StatePath(root);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, ExtensionFaultStatus>>(File.ReadAllBytes(path), JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Invalid extension fault state.")
            : new(StringComparer.Ordinal);
    }
}
