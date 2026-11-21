#if HOLD_OFF_PROBE && CREATED_PART_WRITE_CANDIDATE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static partial class CreatedPartWrite
{
    private sealed record DocumentTypeFixture(string Kind, int Type, string TemplateExtension)
    {
        internal static DocumentTypeFixture Read(string? kind) => kind switch
        {
            "assembly" => new(kind, (int)swDocumentTypes_e.swDocASSEMBLY, ".ASMDOT"),
            "drawing" => new(kind, (int)swDocumentTypes_e.swDocDRAWING, ".DRWDOT"),
            _ => throw new ArgumentException("Choose assembly or drawing for this fixture."),
        };
    }

    internal static JsonObject ProbeDocumentType(ISldWorks app, JsonElement args, Func<bool> isHolding,
        CancellationToken cancel)
    {
        var fixture = DocumentTypeFixture.Read(args.GetProperty("newDocumentType").GetString());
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
        }
        finally { ComObjects.Release(model); }
    }

    private sealed class RetainCreatedTypeFixtureException : Exception;
}
#endif
