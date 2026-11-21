#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static class PairedStandaloneProbe
{
    internal static JsonObject Inspect(ISldWorks app, Guid folderId, CancellationToken cancel)
    {
        var folder = Path.Combine(@"C:\SwAgentSpikes\fixtures", $"phaseD-undo-{folderId:N}");
        string[] paths = [Path.Combine(folder, "dimension.SLDPRT"), Path.Combine(folder, "rename.SLDPRT")];
        using var ui = new UiDocumentScope();
        var inventory = ui.Inventory(app);
        if (inventory.Length != 2 || !inventory.Select(model => model.Path).ToHashSet(PathIdentity.Comparer).SetEquals(paths) ||
            ui.Active(app) is not { } active || !inventory.Contains(active))
            throw new IOException("The exact two standalone fixture windows could not be inspected.");
        var disk = paths.Select(LivePartWritePreflight.ReadFile).ToArray();
        if (disk[0].Identity == disk[1].Identity)
            throw new IOException("The two disposable fixture paths refer to the same saved file.");
        var parts = new JsonArray();
        for (var i = 0; i < paths.Length; ++i)
        {
            var path = paths[i];
            var member = LivePartState.WithLive(app, path, model =>
            {
                using var state = LivePartState.Capture(model, "D1@Boss-Extrude1", cancel, compareStrict: true);
                var view = model.IActiveView;
                try
                {
                    return new JsonObject
                    {
                        ["path"] = path,
                        ["view"] = view?.GetViewHWndx64() ?? 0,
                        ["active"] = ui.Identify(model) == active,
                        ["stamp"] = model.GetUpdateStamp(),
                        ["dirty"] = state.Dirty,
                        ["metres"] = state.Metres,
                        ["contentSha256"] = state.NativeContentSha256(),
                        ["disk"] = JsonSerializer.SerializeToNode(disk[i], JsonSerializerOptions.Web),
                    };
                }
                finally { ComObjects.Release(view); }
            });
            parts.Add(member);
        }
        if (ui.Active(app) != active || !ui.Inventory(app).ToHashSet().SetEquals(inventory) ||
            !paths.Select(LivePartWritePreflight.ReadFile).SequenceEqual(disk))
            throw new IOException("The exact paired fixture changed while observing it.");
        return new JsonObject { ["parts"] = parts };
    }
}
#endif
