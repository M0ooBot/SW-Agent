#if HOLD_OFF_PROBE && CREATED_PART_WRITE_CANDIDATE && FIRST_SAVE_WRITE_CANDIDATE
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static partial class CreatedPartWrite
{
    /// <summary>Uses two receipt-owned disposable part windows to measure first-save title reuse.</summary>
    internal static JsonObject ReadFirstSaveTitleCollision(AttachedInstance instance, DataRoot data, JsonElement payload,
        Func<bool> holding, CancellationToken cancel)
    {
        var args = new Payload(payload, "firstSaveTitleCollision");
        var action = args.OptionalChoice("firstSaveTitleCollision", "sample", "origin", "reuse", "sample", "focus-decoy", "close-saved");
        var generation = new InstanceRef(instance.Pid, instance.Started);
        if (action == "origin")
        {
            var creation = args.RequiredString("creationChangeId");
            var lease = Guid.ParseExact(args.RequiredString("creationLease"), "D");
            args.RejectUnknown();
            var creationScope = new CreatedPartWriteScope(generation, creation, lease);
            var originApp = CheckInstance(creationScope, instance);
            return WithOwned(originApp, creationScope, lease, (_, model) =>
            {
                using var ui = new UiDocumentScope();
                var identity = ui.Identify(model);
                var sample = ReadFirstSaveSample(model, cancel);
                if (!holding() || !sample.Dirty || ui.Active(originApp) != identity ||
                    !ui.Inventory(originApp).SequenceEqual([identity]) ||
                    !LivePartDimension.SameValue(CreatedPartProbe.SketchLength(model, "FirstSketch"), .020) ||
                    !LivePartDimension.SameValue(CreatedPartProbe.SketchLength(model, "LaterSketch"), .035))
                    throw new IOException("The exact initial disposable 20/35 mm part could not be measured.");
                return JsonSerializer.SerializeToNode(Measure(model, identity, sample, null), JsonSerializerOptions.Web)!.AsObject();
            });
        }
        var original = args.RequiredString("originalChangeId");
        var targetChange = args.RequiredString("targetChangeId");
        var targetToken = Guid.ParseExact(args.RequiredString("targetLease"), "D");
        var decoyChange = args.RequiredString("decoyChangeId");
        var decoyToken = Guid.ParseExact(args.RequiredString("decoyLease"), "D");
        args.RejectUnknown();
        if (!new[] { original, targetChange, decoyChange }.All(id => id.Length == 28 &&
            id.StartsWith("c_", StringComparison.Ordinal) && id.Skip(2).All(char.IsAsciiLetterOrDigit)))
            throw new IOException("The original and both current disposable leases must name exact change IDs.");
        if (_firstSaveLeases?.TryGetValue(targetToken, out var targetLease) != true ||
            targetLease is null || targetLease.Instance != generation || targetLease.ChangeId != targetChange)
            throw new IOException("The exact first-save window lease is unavailable.");
        using var ledger = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data.ChangesDir, original + ".json")));
        var approved = FirstSaveWriteRequest.Parse(ledger.RootElement.GetProperty("approval"));
        var scope = approved.Plan.Scope;
        var folder = scope.Edit.OutputFolder;
        const string prefix = "disposable-output-";
        var folderName = Path.GetFileName(folder);
        if (approved.ChangeId != original || scope.Direction != FirstSaveDirection.Save || scope.Instance != generation ||
            scope.Edit.Overwrite || !PathIdentity.Comparer.Equals(Path.GetDirectoryName(folder), @"C:\SwAgentSpikes\first-save-title-collision") ||
            !folderName.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(folderName[prefix.Length..], "N", out _) ||
            ledger.RootElement.GetProperty("outcome").GetString() != "ok")
            throw new IOException("The title collision test requires a successful vacant first save in the exact fixture namespace.");
        var app = (ISldWorks)instance.App;
        if (action == "close-saved")
        {
            using var history = ClosedFileSetRecovery.OpenGroup(data, original);
            using var manifest = history.OpenForBackup(FirstSaveManifest);
            if (manifest.State.Length > 16_384 || manifest.State.Sha256 !=
                ledger.RootElement.GetProperty("report").GetProperty("manifestSha256").GetString())
                throw new IOException("The exact original first-save manifest changed.");
            var archive = JsonSerializer.Deserialize<FirstSaveArchive>(
                File.ReadAllBytes(Path.Combine(history.Path, FirstSaveManifest)), JsonSerializerOptions.Web);
            if (archive is null || archive.ChangeId != original || archive.Destination != scope.Edit.Destination ||
                targetLease.Direction != FirstSaveDirection.RestoreSaved)
                throw new IOException("The final returned saved fixture is unavailable.");
            using var ui = new UiDocumentScope();
            return LivePartState.WithLive(app, archive.Destination, model =>
            {
                var identity = ui.Identify(model);
                var state = ReadFirstSaveSample(model, cancel);
                if (!holding() || !MatchesFirstSavePointer(model, targetLease.Pointer) || ui.Active(app) != identity ||
                    !ui.Inventory(app).SequenceEqual([identity]) || state.Dirty || state.Content != archive.OriginalContent ||
                    LivePartWritePreflight.ReadFile(archive.Destination) != archive.SavedDisk)
                    throw new IOException("The exact recovered clean disposable part differs from the original native receipt.");
                CloseExact(app, ui, identity, []);
                if (ui.Inventory(app).Length != 0 || LivePartWritePreflight.ReadFile(archive.Destination) != archive.SavedDisk)
                    throw new IOException("The exact archived saved fixture did not close cleanly.");
                return new JsonObject { ["closed"] = true };
            });
        }
        var decoyScope = new CreatedPartWriteScope(generation, decoyChange, decoyToken);
        return WithOwned(app, decoyScope, decoyToken, (_, decoy) =>
        {
            using var ui = new UiDocumentScope();
            var models = ComObjects.AsArray(app.GetDocuments());
            try
            {
                var target = models.OfType<ModelDoc2>().SingleOrDefault(model => MatchesFirstSavePointer(model, targetLease.Pointer));
                var decoyIdentity = ui.Identify(decoy);
                if (target is not PartDoc || !target.Visible || target.IsOpenedReadOnly() || models.Length != 2 ||
                    decoyIdentity.Path.Length != 0 || decoy.IsOpenedReadOnly())
                    throw new IOException("The exact two visible disposable fixtures are unavailable.");
                var targetIdentity = ui.Identify(target);
                if (targetIdentity == decoyIdentity ||
                    !ui.Inventory(app).ToHashSet().SetEquals([targetIdentity, decoyIdentity]))
                    throw new IOException("The title collision fixture acquired an unrelated window.");
                var expectedTargetPath = targetLease.Direction == FirstSaveDirection.RestoreUntitled ? "" : scope.Edit.Destination;
                if (!PathIdentity.Comparer.Equals(targetIdentity.Path, expectedTargetPath))
                    throw new IOException("The exact first-save lease no longer has its expected path.");
                var bystander = ReadFirstSaveSample(decoy, cancel);
                if (!bystander.Dirty || !LivePartDimension.SameValue(CreatedPartProbe.SketchLength(decoy, "FirstSketch"), .011))
                    throw new IOException("The exact dirty 11 mm collision decoy changed.");
                var before = ReadFirstSaveSample(target, cancel);
                var disk = targetIdentity.Path.Length == 0 ? null : LivePartWritePreflight.ReadFile(targetIdentity.Path);
                if (action == "reuse")
                {
                    if (!holding() || ui.Active(app) != decoyIdentity || targetChange != original ||
                        targetLease.Direction != FirstSaveDirection.Save || before.Dirty ||
                        !decoy.SetTitle2(scope.Edit.Title))
                        throw new IOException("The native title could not be assigned to the exact disposable decoy.");
                    var renamed = ui.Identify(decoy);
                    if (renamed.Identity != decoyIdentity.Identity || renamed.Path.Length != 0 ||
                        !string.Equals(renamed.Title, scope.Edit.Title, StringComparison.Ordinal))
                        throw new IOException("SOLIDWORKS did not retain the exact decoy under the original title.");
                    decoyIdentity = renamed;
                    Focus(target, targetIdentity);
                }
                else if (!string.Equals(decoyIdentity.Title, scope.Edit.Title, StringComparison.Ordinal) ||
                    ui.Active(app) != targetIdentity)
                    throw new IOException("The title collision or active first-save target changed.");
                if (action == "focus-decoy")
                    Focus(decoy, decoyIdentity);
                if (!ui.Inventory(app).ToHashSet().SetEquals([targetIdentity, decoyIdentity]) ||
                    ReadFirstSaveSample(decoy, cancel) != bystander || ReadFirstSaveSample(target, cancel) != before ||
                    disk is not null && LivePartWritePreflight.ReadFile(targetIdentity.Path) != disk)
                    throw new IOException("A first-save title witness changed while observing the exact pair.");
                return JsonSerializer.SerializeToNode(new
                {
                    OriginalTitle = scope.Edit.Title,
                    Target = Measure(target, targetIdentity, before, disk),
                    Bystander = Measure(decoy, decoyIdentity, bystander, null),
                }, JsonSerializerOptions.Web)!.AsObject();

                void Focus(ModelDoc2 model, UiDocument identity)
                {
                    if (!holding())
                        throw new IOException("The exact title collision fixture lost held input.");
                    ResolveCloseTitle(Inventory(app, ui), identity);
                    int error = 0;
                    var active = app.ActivateDoc3(model.GetTitle(), false,
                        (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
                    try
                    {
                        if (active is not ModelDoc2 document || ui.Identify(document) != identity || error != 0)
                            throw new IOException("The disposable fixture did not reactivate by exact identity.");
                    }
                    finally { ComObjects.Release(active); }
                }
            }
            finally
            {
                foreach (var model in models)
                    ComObjects.Release(model);
            }
        });
    }

    private static object Measure(ModelDoc2 model, UiDocument identity, Sampled state, WriteFileState? disk)
    {
        var pointer = Marshal.GetIUnknownForObject(model);
        var view = model.IActiveView;
        try
        {
            var hwnd = view?.GetViewHWndx64() ?? 0;
            if (hwnd == 0)
                throw new IOException("The exact disposable part viewport is unavailable.");
            return new { identity.Title, identity.Path, IUnknown = pointer.ToInt64(), View = hwnd, state, disk };
        }
        finally
        {
            ComObjects.Release(view);
            Marshal.Release(pointer);
        }
    }
}
#endif
