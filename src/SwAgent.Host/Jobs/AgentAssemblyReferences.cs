using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using System.Runtime.InteropServices;
using System.Text.Json;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

internal static class AgentAssemblyReferences
{
    internal sealed record Occurrence(string Name, string Path, string Configuration, int Suppression,
        bool Virtual, Guid? Model, double[]? Transform);

    internal static Occurrence[] Read(AssemblyDoc assembly, UiDocumentScope? identities, CancellationToken cancel)
    {
        using var reads = JobCommandScope.Reads();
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
                    Value = LivePartStructure.Unsigned(dimension.Value),
                }).OrderBy(dimension => dimension.Name, StringComparer.Ordinal).ThenBy(dimension => dimension.Value),
                // A transform entry at zero can come back as "-0" (LivePartStructure.Unsigned).
                Occurrences = occurrences.Select(occurrence => occurrence with
                {
                    Transform = occurrence.Transform?.Select(LivePartStructure.Unsigned).ToArray(),
                }),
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
        CancellationToken cancel) => ReadHolder(holder, identities, cancel).BlockerFor(target);

    /// <summary>
    /// One reference a holder document has, in the order the close check reads it: either a reference that could identify a target
    /// (by its loaded model or by a path or name), or a blocker that holds whatever the target is (an unreadable reference).
    /// </summary>
    /// <param name="Message">What the close refusal says.</param>
    /// <param name="Model">The referenced model's identity when it is loaded, or null.</param>
    /// <param name="Names">The paths or names that could identify a target.</param>
    /// <param name="Blocks">Whether it blocks every target.</param>
    internal readonly record struct HolderReference(string Message, Guid? Model, string[] Names, bool Blocks);

    /// <summary>
    /// Every reference one open document has, read once, so a cleanup can check each of its artifacts against all holders without
    /// reading every holder again per artifact. <see cref="BlockerFor"/> answers exactly what <see cref="CloseBlocker"/> does.
    /// </summary>
    /// <param name="References">The references, in reading order.</param>
    internal sealed record HolderReferences(HolderReference[] References)
    {
        /// <summary>Why the holder could depend on the target, or null when it does not.</summary>
        /// <param name="target">The owned document.</param>
        /// <returns>The reason, or null.</returns>
        internal string? BlockerFor(UiDocument target) => References.FirstOrDefault(reference => reference.Blocks ||
            reference.Model == target.Identity || reference.Names.Any(name => MatchesReference(name, target))).Message;
    }

    /// <summary>Reads every reference one open document has (<see cref="HolderReferences"/>).</summary>
    /// <param name="holder">The document.</param>
    /// <param name="identities">The UI identities of this pass.</param>
    /// <param name="cancel">Cancels between reads.</param>
    /// <returns>The references.</returns>
    internal static HolderReferences ReadHolder(ModelDoc2 holder, UiDocumentScope identities, CancellationToken cancel)
    {
        var references = new List<HolderReference>();
        try
        {
            if (holder is AssemblyDoc assembly)
            {
                var configurations = ComObjects.AsStrings(holder.GetConfigurationNames());
                if (configurations.Length != 1)
                    return Blocked("references in inactive assembly configurations could not be verified");
                foreach (var occurrence in Read(assembly, identities, cancel))
                {
                    references.Add(new($"component '{occurrence.Name}' references the owned document", occurrence.Model, [occurrence.Path], false));
                    if (occurrence.Model is null && !IsSavedReference(occurrence.Path))
                        references.Add(new($"component '{occurrence.Name}' has an unreadable reference", null, [], true));
                    if (occurrence.Virtual && occurrence.Model is null)
                        references.Add(new($"virtual component '{occurrence.Name}' has an unreadable reference", null, [], true));
                }
            }
            if (holder is DrawingDoc drawing)
                ReadDrawing(drawing, identities, references, cancel);
            foreach (var reference in ReadScope.ReadLivePairs(holder, holder.GetTitle()))
            {
                references.Add(new($"external reference '{reference.Name}' could identify the owned document", null, [reference.Path, reference.Name], false));
                if (!IsSavedReference(reference.Path))
                    references.Add(new($"external reference '{reference.Name}' has an unreadable path", null, [], true));
            }
            return new([.. references]);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or COMException)
        {
            return Blocked($"its references could not be read ({error.Message})");
        }

        HolderReferences Blocked(string why) => new([.. references, new(why, null, [], true)]);
    }

    private static void ReadDrawing(DrawingDoc drawing, UiDocumentScope identities, List<HolderReference> references,
        CancellationToken cancel)
    {
        var raw = drawing.GetViews();
        var sheets = ComObjects.AsArray(raw);
        try
        {
            if (raw is not object[] || sheets.Length != drawing.GetSheetCount())
            {
                references.Add(new("its drawing sheet view inventory was unavailable", null, [], true));
                return;
            }
            foreach (var sheet in sheets)
            {
                var views = ComObjects.AsArray(sheet);
                if (sheet is not object[] || views.Length == 0)
                {
                    references.Add(new("a drawing sheet view inventory was unavailable", null, [], true));
                    return;
                }
                for (int i = 1; i < views.Length; i++) // Entry zero is the sheet itself.
                {
                    cancel.ThrowIfCancellationRequested();
                    if (views[i] is not View view)
                    {
                        references.Add(new("a drawing view reference was unreadable", null, [], true));
                        return;
                    }
                    var loaded = view.ReferencedDocument;
                    try
                    {
                        var path = view.GetReferencedModelName() ?? "";
                        references.Add(new($"drawing view '{view.GetName2()}' references the owned document",
                            loaded is null ? null : identities.Identify(loaded).Identity, [path], false));
                        if (loaded is null && !IsSavedReference(path))
                            references.Add(new($"drawing view '{view.GetName2()}' has an unreadable reference", null, [], true));
                    }
                    finally { ComObjects.Release(loaded); }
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
