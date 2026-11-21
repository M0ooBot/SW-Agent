using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Same-worker ownership of visible pathless parts in the experimental creation route.</summary>
internal static partial class CreatedPartWrite
{
    private const int Part = (int)swDocumentTypes_e.swDocPART;
    private const string NativeLeaf = "displaced.SLDPRT";
    private const string TemplateLeaf = "recovery.PRTDOT";
    private const string ManifestLeaf = "created-part-manifest.json";
    [ThreadStatic] private static Dictionary<Guid, Ownership>? _leases;
    [ThreadStatic] private static Dictionary<string, string>? _recoverable;
    [ThreadStatic] private static CreatedPartWritePlan? _pending;

    internal static JsonObject Inspect(CreatedPartWriteScope scope, AttachedInstance instance, DataRoot data, CancellationToken cancel)
    {
        var app = CheckInstance(scope, instance);
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        cancel.ThrowIfCancellationRequested();
        CreatedPartWritePlan plan;
        if (scope.PriorLease is { } lease)
            plan = WithOwned(app, scope, lease, (ownership, doc) =>
            {
                var snapshot = Sample(doc, cancel);
                if (snapshot.BaseFeatures != ownership.BaseFeatures)
                    throw new IOException("The part has changes outside the verified sketch recovery scope.");
                return new CreatedPartWritePlan(scope, Guid.NewGuid(), doc.GetTitle(), snapshot.Dirty,
                    snapshot.Content, snapshot.Stamp);
            });
        else if (scope.PriorChangeId is not null)
            plan = new(scope, Guid.NewGuid(), ReadBackup(data, scope).Title, false);
        else
        {
            var configured = DefaultTemplate(app);
            plan = new(scope, Guid.NewGuid(), Path.GetFileName(configured), false, TemplateFile: configured,
                TemplateState: LivePartWritePreflight.ReadFile(configured));
        }
        _pending = plan;
        return new JsonObject
        {
            ["summary"] = "Observed the approved standalone untitled part scope.",
            [CreatedPartWriteRequest.ApprovalField] = plan.ToJson(),
        };
    }

    internal static JsonObject Run(CreatedPartWriteRequest request, AttachedInstance instance, DataRoot data,
        Action<ChangeBoundary> acknowledge, Action<ModelDoc2> execute, Func<bool> isHolding, CancellationToken cancel)
    {
        if (_pending != request.Plan)
            throw new IOException("The untitled part preflight lease is no longer available. Submit a fresh request.");
        _pending = null;
        var plan = request.Plan;
        var scope = plan.Scope;
        var app = CheckInstance(scope, instance);
        using var context = new UiDocumentScope();
        RequireHolding();
        var initial = Inventory(app, context);
        var bystanders = ReadWindowState(app, context);
        PurgeClosedLeases(app, scope.Instance);
        if (scope.PriorLease is { } lease)
            return WithOwned(app, scope, lease, (ownership, model) => CloseWithBackup(ownership, model));

        var backup = scope.PriorChangeId is not null ? ReadBackup(data, scope) : null;
        var template = backup is null ? DefaultTemplate(app) :
            Path.Combine(data.BackupsDir, scope.PriorChangeId!, TemplateLeaf);
        if (backup is null && (!string.Equals(template, plan.TemplateFile, StringComparison.OrdinalIgnoreCase) ||
            LivePartWritePreflight.ReadFile(template) != plan.TemplateState))
            throw new IOException("The configured default part template changed after preflight.");
        cancel.ThrowIfCancellationRequested();
        acknowledge(ChangeBoundary.Acting);
        RequireHolding();
        // Once this act can open a model, a retry cannot create a second recovery copy.
        if (backup is not null)
            _recoverable!.Remove(scope.PriorChangeId!);
        var opened = OpenNew(app, context, template, initial);
        try
        {
            if (backup is null)
                execute(opened);
            else if (backup.Dirty && !opened.GetSaveFlag())
                opened.SetSaveFlag();
            var expected = context.Identify(opened);
            var after = Inventory(app, context);
            if (expected.Path.Length != 0 || context.Active(app) != expected ||
                !SameInventory(initial, after.Where(doc => doc.Identity != expected.Identity)) ||
                !SameWindowState(bystanders, ReadWindowState(app, context).Where(doc => doc.Document.Identity != expected.Identity)))
                throw new IOException("The created part or another open window changed before verification.");
            acknowledge(ChangeBoundary.Verifying);
            var sample = Sample(opened, cancel);
            if (backup is not null)
            {
                if (sample.Content != backup.Content || sample.BaseFeatures != backup.BaseFeatures || sample.Dirty != backup.Dirty ||
                    ReadBackup(data, scope, requireLease: false) != backup)
                    throw new IOException("The visible untitled part differs from the archived recovery state.");
            }
            else if (LivePartWritePreflight.ReadFile(template) != plan.TemplateState)
                throw new IOException("The configured template changed while SolidWorks created the part.");
            var key = Guid.NewGuid();
            (_leases ??= []).Add(key, new(request.ChangeId, scope.Instance, Marshal.GetIUnknownForObject(opened), sample.BaseFeatures));
            return Receipt(request, expected.Title, key, null);
        }
        finally { ComObjects.Release(opened); }

        JsonObject CloseWithBackup(Ownership ownership, ModelDoc2 model)
        {
            var expected = context.Identify(model);
            var baseline = Sample(model, cancel);
            var unchanged = bystanders.Where(doc => doc.Document.Identity != expected.Identity).ToArray();
            if (plan.Title != expected.Title || plan.Dirty != baseline.Dirty ||
                plan.Content != baseline.Content || plan.Stamp != baseline.Stamp ||
                baseline.BaseFeatures != ownership.BaseFeatures)
                throw new IOException("The approved untitled part changed after preflight.");
            ResolveCloseTitle(initial, expected);
            using var directory = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
            var native = Path.Combine(directory.Path, NativeLeaf);
            var recovery = Path.Combine(directory.Path, TemplateLeaf);
            RequireHolding();
            SaveCopy(model, native);
            if (context.Identify(model) != expected || Sample(model, cancel) != baseline)
                throw new IOException("Capturing the native backup changed the untitled source.");
            var nativeState = ReadFile(directory, NativeLeaf);
            RequireHolding();
            int errors = 0, warnings = 0;
            var privatePart = app.OpenDoc6(native, Part,
                (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                "", ref errors, ref warnings);
            try
            {
                if (privatePart is not ModelDoc2 copy || !copy.Visible ||
                    !string.Equals(copy.GetPathName(), native, StringComparison.OrdinalIgnoreCase) ||
                    errors != 0 || warnings != 0)
                    throw new IOException($"The native capture did not independently reopen with the same content ({errors}/{warnings}).");
                var copyIdentity = context.Identify(copy);
                if (initial.Any(doc => doc.Identity == copyIdentity.Identity) ||
                    !SameInventory(initial.Append(copyIdentity), Inventory(app, context)))
                    throw new IOException("The native capture did not open a distinct private part.");
                if (Sample(copy, cancel).Content != baseline.Content)
                    throw new IOException("The native capture reopened with different content.");
                RequireHolding();
                SaveCopy(copy, recovery);
                ClosePrivate(copy, initial);
            }
            finally { ComObjects.Release(privatePart); }
            var recoveryState = ReadFile(directory, TemplateLeaf);
            RequireHolding();
            var rehearsal = OpenNew(app, context, recovery, initial);
            try
            {
                if (Sample(rehearsal, cancel).Content != baseline.Content)
                    throw new IOException("A new untitled part could not reproduce the displaced content.");
                ClosePrivate(rehearsal, initial);
            }
            finally { ComObjects.Release(rehearsal); }
            var manifest = new Backup(request.ChangeId, request.PlanHash, expected.Title, baseline.Dirty,
                baseline.Content, baseline.BaseFeatures, nativeState, recoveryState);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web);
            AtomicFile.Write(Path.Combine(directory.Path, ManifestLeaf), bytes, flushToDisk: true);
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            RequireBackup(directory, manifest, digest);
            cancel.ThrowIfCancellationRequested();
            acknowledge(ChangeBoundary.Acting);
            if (!ownership.Matches(model) || context.Identify(model) != expected || Sample(model, cancel) != baseline ||
                !SameWindowState(bystanders, ReadWindowState(app, context)))
                throw new IOException("The exact untitled part changed after its recovery was verified.");
            RequireBackup(directory, manifest, digest);
            RequireHolding();
            CloseExact(app, context, expected, initial.Where(doc => doc.Identity != expected.Identity));
            _leases!.Remove(scope.PriorLease!.Value);
            Marshal.Release(ownership.Pointer);
            acknowledge(ChangeBoundary.Verifying);
            if (!SameWindowState(unchanged, ReadWindowState(app, context)))
                throw new IOException("Another window's observed model state changed during the close.");
            RequireBackup(directory, manifest, digest);
            (_recoverable ??= new(StringComparer.Ordinal)).Add(request.ChangeId, digest);
            return Receipt(request, expected.Title, null, digest);
        }

        void RequireHolding()
        {
            cancel.ThrowIfCancellationRequested();
            if (!isHolding())
                throw new IOException("Safe untitled window changes require an active SolidWorks input hold.");
        }

        void ClosePrivate(ModelDoc2 model, IEnumerable<UiDocument> expected)
        {
            RequireHolding();
            CloseExact(app, context, context.Identify(model), expected);
        }
    }

    private static T WithOwned<T>(ISldWorks app, CreatedPartWriteScope scope, Guid lease,
        Func<Ownership, ModelDoc2, T> action)
    {
        if (_leases is null || !_leases.TryGetValue(lease, out var ownership) ||
            ownership.ChangeId != scope.PriorChangeId || ownership.Instance != scope.Instance)
            throw new IOException("The exact untitled part lease is unavailable in this worker. Keep the current windows open.");
        var models = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var model = models.OfType<ModelDoc2>().SingleOrDefault(ownership.Matches);
            if (model is null || model.GetType() != Part || !model.Visible || model.GetPathName().Length != 0)
                throw new IOException("The exact created part has closed, been saved, or is no longer visible.");
            return action(ownership, model);
        }
        finally
        {
            foreach (var item in models)
                ComObjects.Release(item);
        }
    }

#if HOLD_OFF_PROBE && CREATED_PART_WRITE_CANDIDATE
    internal static JsonObject Bystander(AttachedInstance instance, string path, CancellationToken cancel)
    {
        var folder = Path.GetDirectoryName(path);
        const string prefix = "phaseD-undo-";
        var leaf = folder is null ? "" : Path.GetFileName(folder);
        if (folder is null || Path.GetDirectoryName(folder) != @"C:\SwAgentSpikes\fixtures" ||
            !leaf.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(leaf[prefix.Length..], "N", out _) ||
            Path.GetFileName(path) != "dimension.SLDPRT")
            throw new IOException("Only the exact known disposable bystander path may be measured.");
        var app = (ISldWorks)instance.App;
        var disk = LivePartWritePreflight.ReadFile(path);
        return LivePartState.WithLive(app, path, model =>
        {
            var state = ReadModelState.Capture(model, true, cancel);
            var depth = LivePartDimension.Read(model, "D1@Boss-Extrude1");
            if (LivePartWritePreflight.ReadFile(path) != disk || model.GetUpdateStamp() != state.Stamp ||
                model.GetSaveFlag() != state.Dirty || !state.Dirty || !LivePartDimension.SameValue(depth, 0.022))
                throw new IOException("The known dirty 22 mm bystander has changed.");
            return JsonSerializer.SerializeToNode(new
            {
                path, title = model.GetTitle(), depth, state.Dirty, state.Stamp, state.Configuration, content = Hash(state.Content), disk
            }, JsonSerializerOptions.Web)!.AsObject();
        });
    }

    internal static JsonObject Fixture(AttachedInstance instance, JsonElement payload, CancellationToken cancel)
    {
        var args = new Payload(payload, "createdPartProbe");
        var action = args.OptionalChoice("fixture", "sample", "decoy", "edit", "sample");
        var changeId = args.RequiredString("changeId");
        var token = Guid.ParseExact(args.RequiredString("lease"), "D");
        args.RejectUnknown();
        var scope = new CreatedPartWriteScope(new(instance.Pid, instance.Started), changeId, token);
        var app = CheckInstance(scope, instance);
        return WithOwned(app, scope, token, (_, model) =>
        {
            using var ui = new UiDocumentScope();
            var expected = ui.Identify(model);
            if (action != "sample")
            {
                if (ui.Active(app) != expected || InteractivePrecheck.FindBusy(app, instance.Pid) is not null)
                    throw new IOException("The exact owned fixture must be active and idle before editing.");
                cancel.ThrowIfCancellationRequested();
                CreatedPartProbe.AddSketch(model, "FirstSketch", action == "decoy" ? 0.011 : 0.020);
                if (action == "edit")
                {
                    if (!model.SetTitle2(expected.Title + "-renamed") ||
                        ui.Identify(model) is not { Path.Length: 0 } renamed ||
                        renamed.Identity != expected.Identity || renamed.Title == expected.Title)
                        throw new IOException("The fixture did not remain the same untitled part through rename.");
                    CreatedPartProbe.AddSketch(model, "LaterSketch", 0.035);
                }
            }
            var state = Sample(model, cancel);
            return new JsonObject
            {
                ["title"] = model.GetTitle(),
                ["dirty"] = state.Dirty,
                ["sketchStateSha256"] = state.Content,
                ["firstSketchMetres"] = CreatedPartProbe.SketchLength(model, "FirstSketch"),
                ["laterSketchMetres"] = action == "decoy" || ((PartDoc)model).FeatureByName("LaterSketch") is not { } later
                    ? null : ReadLater(model, later),
            };
        });

        static double ReadLater(ModelDoc2 model, object feature)
        {
            ComObjects.Release(feature);
            return CreatedPartProbe.SketchLength(model, "LaterSketch");
        }
    }
#endif

    private static ISldWorks CheckInstance(CreatedPartWriteScope scope, AttachedInstance instance)
    {
        var app = (ISldWorks)instance.App;
        if (scope.Instance != new InstanceRef(instance.Pid, instance.Started) || app.RevisionNumber() != "34.0.0")
            throw new IOException("Untitled part creation requires the approved SolidWorks 2026 SP0 generation.");
        return app;
    }

    private static string DefaultTemplate(ISldWorks app, int documentType = Part, string documentName = "part")
    {
        var template = app.GetDocumentTemplate(documentType, "", 0, 0, 0);
        if (!File.Exists(template))
            throw new IOException($"Configure a default SolidWorks {documentName} template first.");
        return template;
    }

    private static UiDocument[] Inventory(ISldWorks app, UiDocumentScope scope)
    {
        var models = ComObjects.AsArray(app.GetDocuments());
        try
        {
            return models.Select(item => item is ModelDoc2 model && model.Visible
                ? scope.Identify(model)
                : throw new IOException("Untitled part writes require all open models to be visible.")).ToArray();
        }
        finally
        {
            foreach (var item in models)
                ComObjects.Release(item);
        }
    }

    private static bool SameInventory(IEnumerable<UiDocument> expected, IEnumerable<UiDocument> actual) =>
        expected.OrderBy(doc => doc.Identity).SequenceEqual(actual.OrderBy(doc => doc.Identity));

    private static WindowState[] ReadWindowState(ISldWorks app, UiDocumentScope scope)
    {
        var models = ComObjects.AsArray(app.GetDocuments());
        try
        {
            return models.Select(item => item is ModelDoc2 model && model.Visible
                ? new WindowState(scope.Identify(model), model.GetSaveFlag(), model.GetUpdateStamp())
                : throw new IOException("The inventory contains a model whose visible state could not be observed.")).ToArray();
        }
        finally
        {
            foreach (var item in models)
                ComObjects.Release(item);
        }
    }

    private static bool SameWindowState(IEnumerable<WindowState> expected, IEnumerable<WindowState> actual) =>
        expected.OrderBy(doc => doc.Document.Identity).SequenceEqual(actual.OrderBy(doc => doc.Document.Identity));

    private static void PurgeClosedLeases(ISldWorks app, InstanceRef instance)
    {
        if (_leases is not { Count: > 0 } leases)
            return;
        var models = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var live = models.OfType<ModelDoc2>().ToArray();
            foreach (var (id, entry) in leases.ToArray())
            {
                if (entry.Instance == instance && live.Any(entry.Matches))
                    continue;
                leases.Remove(id);
                Marshal.Release(entry.Pointer);
            }
        }
        finally
        {
            foreach (var model in models)
                ComObjects.Release(model);
        }
    }

    private static ModelDoc2 OpenNew(ISldWorks app, UiDocumentScope scope, string template, UiDocument[] initial,
        int documentType = Part, string documentName = "part")
    {
        var candidate = app.NewDocument(template, 0, 0, 0);
        try
        {
            if (candidate is ModelDoc2 model && model.GetType() == documentType && model.Visible &&
                scope.Identify(model) is { Path.Length: 0 } opened && scope.Active(app) == opened &&
                !initial.Any(doc => doc.Identity == opened.Identity) &&
                SameInventory(initial.Append(opened), Inventory(app, scope)))
            {
                candidate = null;
                return model;
            }
            throw new IOException($"SolidWorks did not return one new active visible untitled {documentName}.");
        }
        finally { ComObjects.Release(candidate); }
    }

    private static void CloseExact(ISldWorks app, UiDocumentScope scope, UiDocument expected, IEnumerable<UiDocument> others,
        Action? beforeClose = null)
    {
        var inventory = Inventory(app, scope);
        if (!SameInventory(others.Append(expected), inventory))
            throw new IOException("The open inventory changed before close. Keep the windows open.");
        ResolveCloseTitle(inventory, expected);
        beforeClose?.Invoke();
        app.CloseDoc(expected.Title);
        if (!SameInventory(others, Inventory(app, scope)))
            throw new IOException("SolidWorks did not close exactly the approved part.");
    }

    internal static void ResolveCloseTitle(UiDocument[] inventory, UiDocument expected)
    {
        var alias = Path.GetFileNameWithoutExtension(expected.Title);
        if (string.IsNullOrWhiteSpace(alias) || !inventory.Contains(expected) ||
            inventory.Count(doc => string.Equals(Path.GetFileNameWithoutExtension(doc.Title), alias, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new IOException("The exact part does not have an unambiguous close title. Keep the windows open.");
    }

    private static void SaveCopy(ModelDoc2 model, string path)
    {
        if (Path.Exists(path))
            throw new IOException("The private SolidWorks capture destination is occupied.");
        var extension = model.Extension;
        try
        {
            int errors = 0, warnings = 0;
            if (!extension.SaveAs3(path, 0, (int)(swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent),
                null, null, ref errors, ref warnings) || errors != 0 || warnings != 0)
                throw new IOException($"The native part capture failed ({errors}/{warnings}).");
        }
        finally { ComObjects.Release(extension); }
    }

    private static Sampled Sample(ModelDoc2 model, CancellationToken cancel)
    {
        var observed = ReadModelState.Capture(model, true, cancel);
        if (observed.Configuration != "Default" || ComObjects.AsStrings(model.GetConfigurationNames()) is not ["Default"])
            throw new IOException("The candidate supports one Default part configuration.");
        var bodies = ComObjects.AsArray(((PartDoc)model).GetBodies2((int)swBodyType_e.swAllBodies, false));
        try
        {
            if (bodies.Length != 0)
                throw new IOException("The untitled recovery candidate supports sketch-only parts without bodies.");
        }
        finally
        {
            foreach (var body in bodies)
                ComObjects.Release(body);
        }
        var extension = model.Extension;
        try
        {
            if (extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt ||
                extension.GetWhatsWrongCount() != 0 || extension.ListExternalFileReferencesCount() != 0 ||
                ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length != 0)
                throw new IOException("The candidate requires a fully rebuilt part without diagnostics or external references.");
        }
        finally { ComObjects.Release(extension); }
        var structure = LivePartStructure.Capture(model, cancel, requireUnconstrained: true);
        var content = observed.Content!;
        if (content.Dimensions.Length != 0)
            throw new IOException("The candidate cannot verify model or sketch dimensions in untitled recovery.");
        var equations = model.GetEquationMgr();
        try
        {
            if (equations is null || equations.GetCount() != 0)
                throw new IOException("The candidate cannot verify equations in untitled recovery.");
        }
        finally { ComObjects.Release(equations); }
        var hash = Hash(new { structure, content.Properties });
        var baseFeatures = Hash(structure.Features.Where(row =>
            !row.EndsWith("|ProfileFeature", StringComparison.Ordinal) &&
            !row.EndsWith("|3DProfileFeature", StringComparison.Ordinal)).ToArray());
        if (observed.Stamp != model.GetUpdateStamp() || observed.Dirty != model.GetSaveFlag())
            throw new IOException("The part changed during observation.");
        return new(observed.Stamp, observed.Dirty, hash, baseFeatures);
    }

    private static string Hash<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web)));

    private static Backup ReadBackup(DataRoot data, CreatedPartWriteScope scope, bool requireLease = true)
    {
        if (requireLease && (_recoverable is null || !_recoverable.TryGetValue(scope.PriorChangeId!, out var knownSeal) ||
            knownSeal != scope.PriorManifestHash))
            throw new IOException("The same-worker recovery lease is unavailable. The retained private artifacts are available for inspection.");
        using var directory = ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!);
        var bytes = ReadManifest(directory, scope.PriorManifestHash!);
        var backup = JsonSerializer.Deserialize<Backup>(bytes, JsonSerializerOptions.Web);
        if (backup is null || backup.ChangeId != scope.PriorChangeId)
            throw new IOException("The recovery archive belongs to another change.");
        RequireBackup(directory, backup, scope.PriorManifestHash!);
        return backup;
    }

    private static void RequireBackup(OutputDirectory directory, Backup backup, string digest)
    {
        _ = ReadManifest(directory, digest);
        if (ReadFile(directory, NativeLeaf) != backup.Native || ReadFile(directory, TemplateLeaf) != backup.Recovery)
            throw new IOException("The untitled native archive or recovery template changed.");
    }

    private static byte[] ReadManifest(OutputDirectory directory, string digest)
    {
        directory.RequireCurrent();
        using var pin = directory.OpenForBackup(ManifestLeaf);
        if (pin.State.Length > 16_384 || pin.State.Sha256 != digest)
            throw new IOException("The untitled recovery manifest differs from the durable receipt.");
        return File.ReadAllBytes(Path.Combine(directory.Path, ManifestLeaf));
    }

    private static WriteFileState ReadFile(OutputDirectory directory, string leaf)
    {
        using var pin = directory.OpenForBackup(leaf);
        return new(StepOutputInventory.Wire(pin.State.Identity), pin.State.Length, pin.State.Sha256);
    }

    private static JsonObject Receipt(CreatedPartWriteRequest request, string title, Guid? lease, string? digest) => new()
    {
        ["summary"] = lease is null ? "Closed the exact untitled part and verified its independent recovery archive." :
            "Verified a distinct visible untitled part.",
        ["stage"] = "verified",
        ["title"] = title,
        ["changeId"] = request.ChangeId,
        ["planHash"] = request.PlanHash,
        ["lease"] = lease,
        ["manifestSha256"] = digest,
    };

    private sealed record Backup(string ChangeId, string PlanHash, string Title, bool Dirty, string Content, string BaseFeatures,
        WriteFileState Native, WriteFileState Recovery);
    private sealed record Sampled(int Stamp, bool Dirty, string Content, string BaseFeatures);
    private sealed record WindowState(UiDocument Document, bool Dirty, int Stamp);
    private sealed record Ownership(string ChangeId, InstanceRef Instance, nint Pointer, string BaseFeatures)
    {
        internal bool Matches(ModelDoc2 model)
        {
            var pointer = Marshal.GetIUnknownForObject(model);
            try { return Pointer == pointer; }
            finally { Marshal.Release(pointer); }
        }
    }
}
