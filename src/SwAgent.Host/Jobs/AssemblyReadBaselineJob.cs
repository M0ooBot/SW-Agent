#if DEBUG
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Records the SolidWorks API's raw read evidence for the SPEC/08 assembly fixture.</summary>
internal static class AssemblyReadBaselineJob
{
    internal const string Name = "assemblyReadBaseline";

    internal static JsonObject Run(AttachedInstance instance, JsonElement input, CancellationToken cancel)
    {
        var args = new Payload(input, Name);
        var path = args.RequiredString("path");
        var pid = args.RequiredInt("pid", 1, int.MaxValue);
        var started = DateTimeOffset.Parse(args.RequiredString("started"), CultureInfo.InvariantCulture);
        args.RejectUnknown();
        if (instance.Pid != pid || instance.Started != started || instance.App is not ISldWorks app)
            throw new KitArgumentException("The assembly baseline requires the exact pinned SolidWorks process generation.", nameof(input));
        if (!Path.IsPathFullyQualified(path) || DocTypes.FromPath(path) is not (DocType.Part or DocType.Assembly))
            throw new KitArgumentException("Pass an absolute Windows path to a part or assembly from the disposable fixture.", nameof(input));

        using var identities = new UiDocumentScope();
        var open = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var inventory = new JsonArray();
            var ids = new HashSet<Guid>();
            ModelDoc2? target = null;
            foreach (var item in open)
            {
                cancel.ThrowIfCancellationRequested();
                if (item is not ModelDoc2 doc)
                    continue;
                var identity = identities.Identify(doc);
                ids.Add(identity.Identity);
                inventory.Add(new JsonObject
                {
                    ["path"] = identity.Path, ["title"] = identity.Title,
                    ["identity"] = identity.Identity.ToString(), ["visible"] = doc.Visible,
                    ["dirty"] = doc.GetSaveFlag(),
                });
                if (string.Equals(identity.Path, path, StringComparison.OrdinalIgnoreCase))
                    target = doc;
            }

            return new JsonObject
            {
                ["summary"] = "Recorded non-resolving assembly fixture evidence.",
                ["inventory"] = inventory,
                ["active"] = identities.Active(app)?.Identity.ToString(),
                ["activeSelection"] = Capture(() => ActiveSelection(app)),
                ["targetLoaded"] = target is not null,
                ["documentDependencies"] = Capture(() => ScalarArray(app.GetDocumentDependencies2(path, false, false, false))),
                ["extensionDependencies"] = target is null ? null : Capture(() => ExtensionDependencies(target)),
                ["externalReferences"] = target is PartDoc ? Capture(() => ExternalReferences(target)) : null,
                ["occurrences"] = target is AssemblyDoc
                    ? Capture(() => Occurrences(target, identities, ids, cancel)) : null,
            };
        }
        finally
        {
            foreach (var item in open)
                ComObjects.Release(item);
        }
    }

    private static JsonObject? ActiveSelection(ISldWorks app)
    {
        var active = app.ActiveDoc;
        try
        {
            if (active is not ModelDoc2 model)
                return null;
            var selectionObject = model.SelectionManager;
            ModelDocExtension? extension = null;
            try
            {
                var result = new JsonObject { ["path"] = model.GetPathName(), ["title"] = model.GetTitle() };
                if (selectionObject is not SelectionMgr selection)
                {
                    result["error"] = "Selection unavailable for this document.";
                    return result;
                }

                var count = selection.GetSelectedObjectCount2(-1);
                if (count < 0)
                {
                    result["error"] = "Selection count unavailable for this document.";
                    return result;
                }

                extension = model.Extension;
                var picks = new JsonArray();
                result["picks"] = picks;
                for (var index = 1; index <= count; index++)
                {
                    var pick = new JsonObject
                    {
                        ["type"] = Capture(() => JsonValue.Create(selection.GetSelectedObjectType3(index, -1))),
                        ["mark"] = Capture(() => JsonValue.Create(selection.GetSelectedObjectMark(index))),
                        ["persistentRef"] = Capture(() => SelectionReference(selection, extension, index)),
                    };
                    picks.Add(pick);
                }
                return result;
            }
            finally
            {
                ComObjects.Release(extension);
                ComObjects.Release(selectionObject);
            }
        }
        finally { ComObjects.Release(active); }
    }

    private static JsonNode SelectionReference(SelectionMgr selection, ModelDocExtension extension, int index)
    {
        var entity = selection.GetSelectedObject6(index, -1);
        try
        {
            return entity is not null && extension.GetPersistReference3(entity) is byte[] { Length: > 0 } reference
                ? JsonValue.Create(Convert.ToBase64String(reference))
                : new JsonObject { ["error"] = "The selected entity has no persistent reference." };
        }
        finally { ComObjects.Release(entity); }
    }

    private static JsonArray ExtensionDependencies(ModelDoc2 model)
    {
        var extension = model.Extension;
        try { return ScalarArray(extension.GetDependencies(false, false, false, true, false)); }
        finally { ComObjects.Release(extension); }
    }

    private static JsonObject ExternalReferences(ModelDoc2 model)
    {
#pragma warning disable CS0618 // SPEC/08 asks to record this method's baseline result.
        model.ListExternalFileReferences2(out var models, out var components, out var features, out var types,
            out var statuses, out var entities, out var featureComponents);
#pragma warning restore CS0618
        return new JsonObject
        {
            ["modelPathName"] = ScalarArray(models), ["componentPathName"] = ScalarArray(components),
            ["feature"] = ScalarArray(features), ["dataType"] = ScalarArray(types),
            ["status"] = ScalarArray(statuses), ["refEntity"] = ScalarArray(entities),
            ["featCom"] = ScalarArray(featureComponents),
        };
    }

    private static JsonObject Occurrences(ModelDoc2 assembly, UiDocumentScope identities, HashSet<Guid> inventory, CancellationToken cancel)
    {
        // Use the same non-resolving root and child calls as LiveReferenceInventory.
        var manager = assembly.ConfigurationManager;
        Configuration? configuration = null;
        Component2? root = null;
        try
        {
            configuration = manager?.ActiveConfiguration;
            root = configuration?.GetRootComponent3(false);
            var rows = new JsonArray();
            if (root is not null)
                Visit(root, parentName: null, depth: 0, rows);
            return new JsonObject { ["rootAvailable"] = root is not null, ["rows"] = rows };
        }
        finally
        {
            ComObjects.Release(root);
            ComObjects.Release(configuration);
            ComObjects.Release(manager);
        }

        void Visit(Component2 parent, string? parentName, int depth, JsonArray rows)
        {
            if (depth > 128)
                throw new InvalidOperationException("The assembly component tree exceeded 128 levels.");
            cancel.ThrowIfCancellationRequested();
            object?[] children;
            try { children = ComObjects.AsArray(parent.GetChildren()); }
            catch (COMException error)
            {
                rows.Add(new JsonObject { ["parent"] = parentName, ["childrenError"] = ApiError(error) });
                return;
            }
            try
            {
                foreach (var item in children)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (item is not Component2 component)
                    {
                        rows.Add(new JsonObject { ["parent"] = parentName, ["error"] = "Unrecognized component." });
                        continue;
                    }

                    var row = new JsonObject
                    {
                        ["name"] = Capture(() => JsonValue.Create(component.Name2)),
                        ["parent"] = parentName,
                        ["depth"] = depth,
                        ["path"] = Capture(() => JsonValue.Create(component.GetPathName())),
                        ["referencedConfiguration"] = Capture(() => JsonValue.Create(component.ReferencedConfiguration)),
                        ["suppression"] = Capture(() => JsonValue.Create(component.GetSuppression2())),
                        ["suppressed"] = Capture(() => JsonValue.Create(component.IsSuppressed())),
                        ["virtual"] = Capture(() => JsonValue.Create(component.IsVirtual)),
                    };
                    rows.Add(row);
                    if (row["path"] is JsonValue pathValue && pathValue.TryGetValue<string>(out var path) && !string.IsNullOrEmpty(path))
                        row["backingFileExists"] = File.Exists(path);

                    object? model = null;
                    try
                    {
                        model = component.GetModelDoc2();
                        if (model is ModelDoc2 doc)
                        {
                            var identity = identities.Identify(doc);
                            row["modelIdentity"] = identity.Identity.ToString();
                            row["modelPath"] = identity.Path;
                            row["modelInGetDocuments"] = inventory.Contains(identity.Identity);
                            row["modelActiveConfiguration"] = Capture(() =>
                                JsonValue.Create(KitReader.ActiveConfigurationOf(doc, DocTypes.FromSolidWorks(doc.GetType()))));
                        }
                        else
                            row["modelIdentity"] = null;
                    }
                    catch (COMException error)
                    {
                        row["modelError"] = ApiError(error);
                    }
                    finally { ComObjects.Release(model); }
                    var name = row["name"] is JsonValue nameValue ? nameValue.GetValue<string>() : null;
                    Visit(component, name, depth + 1, rows);
                }
            }
            finally
            {
                foreach (var item in children)
                    ComObjects.Release(item);
            }
        }
    }

    private static JsonNode? Capture(Func<JsonNode?> read)
    {
        try { return read(); }
        catch (COMException error) { return ApiError(error); }
    }

    private static JsonObject ApiError(COMException error) =>
        new() { ["error"] = error.Message, ["hresult"] = error.HResult };

    private static JsonArray ScalarArray(object? raw)
    {
        var result = new JsonArray();
        foreach (var item in ComObjects.AsArray(raw))
        {
            result.Add(item switch
            {
                null => null,
                string text => JsonValue.Create(text),
                int value => JsonValue.Create(value),
                short value => JsonValue.Create(value),
                _ => JsonValue.Create($"Unexpected {item.GetType().Name}"),
            });
            ComObjects.Release(item);
        }
        return result;
    }
}
#endif
