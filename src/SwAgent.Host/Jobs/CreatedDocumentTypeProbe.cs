#if HOLD_OFF_PROBE && CREATED_PART_WRITE_CANDIDATE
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

internal static partial class CreatedPartWrite
{
    [ThreadStatic] private static HashSet<Guid>? _syntheticDirtyTypes;

    internal static JsonObject ReadCreatedTypeFixture(AttachedInstance instance, DataRoot data, JsonElement args,
        Func<bool> isHolding, CancellationToken cancel)
    {
        var kind = args.GetProperty("sampleCreatedType").GetString();
        var type = CreatedDocumentType.Read(kind);
        var lease = Guid.ParseExact(args.GetProperty("lease").GetString()!, "D");
        var scope = new CreatedPartWriteScope(new(instance.Pid, instance.Started), args.GetProperty("changeId").GetString(), lease,
            Kind: type.Kind);
        _ = CreatedPartWriteScope.Parse(scope.ToPayload());
        var app = CheckInstance(scope, instance);
        return WithOwned(app, scope, lease, (ownership, model) =>
        {
            var action = args.TryGetProperty("fixtureAction", out var requested) ? requested.GetString() : "sample";
            if (action is not ("sample" or "markDirty" or "closeSyntheticDirty"))
                throw new ArgumentException("Unknown created document fixture action.");
            var stamp = model.GetUpdateStamp();
            var content = SampleCreatedType(model, cancel);
            var title = model.GetTitle();
            var dirty = model.GetSaveFlag();
            if (action == "markDirty")
            {
                cancel.ThrowIfCancellationRequested();
                if (dirty || stamp != ownership.InitialStamp || content != ownership.BaseFeatures || !isHolding())
                    throw new IOException("The generated fixture changed before the dirty-flag control.");
                model.SetSaveFlag();
                if (!model.GetSaveFlag() || SampleCreatedType(model, cancel) != content || model.GetUpdateStamp() != stamp)
                    throw new IOException("The synthetic dirty flag was not the only observed change.");
                (_syntheticDirtyTypes ??= []).Add(lease);
                dirty = true;
            }
            else if (action == "closeSyntheticDirty")
            {
                var archive = new CreatedPartWriteScope(scope.Instance, args.GetProperty("archiveChangeId").GetString(),
                    PriorManifestHash: args.GetProperty("archiveSeal").GetString(), Kind: type.Kind);
                _ = CreatedPartWriteScope.Parse(archive.ToPayload());
                var verified = ReadBackup(data, archive, requireLease: false);
                if (_syntheticDirtyTypes?.Contains(lease) != true || !dirty || stamp != ownership.InitialStamp ||
                    content != ownership.BaseFeatures || verified.Content != content || verified.Dirty)
                    throw new IOException("The exact synthetic flag control or its clean native archive changed.");
                using var directory = ClosedFileSetRecovery.OpenGroup(data, archive.PriorChangeId!);
                using var native = directory.OpenForBackup(archive.NativeLeaf);
                using var recovery = directory.OpenForBackup(RecoveryLeaf(archive));
                if (State(native) != verified.Native || State(recovery) != verified.Recovery)
                    throw new IOException("The exact synthetic control's archive changed before cleanup.");
                using var ui = new UiDocumentScope();
                var expected = ui.Identify(model);
                var other = ReadWindowState(app, ui).Where(item => item.Document != expected).ToArray();
                CloseExact(app, ui, expected, other.Select(item => item.Document), () =>
                {
                    if (ui.Identify(model) != expected || model.GetUpdateStamp() != stamp || !model.GetSaveFlag() ||
                        SampleCreatedType(model, cancel) != content || ReadBackup(data, archive, requireLease: false) != verified || !isHolding())
                        throw new IOException("The exact fixture or its archived contents changed before cleanup.");
                });
                _syntheticDirtyTypes!.Remove(lease);
                PurgeClosedLeases(app, scope.Instance);
                return new JsonObject { ["closed"] = SameWindowState(other, ReadWindowState(app, ui)) };
            }
            var result = new JsonObject
            {
                ["kind"] = type.Kind,
                ["title"] = title,
                ["path"] = model.GetPathName(),
                ["dirty"] = dirty,
                ["stamp"] = stamp,
                ["contentSha256"] = content,
            };
            if (model is DrawingDoc drawing)
            {
                result["sheets"] = JsonSerializer.SerializeToNode(ComObjects.AsStrings(drawing.GetSheetNames()));
                result["modelViews"] = 0; // SampleCreatedType requires one sheet without model views.
            }
            else if (model is AssemblyDoc assembly)
            {
                result["components"] = assembly.GetComponentCount(false);
                result["configuration"] = ReadModelState.Capture(model, false, cancel).Configuration;
            }
            return result;
        });
    }

    internal static JsonObject ProbeDocumentType(ISldWorks app, DataRoot data, JsonElement args, Func<bool> isHolding,
        HiddenDoc<ModelDoc2> hidden, CancellationToken cancel)
    {
        var fixture = CreatedDocumentType.Read(args.GetProperty("newDocumentType").GetString());
        if (fixture.Kind == "part" && (!args.TryGetProperty("qualifyTemplate", out var partQualification) ||
            partQualification.ValueKind != JsonValueKind.True || args.TryGetProperty("nativeRecovery", out _) ||
            args.TryGetProperty("retainedCleanCreation", out _) || args.TryGetProperty("cleanRetained", out _)))
            throw new IOException("The part fixture mode only measures a clean default template.");
        if (args.TryGetProperty("cleanRetained", out var retained))
            return CleanRetainedTypeFixture(app, fixture, retained, isHolding, cancel);
        var template = DefaultTemplate(app, fixture.Type, fixture.Kind);
        if (!string.Equals(Path.GetExtension(template), fixture.TemplateExtension, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The configured template has the wrong native document type.");
        var templateState = LivePartWritePreflight.ReadFile(template);
        using var scope = new UiDocumentScope();
        var before = ReadWindowState(app, scope);
        cancel.ThrowIfCancellationRequested();
        if (!isHolding())
            throw new IOException("The input hold ended before creating the disposable document.");
        var cleanup = args.TryGetProperty("retainedCleanCreation", out var supplied) ? supplied : default;
        var exactDrawingPaper = args.TryGetProperty("exactDrawingPaper", out var exactPaper) && exactPaper.ValueKind == JsonValueKind.True;
        TemplateInspection? inspectedTemplate = null;
        if (cleanup.ValueKind != JsonValueKind.Object &&
            args.TryGetProperty("qualifyTemplate", out var qualify) && qualify.ValueKind == JsonValueKind.True)
        {
            if (before.Length != 0)
                throw new IOException("Template qualification requires the exact disposable session to be empty.");
            var active = scope.Active(app);
            using var directory = ClosedStepAct.NewBackupDirectory(data, "template-read-" + Guid.NewGuid().ToString("N"));
            inspectedTemplate = InspectDefaultTemplate(app, fixture, template, templateState, directory, hidden,
                model => InspectTemplateContent(model, cancel), cancel);
            if (!isHolding() || scope.Active(app) != active || !SameWindowState(before, ReadWindowState(app, scope)) ||
                LivePartWritePreflight.ReadFile(template) != templateState)
                throw new IOException("The exact inventory, template or input state changed during its independent read.");
        }
        if (exactDrawingPaper && (fixture.Kind != "drawing" || inspectedTemplate is null))
            throw new IOException("Exact drawing paper requires an independently measured drawing template.");
        var paper = exactDrawingPaper ? ReadDrawingPaper(inspectedTemplate!.DrawingFields) : null;
        var templateFolder = Path.GetDirectoryName(template)!;
        using var templateDirectory = paper is null ? null : OutputDirectory.Pin(templateFolder, FileObjectIdentity.ReadDirectory(templateFolder));
        using var templateFile = templateDirectory?.OpenForBackup(Path.GetFileName(template));
        if (templateFile is not null && State(templateFile) != templateState)
            throw new IOException("The exact sized drawing template changed before creation.");
        var model = cleanup.ValueKind == JsonValueKind.Object
            ? FindCleanGeneratedType(app, scope, fixture, cleanup, before, cancel)
            : OpenNew(app, scope, template, before.Select(window => window.Document).ToArray(), fixture.Type, fixture.Kind, paper);
        try
        {
            var created = scope.Identify(model);
            if (cleanup.ValueKind == JsonValueKind.Object)
                before = before.Where(window => window.Document != created).ToArray();
            var stamp = model.GetUpdateStamp();
            var dirty = model.GetSaveFlag();
            var evidence = new JsonObject
            {
                ["kind"] = fixture.Kind,
                ["documentType"] = model.GetType(),
                ["title"] = created.Title,
                ["path"] = created.Path,
                ["template"] = template,
                ["templateSha256"] = templateState.Sha256,
                ["dirty"] = dirty,
                ["stamp"] = stamp,
                ["verified"] = false,
            };
            if (model is AssemblyDoc assembly)
                evidence["components"] = assembly.GetComponentCount(false);
            else if (model is DrawingDoc drawing)
                evidence["sheets"] = JsonSerializer.SerializeToNode(ComObjects.AsStrings(drawing.GetSheetNames()));
            if (inspectedTemplate is not null)
            {
                evidence["hiddenTemplate"] = JsonSerializer.SerializeToNode(inspectedTemplate, JsonSerializerOptions.Web);
                try
                {
                    var visible = InspectTemplateContent(model, cancel);
                    evidence["visibleTemplate"] = JsonSerializer.SerializeToNode(visible, JsonSerializerOptions.Web);
                    evidence["matchesIndependentRead"] = inspectedTemplate.Matches(visible);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or
                    System.Runtime.InteropServices.COMException)
                {
                    evidence["retained"] = true;
                    evidence["failure"] = error.Message;
                    return evidence;
                }
            }

            if (cleanup.ValueKind == JsonValueKind.Object ||
                exactDrawingPaper && evidence["matchesIndependentRead"]?.GetValue<bool>() == true ||
                args.TryGetProperty("nativeRecovery", out var nativeRecovery) && nativeRecovery.ValueKind == JsonValueKind.True)
            {
                try { VerifyRecovery(); }
                catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    evidence["retained"] = true;
                    evidence["failure"] = error.Message;
                    return evidence;
                }
            }

            var after = ReadWindowState(app, scope);
            cancel.ThrowIfCancellationRequested();
            if (!isHolding() || dirty || model.GetSaveFlag() || model.GetUpdateStamp() != stamp ||
                LivePartWritePreflight.ReadFile(template) != templateState || scope.Active(app) != created ||
                !SameWindowState(before.Append(new WindowState(created, dirty, stamp)), after))
            {
                evidence["retained"] = true;
                return evidence;
            }

            try
            {
                CloseExact(app, scope, created, before.Select(window => window.Document), () =>
                {
                    cancel.ThrowIfCancellationRequested();
                    if (scope.Identify(model) != created || model.GetSaveFlag() || model.GetUpdateStamp() != stamp || !isHolding())
                        throw new RetainCreatedTypeFixtureException();
                });
            }
            catch (RetainCreatedTypeFixtureException)
            {
                evidence["retained"] = true;
                return evidence;
            }
            evidence["closed"] = true;
            evidence["verified"] = SameWindowState(before, ReadWindowState(app, scope));
            if (cleanup.ValueKind == JsonValueKind.Object && cleanup.GetProperty("closeBystander").GetBoolean() &&
                evidence["verified"]!.GetValue<bool>())
            {
                var bystander = before.Single();
                var remaining = app.ActiveDoc;
                try
                {
                    if (remaining is not ModelDoc2 part || part.GetType() != Part || scope.Identify(part) != bystander.Document)
                        throw new IOException("The exact clean bystander is not active after the source close.");
                    CloseExact(app, scope, bystander.Document, [], () =>
                    {
                        RequireCleanFixture(part, bystander.Document, bystander.Stamp);
                        if (LivePartWritePreflight.ReadFile(bystander.Document.Path).Sha256 != cleanup.GetProperty("bystanderSha256").GetString())
                            throw new IOException("The clean bystander's saved fingerprint changed.");
                        RequireProbeHold();
                    });
                    evidence["closedCleanBystander"] = true;
                }
                finally { ComObjects.Release(remaining); }
            }
            return evidence;

            void VerifyRecovery()
            {
                using var capture = ClosedStepAct.NewBackupDirectory(data, "type-fixture-" + Guid.NewGuid().ToString("N"));
                var nativeLeaf = "displaced" + fixture.NativeExtension;
                var recoveryLeaf = "recovery" + fixture.TemplateExtension;
                var native = Path.Combine(capture.Path, nativeLeaf);
                var recovery = Path.Combine(capture.Path, recoveryLeaf);
                var expected = before.Append(new WindowState(created, dirty, stamp)).ToArray();
                var inventory = expected.Select(window => window.Document).ToArray();
                evidence["archive"] = capture.Path;
                evidence["stage"] = "native-capture";
                var baseline = SampleCreatedType(model, cancel);
                ReportMassLength("beforeCopy", model);
                RequireProbeHold();
                SaveCopy(model, native);
                ReportMassLength("afterCopy", model);
                if (SampleCreatedType(model, cancel) != baseline || !SameWindowState(expected, ReadWindowState(app, scope)))
                    throw new IOException("The native capture changed the exact source or another window.");
                var nativeState = ReadFile(capture, nativeLeaf);
                using var nativePin = capture.OpenForBackup(nativeLeaf);
                if (State(nativePin) != nativeState)
                    throw new IOException("The retained native file changed before reopening.");
                evidence["nativeSha256"] = nativeState.Sha256;
                evidence["stage"] = "native-reopen";
                RequireProbeHold();
                int errors = 0, warnings = 0;
                var privateCopy = app.OpenDoc6(native, fixture.Type,
                    (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                    "", ref errors, ref warnings);
                try
                {
                    evidence["nativeReopenErrors"] = errors;
                    evidence["nativeReopenWarnings"] = warnings;
                    if (privateCopy is not ModelDoc2 copy || !copy.Visible || !copy.IsOpenedReadOnly() || copy.GetType() != fixture.Type ||
                        !string.Equals(copy.GetPathName(), native, StringComparison.OrdinalIgnoreCase) || errors != 0 || warnings != 0)
                        throw new IOException("The private native copy did not reopen as a distinct readable model.");
                    var copyIdentity = scope.Identify(copy);
                    if (inventory.Any(doc => doc.Identity == copyIdentity.Identity) ||
                        !SameInventory(inventory.Append(copyIdentity), Inventory(app, scope)) || SampleCreatedType(copy, cancel) != baseline)
                        throw new IOException("The private native copy has different identity or measured content.");
                    ReportMassLength("nativeCopy", copy);
                    evidence["stage"] = "recovery-template";
                    RequireProbeHold();
                    SaveCopy(copy, recovery);
                    var converted = scope.Identify(copy);
                    if (converted.Identity != copyIdentity.Identity || converted.Path != copyIdentity.Path ||
                        SampleCreatedType(copy, cancel) != baseline)
                        throw new IOException("The template capture changed the private copy beyond its title.");
                    evidence["privateTitleAfterTemplateSave"] = converted.Title;
                    var copyStamp = copy.GetUpdateStamp();
                    CloseExact(app, scope, converted, inventory, () => RequireCleanFixture(copy, converted, copyStamp));
                }
                finally { ComObjects.Release(privateCopy); }
                var recoveryState = ReadFile(capture, recoveryLeaf);
                using var recoveryPin = capture.OpenForBackup(recoveryLeaf);
                if (State(recoveryPin) != recoveryState)
                    throw new IOException("The recovery template changed before rehearsal.");
                evidence["recoverySha256"] = recoveryState.Sha256;
                evidence["stage"] = "untitled-rehearsal";
                RequireProbeHold();
                var rehearsal = OpenNew(app, scope, recovery, inventory, fixture.Type, fixture.Kind, paper);
                try
                {
                    var rehearsalIdentity = scope.Identify(rehearsal);
                    var rehearsalStamp = rehearsal.GetUpdateStamp();
                    if (SampleCreatedType(rehearsal, cancel) != baseline)
                        throw new IOException("The new template window has different measured content.");
                    ReportMassLength("rehearsal", rehearsal);
                    CloseExact(app, scope, rehearsalIdentity, inventory,
                        () => RequireCleanFixture(rehearsal, rehearsalIdentity, rehearsalStamp));
                }
                finally { ComObjects.Release(rehearsal); }
                evidence["contentSha256"] = baseline;
                evidence["nativeRecoveryVerified"] = true;
                evidence["stage"] = "verified-rehearsal";
            }

            void ReportMassLength(string stage, ModelDoc2 drawing)
            {
                if (!exactDrawingPaper)
                    return;
                var extension = drawing.Extension;
                try
                {
                    evidence[stage + "MassLength"] = JsonSerializer.SerializeToNode(new
                    {
                        Unit = extension.GetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitsMassPropLength,
                            (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified),
                        Property = ReadDrawingMassLengthProperty(extension),
                    }, JsonSerializerOptions.Web);
                }
                finally { ComObjects.Release(extension); }
            }

            void RequireProbeHold()
            {
                cancel.ThrowIfCancellationRequested();
                if (!isHolding())
                    throw new IOException("The input hold ended. Keep the fixture windows open.");
            }

            void RequireCleanFixture(ModelDoc2 exact, UiDocument identity, int confirmedStamp)
            {
                if (scope.Identify(exact) != identity || exact.GetSaveFlag() || exact.GetUpdateStamp() != confirmedStamp)
                    throw new IOException("A private fixture changed. Keep the fixture windows open.");
                RequireProbeHold();
            }
        }
        finally { ComObjects.Release(model); }
    }

    private sealed class RetainCreatedTypeFixtureException : Exception;

    private static ModelDoc2 FindCleanGeneratedType(ISldWorks app, UiDocumentScope scope, CreatedDocumentType fixture,
        JsonElement cleanup, WindowState[] inventory, CancellationToken cancel)
    {
        var title = cleanup.GetProperty("title").GetString();
        var stamp = cleanup.GetProperty("stamp").GetInt32();
        var content = cleanup.GetProperty("contentSha256").GetString();
        var otherPath = cleanup.GetProperty("bystanderPath").GetString();
        var otherHash = cleanup.GetProperty("bystanderSha256").GetString();
        var otherDirectory = Path.GetDirectoryName(otherPath);
        var leaf = Path.GetFileName(otherDirectory);
        const string prefix = "phaseD-undo-";
        if (inventory.Length != 2 || inventory.Count(item => item.Document.Path.Length == 0) != 1 ||
            otherDirectory is null || Path.GetDirectoryName(otherDirectory) != @"C:\SwAgentSpikes\fixtures" ||
            leaf is null || !leaf.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(leaf[prefix.Length..], "N", out _) ||
            Path.GetFileName(otherPath) != "dimension.SLDPRT" ||
            !inventory.Any(item => item.Document.Path == otherPath && !item.Dirty) ||
            LivePartWritePreflight.ReadFile(otherPath!).Sha256 != otherHash)
            throw new IOException("Cleanup requires only the exact disposable created window and clean bystander.");
        var active = app.ActiveDoc;
        try
        {
            if (active is not ModelDoc2 model || model.GetType() != fixture.Type || !model.Visible ||
                scope.Identify(model) is not { Path.Length: 0 } observed || observed.Title != title ||
                model.GetSaveFlag() || model.GetUpdateStamp() != stamp || SampleCreatedType(model, cancel) != content)
                throw new IOException("The exact clean generated fixture could not be verified after worker restart.");
            active = null;
            return model;
        }
        finally { ComObjects.Release(active); }
    }

    private static JsonObject CleanRetainedTypeFixture(ISldWorks app, CreatedDocumentType fixture, JsonElement retained,
        Func<bool> isHolding, CancellationToken cancel)
    {
        var profile = retained.GetProperty("profile").GetString() ?? string.Empty;
        if (!profile.StartsWith("e2holdoff", StringComparison.Ordinal) || profile.Length != 21 ||
            !profile.AsSpan(9).ToArray().All(char.IsAsciiHexDigit) ||
            !Guid.TryParseExact(retained.GetProperty("archive").GetString(), "N", out var archive))
            throw new IOException("The cleanup requires an exact private type witness archive.");
        var nativeLeaf = "displaced" + fixture.NativeExtension;
        var archivePath = Path.Combine(DataRoot.ForCurrentUser(profile).BackupsDir, "type-fixture-" + archive.ToString("N"));
        using var directory = OutputDirectory.Pin(archivePath, FileObjectIdentity.ReadDirectory(archivePath));
        using var native = directory.OpenForBackup(nativeLeaf);
        if (State(native).Sha256 != retained.GetProperty("nativeSha256").GetString())
            throw new IOException("The retained archive differs from the fixture receipt.");
        var path = Path.Combine(archivePath, nativeLeaf);
        var originalTitle = retained.GetProperty("sourceTitle").GetString();
        var cloneTitle = retained.GetProperty("cloneTitle").GetString();
        using var scope = new UiDocumentScope();
        var all = ComObjects.AsArray(app.GetDocuments());
        try
        {
            if (all is not [ModelDoc2 first, ModelDoc2 second])
                throw new IOException("Cleanup requires exactly the two known disposable windows.");
            var (source, clone) = first.GetPathName().Length == 0 ? (first, second) : (second, first);
            if (source.GetType() != fixture.Type || clone.GetType() != fixture.Type || !source.Visible || !clone.Visible ||
                source.GetPathName().Length != 0 || source.GetTitle() != originalTitle || clone.GetTitle() != cloneTitle ||
                !string.Equals(clone.GetPathName(), path, StringComparison.OrdinalIgnoreCase) || !clone.IsOpenedReadOnly() ||
                source.GetSaveFlag() || clone.GetSaveFlag())
                throw new IOException("The windows are not the two exact clean disposable fixtures.");
            var sourceId = scope.Identify(source);
            var cloneId = scope.Identify(clone);
            var sourceStamp = source.GetUpdateStamp();
            var cloneStamp = clone.GetUpdateStamp();
            if (sourceStamp != retained.GetProperty("sourceStamp").GetInt32())
                throw new IOException("The retained source stamp changed since the witness.");
            var content = SampleCreatedType(source, cancel);
            if (SampleCreatedType(clone, cancel) != content)
                throw new IOException("The exact clean source and archived clone do not match.");
            CloseExact(app, scope, cloneId, [sourceId], () => RequireUnchanged(clone, cloneId, cloneStamp));
            CloseExact(app, scope, sourceId, [], () => RequireUnchanged(source, sourceId, sourceStamp));
            return new JsonObject { ["closed"] = true, ["remaining"] = app.GetDocumentCount(), ["contentSha256"] = content };

            void RequireUnchanged(ModelDoc2 model, UiDocument identity, int stamp)
            {
                cancel.ThrowIfCancellationRequested();
                if (scope.Identify(model) != identity || model.GetSaveFlag() || model.GetUpdateStamp() != stamp || !isHolding())
                    throw new IOException("The exact clean fixture changed before close.");
            }
        }
        finally
        {
            foreach (var model in all)
                ComObjects.Release(model);
        }
    }
}
#endif
