using SolidWorks.Interop.sldworks;
using SwAgent.Core.Safety;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>A document about to be saved for the first time.</summary>
/// <param name="Source">The unsaved document.</param>
/// <param name="OwnAssembly">The save set's own assembly, which holds the set's unsaved parts and has its own checked inventory.</param>
internal sealed record FirstSaveSource(ModelDoc2 Source, ModelDoc2? OwnAssembly = null);

/// <summary>What a first save's receipt says about its destination.</summary>
/// <param name="Vacant">Whether no file was there.</param>
/// <param name="Unread">The open documents with a sub-assembly that was not read, where the proof replaced the ownership check.</param>
/// <param name="Notes">Holders of the new file's name, found where the ownership check passed, so nothing was refused.</param>
internal sealed record FirstSaveDestinationResult(bool Vacant, string[] Unread, string[] Notes)
{
    /// <summary>What the user should know before approving: the risk below sub-assemblies that were not read, and the notes.</summary>
    /// <returns>One sentence each.</returns>
    internal string[] Advice() => Unread.Length == 0 ? Notes
        : [$"{WritePreflight.UnreadRisk} Not read: {string.Join(", ", Unread.Select(name => $"'{name}'"))}.", .. Notes];
}

/// <summary>
/// What makes a first save to a file that does not exist safe beside open documents whose unloaded sub-assemblies were not read
/// (docs/spikes/checked-write-refusals.md section 2): no open document holds the unsaved document, and none has the new file's
/// name. Whatever cannot be read refuses. Runs on the STA.
/// </summary>
internal static class FirstSaveDestination
{
    /// <summary>
    /// Which open documents hold or list another file of the new file's name, as a path. It refuses nothing: what cannot be read
    /// is noted too.
    /// </summary>
    /// <param name="app">The attached SolidWorks.</param>
    /// <param name="destination">The file about to be saved.</param>
    /// <param name="cancel">Stops the inspection.</param>
    /// <returns>One sentence per finding.</returns>
    internal static string[] NameNotes(ISldWorks app, string destination, CancellationToken cancel)
    {
        var leaf = Path.GetFileName(destination);
        var notes = new List<string>();
        object?[] documents = [];
#pragma warning disable CA1031 // A note never fails a save that the ownership check passed.
        try
        {
            documents = ComObjects.AsArray(app.GetDocuments());
            foreach (var document in documents.OfType<ModelDoc2>())
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    var holder = document.GetTitle();
                    Note(document.GetPathName() ?? "", holder);
                    if (document is AssemblyDoc assembly)
                        foreach (var component in ComObjects.AsArray(assembly.GetComponents(false)))
                        {
                            if (component is Component2 occurrence)
                                Note(occurrence.GetPathName() ?? "", holder);
                            ComObjects.Release(component);
                        }
                    var extension = document.Extension;
                    try
                    {
                        var pairs = ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false));
                        for (var index = 1; index < pairs.Length; index += 2)
                            Note(pairs[index], holder);
                    }
                    finally { ComObjects.Release(extension); }
                }
                catch (Exception unread) when (unread is not OperationCanceledException)
                {
                    notes.Add($"An open document could not be checked for the file name '{leaf}': {unread.Message}");
                }
            }
        }
        catch (Exception unread) when (unread is not OperationCanceledException)
        {
            notes.Add($"The open documents could not be checked for the file name '{leaf}': {unread.Message}");
        }
        finally
        {
            foreach (var document in documents)
                ComObjects.Release(document);
        }
#pragma warning restore CA1031
        return [.. notes.Distinct(StringComparer.Ordinal)];

        void Note(string path, string holder)
        {
            if (path.Length != 0 && string.Equals(Path.GetFileName(path), leaf, StringComparison.OrdinalIgnoreCase))
                notes.Add($"'{holder}' holds or lists '{path}', which has the same file name as the new file. SolidWorks keeps one " +
                    "document per file name.");
        }
    }

    /// <summary>Requires both, over every open document, visible or not.</summary>
    /// <returns>The open documents, by path or title, with a sub-assembly that is not loaded and so was not read.</returns>
    /// <param name="app">The attached SolidWorks.</param>
    /// <param name="save">The document to be saved.</param>
    /// <param name="destination">The file it will be saved as.</param>
    /// <param name="cancel">Stops the inspection.</param>
    internal static string[] RequireUnheld(ISldWorks app, FirstSaveSource save, string destination, CancellationToken cancel)
    {
        var leaf = Path.GetFileName(destination);
        var title = save.Source.GetTitle();
        var unread = new List<string>();
        var documents = ComObjects.AsArray(app.GetDocuments());
        try
        {
            if (documents.Length != app.GetDocumentCount())
                throw new IOException("The open document inventory could not be confirmed.");
            var sources = 0;
            foreach (var item in documents)
            {
                cancel.ThrowIfCancellationRequested();
                if (item is not ModelDoc2 document)
                    throw new IOException("An open document could not be read.");
                if (Same(document, save.Source))
                {
                    sources++;
                    continue;
                }
                var holder = document.GetTitle();
                var path = document.GetPathName() ?? "";
                RequireOtherName(path, holder);
                var label = path.Length == 0 ? holder : path;
                var own = save.OwnAssembly is { } assembly && Same(document, assembly);
                if (document is AssemblyDoc components)
                    RequireComponents(components, holder, label, own);
                else if (document is DrawingDoc drawing)
                    RequireViews(drawing, holder, label);
                if (!own)
                    RequireReferences(document, holder);
            }
            if (sources != 1)
                throw new IOException($"'{title}' could not be identified exactly once among the open documents.");
        }
        finally
        {
            foreach (var item in documents)
                ComObjects.Release(item);
        }

        return [.. unread.Distinct(StringComparer.OrdinalIgnoreCase)];

        // swObjectSame and swObjectNotSame; anything else proves neither.
        bool Same(object first, object second) => app.IsSame(first, second) switch
        {
            1 => true,
            0 => false,
            var answer => throw new IOException($"SolidWorks could not compare two documents ({answer}), so the holders of " +
                $"'{title}' cannot be identified."),
        };

        IOException Held(string holder, string how) =>
            new($"'{title}' cannot be saved for the first time while '{holder}' {how}. Close '{holder}' first.");

        void RequireOtherName(string path, string holder)
        {
            // The destination does not exist here, so a document that already names that very path refuses too.
            if (path.Length != 0 && string.Equals(Path.GetFileName(path), leaf, StringComparison.OrdinalIgnoreCase))
                throw SafetyRules.Attach(new IOException($"'{leaf}' is already the file name of '{path}', which '{holder}' holds. " +
                    "SolidWorks keeps one document per file name: save under another name."), SafetyRules.FloorSameNameDocument);
        }

        void RequireComponents(AssemblyDoc assembly, string holder, string label, bool own)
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
                        // An unsaved part has no file, so a component that is not loaded and has none may be it, whatever path
                        // SolidWorks reports for it.
                        if (model is null && !File.Exists(path))
                            throw Held(holder, $"has the component '{component.Name2}', which is not loaded and has no file at '{path}'");
                        if (model is null)
                            NoteUnread(path, label);
                        else if (Same(model, save.Source))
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

        // A sub-assembly that is not loaded: what lies below it is not listed (experiment 1c decides whether that needs more).
        void NoteUnread(string path, string label)
        {
            if (string.Equals(Path.GetExtension(path), ".sldasm", StringComparison.OrdinalIgnoreCase))
                unread.Add(label);
        }

        void RequireViews(DrawingDoc drawing, string holder, string label)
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
                            // A view with no model and no model name shows nothing.
                            if (model is null ? path.Length != 0 && !(Path.IsPathFullyQualified(path) && File.Exists(path))
                                    : Same(model, save.Source))
                                throw Held(holder, "shows it, or a model that cannot be identified, in a view");
                            if (model is null)
                                NoteUnread(path, label);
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

        // Name and path pairs. Only a complete path to an existing file proves a reference to be another, saved, document: a part
        // derived from the unsaved one lists it under some name without a path.
        void RequireReferences(ModelDoc2 document, string holder)
        {
            var extension = document.Extension;
            try
            {
                var pairs = ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false));
                if (pairs.Length % 2 != 0)
                    throw Held(holder, "returns an incomplete reference list");
                // A part mirrored from an unsaved part counts external references and lists none (experiment 1mirrored).
                if (pairs.Length == 0 && document is PartDoc && extension.ListExternalFileReferencesCount() != 0)
                    throw Held(holder, "has external references that it does not list, which could be it");
                for (var index = 0; index < pairs.Length; index += 2)
                {
                    var path = pairs[index + 1];
                    if (!AgentAssemblyReferences.IsSavedReference(path))
                        throw Held(holder, $"lists the reference '{pairs[index]}' without a complete path to an existing file, which could be it");
                    RequireOtherName(path, holder);
                }
            }
            finally { ComObjects.Release(extension); }
        }
    }
}
