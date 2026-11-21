using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;

namespace SwAgent.Host.Jobs;

internal static class OpenPartVersionRead
{
    internal static JsonObject Route(string path, AttachedInstance instance, CancellationToken cancel)
    {
        var ownership = WriteOwnership.Capture(instance, cancel);
        var state = DocumentWritePreflight.Classify([path], instance.Pid, ownership.Instances, ownership.Problems).Single();
        if (ownership.Problems.Length != 0 ||
            state.State is not (DocumentWritePreflight.State.Closed or DocumentWritePreflight.State.Visible) ||
            state.State == DocumentWritePreflight.State.Visible && !PathIdentity.Comparer.Equals(state.SavedPath, path))
            throw new IOException($"Could not establish the exact standalone version target. Observed {state.Display}.");
        return new JsonObject
        {
            ["summary"] = "Verified ownership of the native version target.",
            ["openTarget"] = state.State == DocumentWritePreflight.State.Visible,
        };
    }

    internal static void RequireActive(ISldWorks app, string path)
    {
        using var ui = new UiDocumentScope();
        LivePartState.WithLive(app, path, model =>
        {
            if (ui.Active(app) != ui.Identify(model))
                throw new IOException("The exact open version target must already be the active part.");
            return 0;
        });
    }

    internal static JsonObject Report(string path, WriteFileState disk, NativePartVersion version, bool dryRun) => new()
    {
        ["summary"] = version.IsCurrent ? "The open part already has the current saved version." : "Planned the standalone open part version upgrade.",
        ["target"] = path,
        ["openTarget"] = true,
        ["savedVersion"] = version.Saved,
        ["writerVersion"] = version.Latest,
        ["savedSha256"] = disk.Sha256,
        ["savedFileIdentity"] = JsonSerializer.SerializeToNode(disk.Identity, JsonSerializerOptions.Web),
        ["dryRun"] = dryRun,
        ["skipped"] = version.IsCurrent,
    };
}
