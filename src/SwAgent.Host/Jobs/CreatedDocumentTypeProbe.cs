#if HOLD_OFF_PROBE && CREATED_PART_WRITE_CANDIDATE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class CreatedPartWrite
{
    private sealed record DocumentTypeFixture(string Kind, int Type, string TemplateExtension, string NativeExtension)
    {
        internal static DocumentTypeFixture Read(string? kind) => kind switch
        {
            "assembly" => new(kind, (int)swDocumentTypes_e.swDocASSEMBLY, ".ASMDOT", ".SLDASM"),
            "drawing" => new(kind, (int)swDocumentTypes_e.swDocDRAWING, ".DRWDOT", ".SLDDRW"),
            _ => throw new ArgumentException("Choose assembly or drawing for this fixture."),
        };
    }

    internal static JsonObject ProbeDocumentType(ISldWorks app, DataRoot data, JsonElement args, Func<bool> isHolding,
        CancellationToken cancel)
    {
        var fixture = DocumentTypeFixture.Read(args.GetProperty("newDocumentType").GetString());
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
        var model = OpenNew(app, scope, template, before.Select(window => window.Document).ToArray(), fixture.Type, fixture.Kind);
        try
        {
            var created = scope.Identify(model);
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

            if (args.TryGetProperty("nativeRecovery", out var nativeRecovery) && nativeRecovery.ValueKind == JsonValueKind.True)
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
                RequireProbeHold();
                SaveCopy(model, native);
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
                var rehearsal = OpenNew(app, scope, recovery, inventory, fixture.Type, fixture.Kind);
                try
                {
                    var rehearsalIdentity = scope.Identify(rehearsal);
                    var rehearsalStamp = rehearsal.GetUpdateStamp();
                    if (SampleCreatedType(rehearsal, cancel) != baseline)
                        throw new IOException("The new template window has different measured content.");
                    CloseExact(app, scope, rehearsalIdentity, inventory,
                        () => RequireCleanFixture(rehearsal, rehearsalIdentity, rehearsalStamp));
                }
                finally { ComObjects.Release(rehearsal); }
                evidence["contentSha256"] = baseline;
                evidence["nativeRecoveryVerified"] = true;
                evidence["stage"] = "verified-rehearsal";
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

    private static JsonObject CleanRetainedTypeFixture(ISldWorks app, DocumentTypeFixture fixture, JsonElement retained,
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

    private static string SampleCreatedType(ModelDoc2 model, CancellationToken cancel)
    {
        var standard = ReadModelState.Capture(model, true, cancel);
        var ext = model.Extension;
        try
        {
            if (ext.ListExternalFileReferencesCount() != 0 ||
                ComObjects.AsStrings(ext.GetDependencies(false, false, false, true, false)).Length != 0)
                throw new IOException("The fixture has external references.");
        }
        finally { ComObjects.Release(ext); }

        if (model is AssemblyDoc assembly && assembly.GetComponentCount(false) == 0)
            return Hash(new { standard.Configuration, standard.Content, Configurations = ComObjects.AsStrings(model.GetConfigurationNames()) });
        if (model is not DrawingDoc drawing || ComObjects.AsStrings(drawing.GetSheetNames()) is not [var sheetName])
            throw new IOException("Use an empty assembly or a drawing with one sheet.");
        var sheet = drawing.GetCurrentSheet() as Sheet;
        var sheetView = drawing.GetFirstView() as View;
        object? next = null;
        try
        {
            if (sheet is null || sheetView is null || (next = sheetView.GetNextView()) is not null)
                throw new IOException("Drawing recovery rehearsal requires a single sheet without model views.");
            return Hash(new { standard.Content, Sheet = sheetName, Format = sheet.GetTemplateName(), Properties = sheet.GetProperties2() });
        }
        finally
        {
            ComObjects.Release(next);
            ComObjects.Release(sheetView);
            ComObjects.Release(sheet);
        }
    }
}
#endif
