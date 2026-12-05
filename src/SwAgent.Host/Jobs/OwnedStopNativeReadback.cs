#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Files;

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
        var change = args.RequiredString("changeId");
        var digest = args.RequiredString("sha256");
        args.RejectUnknown();
        if (!Regex.IsMatch(change, @"\Ac_[0-9A-HJKMNP-TV-Z]{26}\z") ||
            !Regex.IsMatch(digest, @"\A[0-9A-Fa-f]{64}\z"))
            throw new IOException("The native readback requires an exact worker change and SHA-256.");
        if (data.Instance is not { Length: 23 } name ||
            !Regex.IsMatch(name, @"\Ae3ownedstop[a-f0-9]{12}\z") || !OwnedStopAcceptance.IsPinned(data, instance) ||
            pid != instance.Pid || !long.TryParse(ticks, System.Globalization.CultureInfo.InvariantCulture, out var start) ||
            start != instance.Start.UtcTicks)
            throw new IOException("The native readback requires the exact disposable owned-stop generation.");

        var leaf = Path.GetFileName(path);
        var parent = Path.GetDirectoryName(path);
        var backupRoot = Path.Combine(data.Root, "backups", change);
        var allowed = role switch
        {
            "publication" => PathIdentity.Comparer.Equals(parent, Path.Combine(@"C:\SwAgentSpikes", name + "-set-output")) &&
                leaf == "first.sldprt",
            "checkpoint" => IsCheckpoint(backupRoot, parent, leaf),
            _ => false,
        };
        if (!allowed || parent is null ||
            !PathIdentity.Comparer.Equals(path, WritePreflight.ResolveDeclaredPath(path, "Owned-stop native readback")))
            throw new IOException("The native readback path is not an exact publication or checkpoint in the disposable fixture.");

        using var directory = OutputDirectory.Pin(parent, FileObjectIdentity.ReadDirectory(parent));
        WriteFileState fingerprint;
        if (role == "publication")
        {
            using var backup = OutputDirectory.Pin(backupRoot, FileObjectIdentity.ReadDirectory(backupRoot));
            using var progress = backup.OpenForBackup("agent-first-save-set.json", 1_048_576);
            using var written = progress.Read(stream => JsonDocument.Parse(stream));
            var proof = written.RootElement;
            if (proof.GetProperty("changeId").GetString() != change)
                throw new IOException("Durable save progress does not match the exact published fixture.");
            var file = proof.GetProperty("files").EnumerateArray().Single(item =>
                PathIdentity.Comparer.Equals(item.GetProperty("destination").GetString(), path));
            var expected = file.GetProperty("nativeFile").Deserialize<WriteFileState>(AgentWritePreflight.Wire);
            if (file.GetProperty("status").GetString() != "saved" || !file.GetProperty("verified").GetBoolean() ||
                expected is not { Length: > 0 } || !StringComparer.OrdinalIgnoreCase.Equals(digest, expected.Sha256))
                throw new IOException("Durable save progress does not contain the verified publication fingerprint.");
            using var identityPin = directory.PinAgainstReplacement(leaf, out var identity);
            if (StepOutputInventory.Wire(identity) != expected.Identity)
                throw new IOException("The published file no longer has its original worker-attested identity.");
            using var published = directory.OpenForBackup(leaf, expected.Length);
            fingerprint = NativeState(published);
            if (fingerprint != expected)
                throw new IOException("The published file no longer matches its worker-attested fingerprint.");
        }
        else
        {
            using var manifest = directory.OpenForBackup("checkpoint.json", 1_048_576);
            using var proof = manifest.Read(stream => JsonDocument.Parse(stream));
            var expected = proof.RootElement;
            if (!PathIdentity.Comparer.Equals(expected.GetProperty("copyPath").GetString(), path) ||
                expected.GetProperty("artifactRef").GetString() is not { Length: > 0 } ||
                !StringComparer.OrdinalIgnoreCase.Equals(expected.GetProperty("sha256").GetString(), digest))
                throw new IOException("The pinned manifest does not attest the exact private checkpoint and hash.");
            // The checkpoint record attests a digest, not a retained file ID or length.
            using var saved = directory.OpenForBackup(leaf, 256 * 1024 * 1024);
            fingerprint = NativeState(saved);
            if (fingerprint.Length <= 0 || !StringComparer.OrdinalIgnoreCase.Equals(fingerprint.Sha256, digest))
                throw new IOException("The pinned checkpoint no longer matches its worker-attested digest.");
        }
        return new JsonObject
        {
            ["path"] = path,
            ["fingerprint"] = JsonSerializer.SerializeToNode(fingerprint, AgentWritePreflight.Wire),
        };
    }

    private static WriteFileState NativeState(OutputDirectory.OutputFile file) =>
        new(StepOutputInventory.Wire(file.State.Identity), file.State.Length, file.State.Sha256);

    private static bool IsCheckpoint(string backupRoot, string? parent, string leaf) =>
        parent is not null && Path.GetFileName(parent) is { } checkpoint &&
        Regex.IsMatch(checkpoint, @"\Acheckpoint-[0-9a-f]{32}\z") && leaf == checkpoint + ".sldprt" &&
        PathIdentity.Comparer.Equals(Path.GetDirectoryName(parent), backupRoot);
}
#endif
