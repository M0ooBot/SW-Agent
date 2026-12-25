using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>A document about to be saved for the first time.</summary>
/// <param name="Source">The unsaved document.</param>
/// <param name="OwnAssembly">The save set's own assembly, which holds the set's unsaved parts and has its own checked inventory.</param>
internal sealed record FirstSaveSource(ModelDoc2 Source, ModelDoc2? OwnAssembly = null);

/// <summary>
/// What makes a first save to a file that does not exist safe beside open documents whose unloaded sub-assemblies were not read
/// (docs/spikes/checked-write-refusals.md section 2): no open document holds the unsaved document, and none has the new file's
/// name. Whatever cannot be read refuses. Runs on the STA.
/// </summary>
internal static class FirstSaveDestination
{
    /// <summary>Requires both, over every open document, visible or not.</summary>
    /// <param name="app">The attached SolidWorks.</param>
    /// <param name="save">The document to be saved.</param>
    /// <param name="destination">The file it will be saved as.</param>
    /// <param name="cancel">Stops the inspection.</param>
    internal static void RequireUnheld(ISldWorks app, FirstSaveSource save, string destination, CancellationToken cancel)
    {
        var leaf = Path.GetFileName(destination);
        var title = save.Source.GetTitle();
        var alias = Path.GetFileNameWithoutExtension(title);
        if (string.IsNullOrWhiteSpace(alias))
            throw new IOException("The unsaved document has no title, so its holders cannot be identified.");
        var documents = ComObjects.AsArray(app.GetDocuments());
        try
        {
            if (documents.Length != app.GetDocumentCount())
                throw new IOException("The open document inventory could not be confirmed.");
            foreach (var item in documents)
            {
                cancel.ThrowIfCancellationRequested();
                if (item is not ModelDoc2 document)
                    throw new IOException("An open document could not be read.");
                if (Same(document, save.Source))
                    continue;
                var holder = document.GetTitle();
                RequireOtherName(document.GetPathName() ?? "", holder);
                var own = save.OwnAssembly is { } assembly && Same(document, assembly);
                if (document is AssemblyDoc components)
                    RequireComponents(components, holder, own);
                else if (document is DrawingDoc drawing)
                    RequireViews(drawing, holder);
                if (!own)
                    RequireReferences(document, holder);
            }
        }
        finally
        {
            foreach (var item in documents)
                ComObjects.Release(item);
        }

        bool Same(object first, object second) => app.IsSame(first, second) == 1; // swObjectSame

        IOException Held(string holder, string how) =>
            new($"'{title}' cannot be saved for the first time while '{holder}' {how}. Close '{holder}' first.");

        void RequireOtherName(string path, string holder)
        {
            if (path.Length != 0 && string.Equals(Path.GetFileName(path), leaf, StringComparison.OrdinalIgnoreCase) &&
                !PathIdentity.Comparer.Equals(path, destination))
                throw SafetyRules.Attach(new IOException($"'{leaf}' is already the file name of '{path}', which '{holder}' holds. " +
                    "SolidWorks keeps one document per file name: save under another name."), SafetyRules.FloorSameNameDocument);
        }

        void RequireComponents(AssemblyDoc assembly, string holder, bool own)
        {
            var raw = assembly.GetComponents(false);
            var components = ComObjects.AsArray(raw);
            try
            {
                if (raw is not null and not object[] || components.Length != assembly.GetComponentCount(false))
                    throw Held(holder, "does not list all of its components");
                foreach (var value in components)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (value is not Component2 component)
                        throw Held(holder, "has a component that cannot be read");
                    var path = component.GetPathName() ?? "";
                    RequireOtherName(path, holder);
                    if (own)
                        continue;
                    if (!Path.IsPathFullyQualified(path))
                        throw Held(holder, $"has the component '{component.Name2}' without a complete file path");
                    var model = component.GetModelDoc2();
                    try
                    {
                        if (model is not null && Same(model, save.Source))
                            throw Held(holder, $"holds it as the component '{component.Name2}'");
                    }
                    finally { ComObjects.Release(model); }
                }
            }
            finally
            {
                foreach (var component in components)
                    ComObjects.Release(component);
            }
        }

        void RequireViews(DrawingDoc drawing, string holder)
        {
            var raw = drawing.GetViews();
            var sheets = ComObjects.AsArray(raw);
            try
            {
                if (raw is not object[] || sheets.Length != drawing.GetSheetCount())
                    throw Held(holder, "does not list all of its sheets");
                foreach (var sheet in sheets)
                {
                    var views = ComObjects.AsArray(sheet);
                    if (views.Length == 0)
                        throw Held(holder, "does not list the views of a sheet");
                    for (var index = 1; index < views.Length; index++) // Entry zero is the sheet itself.
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (views[index] is not View view)
                            throw Held(holder, "has a view that cannot be read");
                        var path = view.GetReferencedModelName() ?? "";
                        RequireOtherName(path, holder);
                        var model = view.ReferencedDocument;
                        try
                        {
                            if (model is null ? !Path.IsPathFullyQualified(path) : Same(model, save.Source))
                                throw Held(holder, "shows it, or a model that cannot be identified, in a view");
                        }
                        finally { ComObjects.Release(model); }
                    }
                }
            }
            finally
            {
                foreach (var sheet in sheets)
                    foreach (var view in ComObjects.AsArray(sheet))
                        ComObjects.Release(view);
            }
        }

        // Name and path pairs. A complete path to an existing file is another, saved, document.
        void RequireReferences(ModelDoc2 document, string holder)
        {
            var extension = document.Extension;
            try
            {
                var pairs = ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false));
                if (pairs.Length % 2 != 0)
                    throw Held(holder, "returns an incomplete reference list");
                for (var index = 0; index < pairs.Length; index += 2)
                {
                    var path = pairs[index + 1];
                    if (Path.IsPathFullyQualified(path) && File.Exists(path))
                        continue;
                    if (Named(pairs[index]) || Named(path))
                        throw Held(holder, "lists it as a reference");
                }
            }
            finally { ComObjects.Release(extension); }
        }

        bool Named(string reference) =>
            string.Equals(Path.GetFileNameWithoutExtension(reference), alias, StringComparison.OrdinalIgnoreCase);
    }
}
