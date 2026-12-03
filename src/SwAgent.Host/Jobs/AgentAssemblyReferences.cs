using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SwAgent.Host.Jobs;

internal static class AgentAssemblyReferences
{
    internal sealed record Occurrence(string Name, string Path, string Configuration, int Suppression,
        bool Virtual, Guid? Model, double[]? Transform);

    internal static Occurrence[] Read(AssemblyDoc assembly, UiDocumentScope? identities, CancellationToken cancel)
    {
        var raw = assembly.GetComponents(false);
        if (raw is not null and not object[])
            throw new IOException("SolidWorks returned an unreadable assembly occurrence inventory.");
        var components = ComObjects.AsArray(raw);
        try
        {
            if (assembly.GetComponentCount(false) != components.Length)
                throw new IOException("SolidWorks did not return the complete active occurrence inventory.");
            return components.Select(value =>
            {
                cancel.ThrowIfCancellationRequested();
                if (value is not Component2 component)
                    throw new IOException("SolidWorks did not expose an exact component occurrence.");
                var loaded = component.GetModelDoc2();
                var transform = component.Transform2;
                try
                {
                    if (loaded is not null and not ModelDoc2 || string.IsNullOrWhiteSpace(component.Name2) ||
                        string.IsNullOrWhiteSpace(component.ReferencedConfiguration))
                        throw new IOException("The assembly component identity is incomplete.");
                    var matrix = transform?.ArrayData;
                    if (matrix is not null and not double[] ||
                        matrix is double[] values && values.Any(value => !double.IsFinite(value)))
                        throw new IOException($"The component '{component.Name2}' returned an unreadable transform.");
                    return new Occurrence(component.Name2, component.GetPathName() ?? "", component.ReferencedConfiguration,
                        component.GetSuppression2(), component.IsVirtual,
                        loaded is ModelDoc2 model ? identities?.Identify(model).Identity : null,
                        (double[]?)matrix);
                }
                finally
                {
                    ComObjects.Release(transform);
                    ComObjects.Release(loaded);
                }
            }).OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        }
        finally
        {
            foreach (var component in components)
                ComObjects.Release(component);
        }
    }

    internal static string Content(ModelDoc2 model, CancellationToken cancel)
    {
        if (model is not AssemblyDoc assembly)
            throw new IOException("The assembly content witness requires an assembly.");
        var state = ReadModelState.Capture(model, full: true, cancel);
        var occurrences = Read(assembly, identities: null, cancel);
        var equations = model.GetEquationMgr();
        try
        {
            if (equations is null)
                throw new IOException("SolidWorks did not provide the assembly equation manager.");
            return JsonSerializer.Serialize(new
            {
                state.Configuration,
                state.Content!.Features,
                state.Content.Properties,
                Dimensions = state.Content.Dimensions.Select(dimension => dimension with
                {
                    Name = RemoveDocumentSuffix(dimension.Name),
                }).OrderBy(dimension => dimension.Name, StringComparer.Ordinal).ThenBy(dimension => dimension.Value),
                Occurrences = occurrences,
                Equations = Enumerable.Range(0, equations.GetCount()).Select(i => equations.get_Equation(i)).ToArray(),
            });
        }
        finally { ComObjects.Release(equations); }
    }

    private static string RemoveDocumentSuffix(string name)
    {
        var last = name.LastIndexOf('@');
        return last > name.IndexOf('@') ? name[..last] : name;
    }

    internal static string? CloseBlocker(ModelDoc2 holder, UiDocument target, UiDocumentScope identities,
        CancellationToken cancel)
    {
        try
        {
            if (holder is AssemblyDoc assembly)
            {
                var configurations = ComObjects.AsStrings(holder.GetConfigurationNames());
                if (configurations.Length != 1)
                    return "references in inactive assembly configurations could not be verified";
                foreach (var occurrence in Read(assembly, identities, cancel))
                {
                    if (occurrence.Model == target.Identity || MatchesReference(occurrence.Path, target))
                        return $"component '{occurrence.Name}' references the owned document";
                    if (occurrence.Model is null && !IsSavedReference(occurrence.Path))
                        return $"component '{occurrence.Name}' has an unreadable reference";
                    if (occurrence.Virtual && occurrence.Model is null)
                        return $"virtual component '{occurrence.Name}' has an unreadable reference";
                }
            }
            if (holder is DrawingDoc drawing && DrawingBlocker(drawing, target, identities, cancel) is { } drawingBlocker)
                return drawingBlocker;
            var references = ReadScope.ReadLivePairs(holder, holder.GetTitle());
            foreach (var reference in references)
            {
                if (MatchesReference(reference.Path, target) || MatchesReference(reference.Name, target))
                    return $"external reference '{reference.Name}' could identify the owned document";
                if (!IsSavedReference(reference.Path))
                    return $"external reference '{reference.Name}' has an unreadable path";
            }
            return null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or COMException)
        {
            return $"its references could not be read ({error.Message})";
        }
    }

    private static string? DrawingBlocker(DrawingDoc drawing, UiDocument target, UiDocumentScope identities,
        CancellationToken cancel)
    {
        var raw = drawing.GetViews();
        var sheets = ComObjects.AsArray(raw);
        try
        {
            if (raw is not object[] || sheets.Length != drawing.GetSheetCount())
                return "its drawing sheet view inventory was unavailable";
            foreach (var sheet in sheets)
            {
                var views = ComObjects.AsArray(sheet);
                if (sheet is not object[] || views.Length == 0)
                    return "a drawing sheet view inventory was unavailable";
                for (int i = 1; i < views.Length; i++) // Entry zero is the sheet itself.
                {
                    cancel.ThrowIfCancellationRequested();
                    if (views[i] is not View view)
                        return "a drawing view reference was unreadable";
                    var loaded = view.ReferencedDocument;
                    try
                    {
                        var path = view.GetReferencedModelName() ?? "";
                        if (loaded is not null && identities.Identify(loaded).Identity == target.Identity ||
                            MatchesReference(path, target))
                            return $"drawing view '{view.GetName2()}' references the owned document";
                        if (loaded is null && !IsSavedReference(path))
                            return $"drawing view '{view.GetName2()}' has an unreadable reference";
                    }
                    finally { ComObjects.Release(loaded); }
                }
            }
            return null;
        }
        finally
        {
            foreach (var sheet in sheets)
                foreach (var view in ComObjects.AsArray(sheet))
                    ComObjects.Release(view);
        }
    }

    internal static bool MatchesReference(string path, UiDocument target)
    {
        if (path.Length == 0)
            return false;
        if (Path.IsPathFullyQualified(path))
            return target.Path.Length != 0 && PathIdentity.Comparer.Equals(path, target.Path);
        return PathIdentity.Comparer.Equals(Path.GetFileNameWithoutExtension(path),
            Path.GetFileNameWithoutExtension(target.Title));
    }

    internal static bool IsSavedReference(string path) =>
        Path.IsPathFullyQualified(path) && !path.Contains('^') && File.Exists(path);
}
