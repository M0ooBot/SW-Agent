#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class PairedStandaloneProbe
{
    private const string Dimension = "D1@Boss-Extrude1";
    [ThreadStatic] private static ArmedPair? armedPair;

    private sealed record ArmedPair(string First, string Second, bool HardLoss);

    internal static JsonObject Inspect(ISldWorks app, Guid folderId, CancellationToken cancel)
    {
        var folder = FixtureDirectory(folderId);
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
                using var state = LivePartState.Capture(model, Dimension, cancel, compareStrict: true);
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

    internal static JsonObject RehearseReload(ISldWorks app, Guid folderId, bool stopAfterFirst, HiddenDoc<ModelDoc2> hidden,
        WorkerJournal journal, Func<bool> holding, CancellationToken cancel)
    {
        var before = Inspect(app, folderId, cancel);
        var rows = before["parts"]!.AsArray();
        if (rows.Any(row => row!["dirty"]!.GetValue<bool>() || !LivePartDimension.SameValue(row["metres"]!.GetValue<double>(), .020) ||
            row["view"]!.GetValue<long>() == 0))
            throw new IOException("The rehearsal requires both exact clean 20 mm fixture windows.");
        var paths = rows.Select(row => row!["path"]!.GetValue<string>()).ToArray();
        foreach (var path in paths)
            UndoProbeJob.RequirePreparedPath(app, path);
        using var ui = new UiDocumentScope();
        var initial = ui.Inventory(app);
        var active = ui.Active(app) ?? throw new IOException("The rehearsal did not bind the original active part.");
        var disk = paths.Select(LivePartWritePreflight.ReadFile).ToArray();
        var folder = FixtureDirectory(folderId);
        using var fixture = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
        using var archives = fixture.CreateChild("paired-reload-" + Guid.NewGuid().ToString("N"));
        var savedArchives = new OutputFileState?[2];
        using var first = CaptureBaseline(0);
        using var second = CaptureBaseline(1);
        LivePartState[] baseline = [first, second];
        double[] next = [.022, .023];
        var changed = 0;
        var restored = new JsonArray();
        JsonObject? edited = null;
        try
        {
            for (var i = 0; i < (stopAfterFirst ? 1 : paths.Length); ++i)
            {
                var member = i;
                RequireCurrent();
                LivePartState.WithLive(app, paths[member], model =>
                {
                    RequirePart(model, member, dirty: false, .020, exact: true);
                    var edit = new LivePartDimensionEdit(paths[member], Dimension, next[member]);
                    var runtime = new LivePartKitRuntime(app, model, edit, CallerContext.Windows, journal,
                        () => RequirePart(model, member, dirty: false, .020, exact: true), RequireCurrent, _ => { }, cancel);
                    changed = member + 1;
                    runtime.EditOpenPart(SwPath.From(paths[member], CallerContext.Windows), editor =>
                    {
                        using var batch = runtime.BeginBatch(editor);
                        runtime.SetDrivingDimension(editor, Dimension, next[member]);
                    });
                    runtime.RequireComplete();
                    RequirePart(model, member, dirty: true, next[member], exact: false);
                    return 0;
                });
            }
            edited = Inspect(app, folderId, cancel);
            for (var i = changed - 1; i >= 0; --i)
            {
                var member = i;
                RequireCurrent();
                var status = LivePartState.WithLive(app, paths[member], model =>
                {
                    RequirePart(model, member, dirty: true, next[member], exact: false);
                    var extension = model.Extension;
                    try
                    {
                        RequireCurrent();
                        return extension.ReloadOrReplace(false, paths[member], true, true);
                    }
                    finally { ComObjects.Release(extension); }
                });
                restored.Add(new JsonObject { ["path"] = paths[member], ["nativeStatus"] = status });
                if (status != 0)
                    throw new IOException("The exact standalone reload did not report success.");
                RequireCurrent();
                LivePartState.WithLive(app, paths[member], model =>
                {
                    RequirePart(model, member, dirty: false, .020, exact: true);
                    return 0;
                });
            }
            var after = Inspect(app, folderId, cancel);
            if (stopAfterFirst && !JsonNode.DeepEquals(rows[1], after["parts"]![1]))
                throw new IOException("The member outside the applied subset changed during compensation.");
            return new JsonObject
            {
                ["verified"] = true, ["before"] = before, ["edited"] = edited, ["after"] = after,
                ["reloads"] = restored, ["backupDirectory"] = archives.Path,
            };
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return new JsonObject
            {
                ["verified"] = false, ["before"] = before, ["edited"] = edited, ["failure"] = error.Message,
                ["attempted"] = changed, ["reloads"] = restored, ["backupDirectory"] = archives.Path,
            };
        }

        LivePartState CaptureBaseline(int member)
        {
            RequireCurrent();
            var leaf = BaselineLeaf(member);
            var destination = Path.Combine(archives.Path, leaf);
            ClosedPartSnapshot.Copy(paths[member], destination);
            using var archive = archives.OpenForBackup(leaf);
            if (archive.State.Sha256 != disk[member].Sha256 || archive.State.Length != disk[member].Length ||
                StepOutputInventory.Wire(archive.State.Identity) == disk[member].Identity)
                throw new IOException("The standalone rehearsal could not seal a distinct saved archive.");
            var live = LivePartState.WithLive(app, paths[member], model => LivePartState.Capture(model, Dimension, cancel, compareStrict: true));
            try
            {
                hidden.With(destination, copy =>
                {
                    using var saved = LivePartState.Capture(copy, Dimension, cancel, compareStrict: true);
                    if (saved.Dirty || !live.SameModel(saved, (PartDoc)copy))
                        throw new IOException("The clean fixture does not match the independently reopened saved state.");
                    return 0;
                }, cancel, allowedOpenWarnings: 0);
                savedArchives[member] = archive.State;
                RequireCurrent();
                return live;
            }
            catch
            {
                live.Dispose();
                throw;
            }
        }

        void RequireCurrent()
        {
            cancel.ThrowIfCancellationRequested();
            if (!holding() || ui.Active(app) != active || !ui.Inventory(app).ToHashSet().SetEquals(initial) ||
                !paths.Select(LivePartWritePreflight.ReadFile).SequenceEqual(disk))
                throw new IOException("The exact held pair, active part or original saved state changed.");
            for (var i = 0; i < savedArchives.Length; i++)
            {
                if (savedArchives[i] is not { } expected)
                    continue;
                using var pinned = archives.OpenForBackup(BaselineLeaf(i));
                if (pinned.State != expected)
                    throw new IOException("A separately verified standalone archive changed.");
            }
        }

        void RequirePart(ModelDoc2 model, int member, bool dirty, double value, bool exact)
        {
            _ = UndoProbeJob.ActOnPrepared(app, paths[member], model, static () => true);
            using var state = LivePartState.Capture(model, Dimension, cancel, compareStrict: true);
            if (state.Dirty != dirty || !LivePartDimension.SameValue(state.Metres, value) ||
                (exact ? !baseline[member].SameModel(state, (PartDoc)model) :
                    !baseline[member].SameContent(state, disregardDrivingDimension: true) ||
                    !baseline[member].SameStructure(state) || !baseline[member].GeometryChanged((PartDoc)model)))
                throw new IOException("The standalone rehearsal cannot attribute the candidate state to the exact dimension.");
        }
    }

    internal static JsonObject ArmFirstMemberFailure(ISldWorks app, Guid folderId, bool hardLoss, CancellationToken cancel)
    {
        var parts = Inspect(app, folderId, cancel)["parts"]!.AsArray();
        if (armedPair is not null || parts.Any(row => row!["dirty"]!.GetValue<bool>() ||
                !LivePartDimension.SameValue(row["metres"]!.GetValue<double>(), .020)))
            throw new IOException("The exact clean disposable pair could not arm the first-member fault.");
        var paths = parts.Select(row => row!["path"]!.GetValue<string>()).ToArray();
        foreach (var path in paths)
            UndoProbeJob.RequirePreparedPath(app, path);
        armedPair = new(paths[0], paths[1], hardLoss);
        return new JsonObject { ["armed"] = true, ["workerPid"] = System.Environment.ProcessId };
    }

    internal static void FailAfterFirstMember(ISldWorks app, PairedStandaloneWriteRequest request, int member)
    {
        if (member != 0 || request.Plan.Scope.PriorChangeId is not null || armedPair is not { } armed ||
            request.Plan.Scope.Edit.First.Target != armed.First || request.Plan.Scope.Edit.Second.Target != armed.Second)
            return;
        armedPair = null;
        UndoProbeJob.RequirePreparedPath(app, armed.First);
        UndoProbeJob.RequirePreparedPath(app, armed.Second);
        if (LivePartWritePreflight.ReadFile(armed.First) != request.Plan.Current[0].Disk ||
            LivePartWritePreflight.ReadFile(armed.Second) != request.Plan.Current[1].Disk)
            throw new IOException("The exact test-owned saved pair changed before the scoped fault.");
        if (armed.HardLoss)
        {
            using var worker = System.Diagnostics.Process.GetCurrentProcess();
            worker.Kill();
        }
        throw new IOException("Injected disposable paired edit interruption after exactly one verified member.");
    }

    private static string FixtureDirectory(Guid folderId) =>
        Path.Combine(@"C:\SwAgentSpikes\fixtures", $"phaseD-undo-{folderId:N}");

    private static string BaselineLeaf(int member) => $"baseline-{member}.SLDPRT";
}
#endif
