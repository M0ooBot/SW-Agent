#if HOLD_OFF_PROBE && CREATED_PART_WRITE_CANDIDATE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class CreatedPartWrite
{
    [ThreadStatic] private static FirstSaveControl? _firstSaveControl;

    /// <summary>Tests one deliberate SaveAs against a reserved private output, leaving the owned part open.</summary>
    internal static JsonObject FirstSaveProbe(AttachedInstance instance, JsonElement payload, Func<bool> isHolding,
        CancellationToken cancel)
    {
        var args = new Payload(payload, "createdPartProbe");
        var mode = args.OptionalChoice("firstSave", "reserved", "reserved", "vacant", "roundTrip");
        var changeId = args.RequiredString("changeId");
        var lease = Guid.ParseExact(args.RequiredString("lease"), "D");
        args.RejectUnknown();
        if (!isHolding())
            throw new IOException("The disposable first-save trial requires the active SolidWorks input hold.");
        var scope = new CreatedPartWriteScope(new(instance.Pid, instance.Started), changeId, lease);
        var app = CheckInstance(scope, instance);
        if (mode == "roundTrip")
            return FirstSaveRoundTrip(app, scope, lease, isHolding, cancel);
        return WithOwned(app, scope, lease, (ownership, model) =>
        {
            using var ui = new UiDocumentScope();
            var source = ui.Identify(model);
            if (ui.Active(app) != source || InteractivePrecheck.FindBusy(app, instance.Pid) is not null)
                throw new IOException("The first-save fixture must be the exact active, idle untitled part.");
            var before = ReadWindowState(app, ui);
            var bystanders = before.Where(item => item.Document.Identity != source.Identity).ToArray();
            var folder = Path.Combine(@"C:\SwAgentSpikes", "first-save-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            using var directory = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
            var outputLeaf = Path.GetFileName(folder) + ".SLDPRT";
            const string backupLeaf = "live-before-first-save.SLDPRT";
            var output = Path.Combine(folder, outputLeaf);
            var backup = Path.Combine(folder, backupLeaf);
            WriteFileState? reservation = null;
            if (mode == "reserved")
            {
                // A native baseline is the private reservation, so the proof can distinguish
                // SaveAs updating its bytes from SolidWorks merely adopting an existing path.
                SaveCopy(model, output);
                reservation = ReadFile(directory, outputLeaf);
            }
            cancel.ThrowIfCancellationRequested();
            CreatedPartProbe.AddSketch(model, "FirstSaveSketch", 0.027);
            var approved = Sample(model, cancel);
            SaveCopy(model, backup);
            var backupState = ReadFile(directory, backupLeaf);
            if (ui.Identify(model) != source || Sample(model, cancel) != approved || !approved.Dirty ||
                !SameWindowState(bystanders, ReadWindowState(app, ui).Where(item => item.Document.Identity != source.Identity)))
                throw new IOException("The private native captures changed the first-save fixture or a bystander.");

            var reservedIdentity = reservation is null ? (FileObjectIdentity?)null : ClosedStepAct.Identity(reservation.Identity);
            using var targetPin = reservedIdentity is { } expected
                ? directory.PinForInPlaceEdit(outputLeaf, expected)
                : null;
            if (reservation is not null ? ReadFile(directory, outputLeaf) != reservation : directory.Find(outputLeaf) is not null)
                throw new IOException("The exact private reservation changed before SaveAs.");

            var state = model.Extension;
            int errors = 0, warnings = 0;
            bool saved;
            try
            {
                if (!isHolding())
                    throw new IOException("The first-save input hold ended before writing.");
                saved = state.SaveAs3(output, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null,
                    ref errors, ref warnings);
            }
            finally { ComObjects.Release(state); }

            var remap = ui.Identify(model);
            var actual = Sample(model, cancel);
            var outputState = directory.Find(outputLeaf) is null ? null : ReadSharedOutput(directory, outputLeaf);
            var sameIdentity = source.Identity == remap.Identity && ownership.Matches(model);
            var sameBystanders = SameWindowState(bystanders,
                ReadWindowState(app, ui).Where(item => item.Document.Identity != remap.Identity));
            if (!sameIdentity || !sameBystanders || ReadFile(directory, backupLeaf) != backupState)
                throw new IOException("The first-save diagnostic lost its exact source, backup or bystander evidence.");
            var passed = saved && errors == 0 && warnings == 0 && outputState is not null && !actual.Dirty &&
                sameIdentity && ui.Active(app) == remap && string.Equals(output, remap.Path, StringComparison.OrdinalIgnoreCase) &&
                actual.Content == approved.Content && (reservation is null ||
                    outputState.Identity == reservation.Identity && outputState.Sha256 != reservation.Sha256);
            if (passed && mode == "vacant")
                _firstSaveControl = new(scope, lease, folder, directory.Identity, outputState!, backupState, approved.Content);
            return JsonSerializer.SerializeToNode(new
            {
                mode, passed, saved, errors, warnings, outputFolder = folder, output, backup, backupState,
                source, remap, sameIdentity, sameBystanders, approved, actual, reservation, outputState,
            }, JsonSerializerOptions.Web)!.AsObject();
        });
    }

    private static JsonObject FirstSaveRoundTrip(ISldWorks app, CreatedPartWriteScope scope, Guid lease, Func<bool> isHolding,
        CancellationToken cancel)
    {
        if (_firstSaveControl is not { } proof || proof.Scope != scope || proof.Lease != lease ||
            _leases is null || !_leases.TryGetValue(lease, out var owner))
            throw new IOException("The exact same-worker successful vacant first-save control is required.");
        using var ui = new UiDocumentScope();
        using var root = OutputDirectory.Pin(proof.Folder, proof.Directory);
        using var escrow = root.CreateChild("saved-escrow");
        var outputLeaf = Path.GetFileName(proof.Folder) + ".SLDPRT";
        const string backupLeaf = "live-before-first-save.SLDPRT";
        const string templateLeaf = "restore-untitled.PRTDOT";
        const string laterLeaf = "live-after-first-save.SLDPRT";
        var output = Path.Combine(root.Path, outputLeaf);
        var template = Path.Combine(root.Path, templateLeaf);
        var initial = Inventory(app, ui);
        var windows = ReadWindowState(app, ui);
        var current = app.GetOpenDocumentByName(output);
        var stage = "checking exact saved fixture";
        try
        {
            if (current is not ModelDoc2 model || !owner.Matches(model) || ui.Active(app) != ui.Identify(model) ||
                Sample(model, cancel) is not { Dirty: false } saved || saved.Content != proof.Content ||
                ReadSharedOutput(root, outputLeaf) != proof.Output || ReadFile(root, backupLeaf) != proof.Backup)
                throw new IOException("The exact saved first-save fixture or its retained backup changed.");
            var savedDoc = ui.Identify(model);
            var bystanders = windows.Where(item => item.Document.Identity != savedDoc.Identity).ToArray();
            RequireHold();
            stage = "capturing later live edit";
            CreatedPartProbe.AddSketch(model, "AfterFirstSaveSketch", 0.041);
            var displaced = Sample(model, cancel);
            if (!displaced.Dirty || ReadSharedOutput(root, outputLeaf) != proof.Output)
                throw new IOException("The later 41 mm sketch was not left only in memory.");
            SaveCopy(model, Path.Combine(root.Path, laterLeaf));
            var laterState = ReadFile(root, laterLeaf);
            UsePrivate(backupLeaf, proof.Content, copy => SaveCopy(copy, template));
            UsePrivate(laterLeaf, displaced.Content, _ => { });
            var templateState = ReadFile(root, templateLeaf);
            stage = "rehearsing original untitled recovery";
            RequireHold();
            var rehearsal = OpenNew(app, ui, template, initial);
            try
            {
                if (Sample(rehearsal, cancel).Content != proof.Content)
                    throw new IOException("The original untitled recovery did not rehearse.");
                HeldClose(ui.Identify(rehearsal), initial);
            }
            finally { ComObjects.Release(rehearsal); }
            if (ui.Identify(model) != savedDoc || !owner.Matches(model) || Sample(model, cancel) != displaced ||
                ReadSharedOutput(root, outputLeaf) != proof.Output || ReadFile(root, templateLeaf) != templateState ||
                ReadFile(root, laterLeaf) != laterState || ReadFile(root, backupLeaf) != proof.Backup ||
                !SameWindowState(bystanders, ReadWindowState(app, ui).Where(item => item.Document.Identity != savedDoc.Identity)))
                throw new IOException("The staged files or exact source changed before first-save inverse.");
            var otherDocuments = initial.Where(doc => doc.Identity != savedDoc.Identity).ToArray();
            stage = "closing saved source after verified archive";
            RequireHold();
            _firstSaveControl = null;
            HeldClose(savedDoc, otherDocuments);
            using var savedFile = root.Open(outputLeaf);
            if (new WriteFileState(StepOutputInventory.Wire(savedFile.State.Identity), savedFile.State.Length, savedFile.State.Sha256) != proof.Output)
                throw new IOException("The saved identity changed before moving it into private escrow.");
            stage = "moving saved file to private escrow";
            RequireHold();
            savedFile.MoveNoReplace(escrow, outputLeaf);
            if (root.Find(outputLeaf) is not null || !SameWindowState(bystanders, ReadWindowState(app, ui)))
                throw new IOException("The first-save inverse did not establish the original vacant destination and bystanders.");
            stage = "recovering the original untitled window";
            RequireHold();
            var untitled = OpenNew(app, ui, template, otherDocuments);
            UiDocument recovered;
            Sampled untitledState;
            try
            {
                if (!untitled.GetSaveFlag())
                    untitled.SetSaveFlag();
                recovered = ui.Identify(untitled);
                untitledState = Sample(untitled, cancel);
                if (!untitledState.Dirty || untitledState.Content != proof.Content ||
                    escrow.Find(outputLeaf) != savedFile.State.Identity || !SameWindowState(bystanders,
                        ReadWindowState(app, ui).Where(item => item.Document.Identity != recovered.Identity)))
                    throw new IOException("The first-save inverse did not recover the exact untitled sketch content.");
                HeldClose(recovered, otherDocuments);
            }
            finally { ComObjects.Release(untitled); }

            stage = "returning the exact disk file from escrow";
            RequireHold();
            savedFile.MoveNoReplace(root, outputLeaf);
            savedFile.Dispose();
            if (ReadFile(root, outputLeaf) != proof.Output)
                throw new IOException("Undo-of-restore did not republish the exact saved file identity and bytes.");
            var errors = 0;
            var warnings = 0;
            stage = "reopening the restored saved file";
            RequireHold();
            var reopened = app.OpenDoc6(output, Part, (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                "Default", ref errors, ref warnings);
            try
            {
                if (reopened is not ModelDoc2 restored || errors != 0 || warnings != 0 ||
                    !string.Equals(restored.GetPathName(), output, StringComparison.OrdinalIgnoreCase) ||
                    ui.Active(app) != ui.Identify(restored) || Sample(restored, cancel) is not { Dirty: false } disk ||
                    disk.Content != proof.Content || ReadSharedOutput(root, outputLeaf) != proof.Output)
                    throw new IOException($"Undo-of-restore did not reopen the expected clean saved model ({errors}/{warnings}).");
                using var observer = FileWriteObservation.Arm([output], cancel);
                observer.CaptureBaseline(cancel);
                stage = "replaying and verifying the later 41 mm sketch";
                RequireHold();
                CreatedPartProbe.AddSketch(restored, "AfterFirstSaveSketch", 0.041);
                var redo = Sample(restored, cancel);
                var successor = ui.Identify(restored);
                if (!redo.Dirty || redo.Content != displaced.Content || observer.Verify(cancel).Count != 0 ||
                    ReadSharedOutput(root, outputLeaf) != proof.Output || !SameWindowState(bystanders,
                        ReadWindowState(app, ui).Where(item => item.Document.Identity != successor.Identity)))
                    throw new IOException("Undo-of-restore did not recover the earlier saved bytes and its 41 mm dirty edit.");
                return JsonSerializer.SerializeToNode(new
                {
                    passed = true, proof.Folder, savedDoc, recovered, successor,
                    untitledState, displaced, redo, restoredDisk = proof.Output,
                    observedLaterSketchMetres = CreatedPartProbe.SketchLength(restored, "AfterFirstSaveSketch"),
                    bystandersPreserved = true,
                }, JsonSerializerOptions.Web)!.AsObject();
            }
            finally { ComObjects.Release(reopened); }

            void UsePrivate(string leaf, string content, Action<ModelDoc2> use)
            {
                RequireHold();
                var path = Path.Combine(root.Path, leaf);
                int errors = 0, warnings = 0;
                var opened = app.OpenDoc6(path, Part,
                    (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                    "Default", ref errors, ref warnings);
                try
                {
                    if (opened is not ModelDoc2 copy || errors != 0 || warnings != 0 ||
                        !string.Equals(copy.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"Could not reopen the private native copy ({errors}/{warnings}).");
                    var identity = ui.Identify(copy);
                    if (initial.Any(doc => doc.Identity == identity.Identity) ||
                        !SameInventory(initial.Append(identity), Inventory(app, ui)) || Sample(copy, cancel).Content != content)
                        throw new IOException("The independent native capture did not reopen as its own verified part.");
                    RequireHold();
                    use(copy);
                    HeldClose(ui.Identify(copy), initial);
                }
                finally { ComObjects.Release(opened); }
            }

            void HeldClose(UiDocument candidate, IEnumerable<UiDocument> others)
            {
                RequireHold();
                CloseExact(app, ui, candidate, others);
            }

            void RequireHold()
            {
                cancel.ThrowIfCancellationRequested();
                if (!isHolding())
                    throw new IOException("The first-save input hold ended before the next action.");
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or
            System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            throw new IOException($"First-save control stopped at '{stage}'. Any retained artifacts are under '{proof.Folder}'. " +
                $"Inspect 'saved-escrow' and the live inventory before cleanup. {error.Message}", error);
        }
        finally { ComObjects.Release(current); }
    }

    private sealed record FirstSaveControl(CreatedPartWriteScope Scope, Guid Lease, string Folder, FileObjectIdentity Directory,
        WriteFileState Output, WriteFileState Backup, string Content);

    private static WriteFileState ReadSharedOutput(OutputDirectory directory, string leaf)
    {
        directory.RequireCurrent();
        var byName = LivePartWritePreflight.ReadFile(Path.Combine(directory.Path, leaf));
        if (directory.Find(leaf) != ClosedStepAct.Identity(byName.Identity))
            throw new IOException("The observed output is not the file in the pinned directory.");
        return byName;
    }

    internal static JsonObject CloseFirstSaveControl(AttachedInstance instance, JsonElement payload,
        Func<bool> isHolding, CancellationToken cancel)
    {
        var args = new Payload(payload, "firstSaveCleanup");
        var folderId = args.RequiredString("firstSaveCleanup");
        var expectedDisk = args.RequiredString("diskSha256");
        var expectedLive = args.RequiredString("liveSha256");
        var dirty = args.OptionalBool("dirty", false);
        args.RejectUnknown();
        if (!Guid.TryParseExact(folderId, "N", out _))
            throw new IOException("An exact first-save fixture folder is required.");
        var app = (ISldWorks)instance.App;
        var root = Path.Combine(@"C:\SwAgentSpikes", "first-save-" + folderId);
        using var directory = OutputDirectory.Pin(root, FileObjectIdentity.ReadDirectory(root));
        var outputLeaf = Path.GetFileName(root) + ".SLDPRT";
        var path = Path.Combine(root, outputLeaf);
        var before = ReadSharedOutput(directory, outputLeaf);
        var archiveLeaf = dirty ? "live-after-first-save.SLDPRT" : "live-before-first-save.SLDPRT";
        var archive = Path.Combine(root, archiveLeaf);
        var retained = ReadFile(directory, archiveLeaf);
        using var ui = new UiDocumentScope();
        var initial = Inventory(app, ui);
        var windows = ReadWindowState(app, ui);
        return LivePartState.WithLive(app, path, model =>
        {
            var exact = ui.Identify(model);
            var content = Sample(model, cancel);
            if (content.Dirty != dirty || !isHolding() || before.Sha256 != expectedDisk ||
                content.Content != expectedLive || ReadSharedOutput(directory, outputLeaf) != before)
                throw new IOException("The saved first-save fixture differs from the exact sampled test state.");
            int errors = 0, warnings = 0;
            var opened = app.OpenDoc6(archive, Part,
                (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                "Default", ref errors, ref warnings);
            try
            {
                if (opened is not ModelDoc2 copy || errors != 0 || warnings != 0 ||
                    !string.Equals(copy.GetPathName(), archive, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Could not independently verify the cleanup backup ({errors}/{warnings}).");
                var identity = ui.Identify(copy);
                if (initial.Any(doc => doc.Identity == identity.Identity) ||
                    !SameInventory(initial.Append(identity), Inventory(app, ui)) ||
                    Sample(copy, cancel).Content != expectedLive || !isHolding())
                    throw new IOException("The cleanup backup differs from the exact live fixture.");
                CloseExact(app, ui, identity, initial);
            }
            finally { ComObjects.Release(opened); }
            if (!isHolding() || ui.Identify(model) != exact || Sample(model, cancel) != content ||
                ReadSharedOutput(directory, outputLeaf) != before || ReadFile(directory, archiveLeaf) != retained)
                throw new IOException("The fixture or its backup changed before approved close.");
            var others = initial.Where(doc => doc.Identity != exact.Identity);
            CloseExact(app, ui, exact, others);
            if (ReadFile(directory, outputLeaf) != before ||
                !SameWindowState(windows.Where(doc => doc.Document.Identity != exact.Identity), ReadWindowState(app, ui)))
                throw new IOException("The saved fixture or bystander changed during approved cleanup.");
            return new JsonObject { ["closedFixture"] = true, ["openDocuments"] = app.GetDocumentCount() };
        });
    }
}
#endif
