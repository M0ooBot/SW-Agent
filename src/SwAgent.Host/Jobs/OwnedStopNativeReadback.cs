#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Host.Jobs;

/// <summary>Independently fingerprints native outputs of the exact disposable owned-stop acceptance.</summary>
internal static class OwnedStopNativeReadback
{
    internal const string Action = "readOwnedStopNativeFile";

    internal static JsonObject Run(DataRoot data, InstanceRef instance, JsonElement payload)
    {
        var args = new Payload(payload, Action);
        _ = args.RequiredString("action");
        var pid = args.RequiredInt("pid", 1, int.MaxValue);
        var ticks = args.RequiredString("ticks");
        var path = args.RequiredString("path");
        var role = args.RequiredString("role");
        args.RejectUnknown();
        if (data.Instance is not { Length: 23 } name ||
            !Regex.IsMatch(name, @"\Ae3ownedstop[a-f0-9]{12}\z") || !OwnedStopAcceptance.IsPinned(data, instance) ||
            pid != instance.Pid || !long.TryParse(ticks, System.Globalization.CultureInfo.InvariantCulture, out var start) ||
            start != instance.Start.UtcTicks)
            throw new IOException("The native readback requires the exact disposable owned-stop generation.");

        var leaf = Path.GetFileName(path);
        var parent = Path.GetDirectoryName(path);
        var allowed = role switch
        {
            "publication" => PathIdentity.Comparer.Equals(parent, Path.Combine(@"C:\SwAgentSpikes", name + "-set-output")) &&
                leaf == "first.sldprt",
            "checkpoint" => IsCheckpoint(data, parent, leaf),
            _ => false,
        };
        if (!allowed || !PathIdentity.Comparer.Equals(path, WritePreflight.ResolveDeclaredPath(path, "Owned-stop native readback")))
            throw new IOException("The native readback path is not an exact publication or checkpoint in the disposable fixture.");
        return new JsonObject
        {
            ["path"] = path,
            ["fingerprint"] = JsonSerializer.SerializeToNode(LivePartWritePreflight.ReadFile(path), AgentWritePreflight.Wire),
        };
    }

    private static bool IsCheckpoint(DataRoot data, string? parent, string leaf)
    {
        if (parent is null || Path.GetFileName(parent) is not { } checkpoint ||
            !Regex.IsMatch(checkpoint, @"\Acheckpoint-[0-9a-f]{32}\z") || leaf != checkpoint + ".sldprt" ||
            Path.GetDirectoryName(parent) is not { } change ||
            !Regex.IsMatch(Path.GetFileName(change), @"\Ac_[0-9A-HJKMNP-TV-Z]{26}\z"))
            return false;
        return PathIdentity.Comparer.Equals(Path.GetDirectoryName(change), Path.Combine(data.Root, "backups"));
    }
}
#endif
