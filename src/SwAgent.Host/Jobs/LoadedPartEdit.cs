using System.Globalization;
using System.Text.Json.Serialization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Core.Paths;
using SwAgent.Core.Timing;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// A live edit of a part that visible open assemblies reference (SPEC/11 §6.4, issue #12 ask 4). The generalization of the
/// loaded-child dimension write: the part's loaded model is edited in place, never through a second copy; afterwards each
/// referencing assembly is rebuilt once with <c>EditRebuild3</c> (never <c>ForceRebuild3</c> on an assembly, gotcha 93) and
/// reported as dirtied. Each referencing assembly may turn dirty and change its update stamp, but must keep its structure
/// (<see cref="ParentSnapshot"/>); and the part and every referencing assembly must keep their health (no sketch left in edit, no moved rollback bar,
/// no new rebuild error). Users leave rollback bars up on purpose (#25), so only a change fails.
/// </summary>
/// <param name="Parents">The referencing assemblies as preflight observed them, in a stable order.</param>
/// <param name="Dependents">
/// The other open documents that depend on the part, as preflight observed them (<see cref="FindDependents"/>): parts derived from it
/// (an inserted or mirrored part, any external-reference parent), assemblies that hold it below a referencing assembly, and documents
/// with an in-context reference to a referencing assembly. They get the treatment of the referencing assemblies: each may turn dirty
/// and change its stamp but keeps its structure and health, is rebuilt once, and is reported as dirtied. Null when there are none.
/// </param>
/// <param name="RebuildOrder">
/// With dependents, every referencing document by <see cref="NameOf"/>, in dependency order: each after every document it depends on
/// (<see cref="Order"/>). Null without dependents, when the referencing assemblies are rebuilt in their own order.
/// </param>
/// <param name="LeaveDependents">
/// True in Guarded for a visible part that only derived documents depend on (no referencing assembly): the dependents are left as
/// they are, not rebuilt or dirtied, and reported as stale (SPEC/11 §6.4 item 7). Rebuilding them needs the waiver of Ask or Auto.
/// </param>
internal sealed record LoadedPartEdit(AgentDocumentState[] Parents,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentDocumentState[]? Dependents = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? RebuildOrder = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LeaveDependents = false)
{
    /// <summary>Every referencing document the edit lets change: the dependents, then the referencing assemblies.</summary>
    internal AgentDocumentState[] Referencing => [.. Dependents ?? [], .. Parents];

    /// <summary>
    /// The documents the edit rebuilds once, in order: <see cref="RebuildOrder"/> when the plan has dependents, else the referencing
    /// assemblies. A name the plan's documents do not carry fails, which the bridge's plan check already refuses.
    /// </summary>
    internal AgentDocumentState[] Rebuilt => LeaveDependents || RebuildOrder is null ? Parents :
        [.. RebuildOrder.Select(name => Referencing.FirstOrDefault(document => PathIdentity.Comparer.Equals(NameOf(document), name)) ??
            throw new IOException($"The plan's rebuild order names '{name}', which is not one of its referencing documents."))];

    /// <summary>A referencing document's name in results: its path, or <c>doc:</c> and the title of an untitled one.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The name.</returns>
    internal static string NameOf(AgentDocumentState document) => document.Path.Length != 0 ? document.Path : "doc:" + document.Title;

    /// <summary>One open document and the saved paths it immediately depends on.</summary>
    /// <param name="State">The document.</param>
    /// <param name="Dependencies">The saved paths of its immediate dependencies.</param>
    internal sealed record DependencyNode(AgentDocumentState State, string[] Dependencies);

    /// <summary>
    /// Every open part and assembly with its immediate dependencies (<c>IModelDocExtension.GetDependencies</c>), in one pass over the
    /// open documents. Drawings, which hold views, are left to the holders.
    /// </summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="cancel">Cancels between reads.</param>
    /// <returns>The documents, in SolidWorks' order.</returns>
    internal static DependencyNode[] ReadDependencies(ISldWorks app, CancellationToken cancel)
    {
        using var phase = JobMeasurements.PhaseUnlessInPhase("dependencies");
        using var reads = JobCommandScope.Reads();
        var documents = AgentDocuments.OpenDocuments(app);
        try
        {
            var nodes = new List<DependencyNode>(documents.Length);
            foreach (var document in documents)
            {
                cancel.ThrowIfCancellationRequested();
                if (document.State.Type is not ((int)swDocumentTypes_e.swDocPART or (int)swDocumentTypes_e.swDocASSEMBLY))
                    continue;
                var extension = document.Model.Extension;
                try
                {
                    var pairs = ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false));
                    nodes.Add(new(document.State, [.. pairs.Where((_, index) => (index & 1) == 1)]));
                }
                finally { ComObjects.Release(extension); }
            }
            return [.. nodes];
        }
        finally
        {
            foreach (var document in documents)
                document.Dispose();
        }
    }

    /// <summary>
    /// The open documents that depend on a saved part (S6 finding 2), other than the part and its referencing assemblies, and the order
    /// in which every referencing document is rebuilt. A document depends on the part when its immediate dependencies name the part, a
    /// referencing assembly (an in-context reference to it) or a document already found.
    /// </summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="path">The part's saved path.</param>
    /// <param name="holders">The referencing assemblies (<see cref="Holders"/>): saved paths, or titles of untitled ones.</param>
    /// <param name="cancel">Cancels between reads.</param>
    /// <returns>The dependents, and the rebuild order of the dependents and the referencing assemblies; none and null without dependents.</returns>
    internal static (AgentDocumentState[] Dependents, string[]? Order) FindDependents(ISldWorks app, string path,
        IReadOnlyList<string> holders, CancellationToken cancel) => Plan(path, holders, ReadDependencies(app, cancel));

    /// <summary>The pure part of <see cref="FindDependents(ISldWorks, string, IReadOnlyList{string}, CancellationToken)"/>.</summary>
    /// <param name="path">The part's saved path.</param>
    /// <param name="holders">The referencing assemblies: saved paths, or titles of untitled ones.</param>
    /// <param name="nodes">The open documents with their immediate dependencies.</param>
    /// <returns>The dependents, and the rebuild order; none and null without dependents.</returns>
    internal static (AgentDocumentState[] Dependents, string[]? Order) Plan(string path, IReadOnlyList<string> holders,
        IReadOnlyList<DependencyNode> nodes)
    {
        string[] parentNames = [.. holders.Select(holder => Path.IsPathFullyQualified(holder) ? holder : "doc:" + holder)];
        var others = nodes.Where(node => !PathIdentity.Comparer.Equals(node.State.Path, path) &&
            !parentNames.Contains(NameOf(node.State), PathIdentity.Comparer)).ToArray();
        var dependents = Closure(path, [.. holders.Where(Path.IsPathFullyQualified)], others);
        if (dependents.Length == 0)
            return ([], null);
        var dependentNodes = dependents.Select(dependent => others.First(node => node.State == dependent));
        var parentNodes = parentNames.Select(name => nodes.FirstOrDefault(node => PathIdentity.Comparer.Equals(NameOf(node.State), name))).OfType<DependencyNode>();
        var order = Order([.. dependentNodes, .. parentNodes]);
        // A referencing assembly the pass did not see is still rebuilt, last.
        return (dependents, [.. order, .. parentNames.Where(name => !order.Contains(name, PathIdentity.Comparer))]);
    }

    /// <summary>
    /// The documents that depend on <paramref name="path"/> or on one of <paramref name="seeds"/>, directly or through another of them,
    /// nearest first and, at one distance, in the documents' order. A document is listed once; one without a saved path depends on
    /// others but is never depended on.
    /// </summary>
    /// <param name="path">The edited part's saved path.</param>
    /// <param name="seeds">Other saved paths that change with it: its referencing assemblies.</param>
    /// <param name="documents">The open documents to consider, with their immediate dependencies.</param>
    /// <returns>The dependents.</returns>
    internal static AgentDocumentState[] Closure(string path, IReadOnlyCollection<string> seeds, IReadOnlyList<DependencyNode> documents)
    {
        var reached = new HashSet<string>([path, .. seeds], PathIdentity.Comparer);
        var found = new List<AgentDocumentState>();
        var frontier = new HashSet<string>(reached, PathIdentity.Comparer);
        while (frontier.Count != 0)
        {
            var next = new HashSet<string>(PathIdentity.Comparer);
            foreach (var node in documents)
            {
                if (found.Contains(node.State) || PathIdentity.Comparer.Equals(node.State.Path, path) ||
                    !node.Dependencies.Any(frontier.Contains))
                    continue;
                found.Add(node.State);
                if (node.State.Path.Length != 0 && reached.Add(node.State.Path))
                    next.Add(node.State.Path);
            }
            frontier = next;
        }
        return [.. found];
    }

    /// <summary>
    /// A dependency order of <paramref name="documents"/> (Kahn's algorithm): each comes after every other one of them it depends on,
    /// ties in the given order. Documents in a reference cycle follow in the given order once nothing else is ready.
    /// </summary>
    /// <param name="documents">The documents with their immediate dependencies.</param>
    /// <returns>Their names (<see cref="NameOf"/>), in order.</returns>
    internal static string[] Order(IReadOnlyList<DependencyNode> documents)
    {
        var pending = documents.ToList();
        var order = new List<string>(pending.Count);
        while (pending.Count != 0)
        {
            var waiting = pending.Where(node => node.State.Path.Length != 0).Select(node => node.State.Path).ToHashSet(PathIdentity.Comparer);
            var ready = pending.FirstOrDefault(node => !node.Dependencies.Any(dependency =>
                waiting.Contains(dependency) && !PathIdentity.Comparer.Equals(dependency, node.State.Path))) ?? pending[0];
            order.Add(NameOf(ready.State));
            pending.Remove(ready);
        }
        return [.. order];
    }

    /// <summary>The visible documents that hold a saved part, by path or, for an untitled holder, by title.</summary>
    /// <param name="path">The part's saved path.</param>
    /// <param name="inventory">The attached instance's ownership inventory.</param>
    /// <returns>The holders, distinct and ordered.</returns>
    internal static string[] Holders(string path, WriteOwnership.Inventory inventory) =>
        [.. inventory.References.Where(reference => PathIdentity.Comparer.Equals(reference.Held, path))
            .Select(reference => reference.Holder).Where(holder => holder.Length != 0 && !PathIdentity.Comparer.Equals(holder, path))
            .Distinct(PathIdentity.Comparer).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Refuses, by name, a part an open drawing holds: the route has no check for a drawing, whatever the safety mode
    /// (SPEC/11 §6.4 item 8).
    /// </summary>
    /// <param name="part">The part, by path or title.</param>
    /// <param name="holders">The holders, by path or untitled title.</param>
    /// <param name="open">Reads the open documents; asked only for a holder that has no path.</param>
    /// <param name="unrestrictedOffered">Whether the safety mode runs unrestricted snippets.</param>
    internal static void RefuseDrawingHolders(string part, IReadOnlyList<string> holders, Func<AgentDocumentState[]> open,
        bool unrestrictedOffered)
    {
        var untitled = holders.Where(holder => !Path.IsPathFullyQualified(holder)).ToArray();
        var documents = untitled.Length == 0 ? [] : open();
        string[] drawings = [.. holders.Where(holder => Path.IsPathFullyQualified(holder)
            ? string.Equals(Path.GetExtension(holder), ".slddrw", StringComparison.OrdinalIgnoreCase)
            : documents.Any(document => document.Type == 3 && document.Path.Length == 0 &&
                string.Equals(document.Title, holder, StringComparison.OrdinalIgnoreCase)))];
        if (drawings.Length == 0)
            return;
        throw SafetyRules.MarkNoRelaxedPath(AgentWritePreflight.Block(AgentWritePlan.LiveEdit,
            DrawingHolderRefusal.Message(part, drawings, unrestrictedOffered), SafetyRules.ProofLiveTargetReferenced));
    }

    /// <summary>The live states of the holders, which must all be visible assemblies.</summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="holders">The holders, by path or untitled title.</param>
    /// <returns>Their states, in the holders' order.</returns>
    internal static AgentDocumentState[] Resolve(ISldWorks app, IReadOnlyList<string> holders)
    {
        var inventory = AgentDocuments.Inventory(app);
        return [.. holders.Select(holder =>
        {
            var matches = inventory.Where(document => Path.IsPathFullyQualified(holder)
                ? PathIdentity.Comparer.Equals(document.Path, holder)
                : document.Path.Length == 0 && string.Equals(document.Title, holder, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches is not [{ Type: 2, Visible: true } parent])
                throw AgentWritePreflight.Block(AgentWritePlan.LiveEdit,
                    $"The referencing document '{holder}' is not one visible open assembly, so its rebuild could not be checked.");
            return parent;
        })];
    }

    /// <summary>One document's health as the edit compares it (SPEC/11 §6.4 item 4).</summary>
    /// <param name="Title">The document's title, for the failure.</param>
    /// <param name="InSketch">Whether a sketch is open for edit.</param>
    /// <param name="RolledBack">How many features are below the rollback bar: the bar's position from the end of the tree.</param>
    /// <param name="Errors">The features with rebuild errors (not warnings).</param>
    internal sealed record Health(string Title, bool InSketch, int RolledBack, string[] Errors);

    /// <summary>Reads one document's health.</summary>
    /// <param name="model">The document.</param>
    /// <param name="cancel">Cancels between reads.</param>
    /// <returns>Its health.</returns>
    internal static Health ReadHealth(ModelDoc2 model, CancellationToken cancel)
    {
        using var reads = JobCommandScope.Reads();
        var info = KitReader.HealthOf(model, cancel);
        return new(info.Title, info.InSketchEdit == true, RolledBackCount(model, cancel),
            [.. info.RebuildIssues.Where(issue => !issue.Warning).Select(issue => issue.Feature).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
    }

    // IModelDoc2.FeatureByPositionReverse and IFeature.IsRolledBack (the pair the Kit health read trusts): the features below the bar
    // are the rolled-back tail of the tree.
    private static int RolledBackCount(ModelDoc2 model, CancellationToken cancel)
    {
        var count = 0;
        while (count < 100_000)
        {
            cancel.ThrowIfCancellationRequested();
            var item = model.FeatureByPositionReverse(count);
            try
            {
                if (item is not Feature feature || !feature.IsRolledBack())
                    return count;
            }
            finally { ComObjects.Release(item); }
            count++;
        }
        return count;
    }

    /// <summary>What changed in a document's health; empty when nothing did. A sketch left open, a moved bar and a new error fail.</summary>
    /// <param name="before">Before the edit.</param>
    /// <param name="after">After the edit and the rebuilds.</param>
    /// <returns>The changes, in words naming the document.</returns>
    internal static string[] HealthChanges(Health before, Health after)
    {
        var changes = new List<string>();
        if (!before.InSketch && after.InSketch)
            changes.Add($"'{after.Title}' was left in sketch edit");
        if (before.RolledBack != after.RolledBack)
            changes.Add(string.Create(CultureInfo.InvariantCulture,
                $"the rollback bar of '{after.Title}' moved ({before.RolledBack} to {after.RolledBack} features below it)"));
        var added = after.Errors.Except(before.Errors, StringComparer.Ordinal).ToArray();
        if (added.Length != 0)
            changes.Add($"'{after.Title}' has new rebuild errors in {string.Join(", ", added.Select(name => $"'{name}'"))}");
        return [.. changes];
    }

    /// <summary>One feature of a referencing assembly's tree, in tree order.</summary>
    /// <param name="Name">The feature's name.</param>
    /// <param name="Type">Its type name.</param>
    /// <param name="Depth">How deep it sits under top-level features (a mate under the mate group is 1).</param>
    /// <param name="Suppressed">Whether it is suppressed in the active configuration.</param>
    internal readonly record struct ParentFeature(string Name, string Type, int Depth, bool Suppressed);

    /// <summary>One top-level component of a referencing assembly.</summary>
    /// <param name="Name">The component's name.</param>
    /// <param name="Configuration">The configuration of its model it references.</param>
    /// <param name="Fixed">Whether it is fixed.</param>
    /// <param name="Suppression">Its suppression state (<c>swComponentSuppressionState_e</c>).</param>
    internal readonly record struct ParentComponent(string Name, string Configuration, bool Fixed, int Suppression);

    /// <summary>
    /// What a referencing assembly must keep through the edit and its rebuild (SPEC/11 §6.4 item 3): its configuration, its feature
    /// tree in order with each feature's suppression, the value of every driving dimension (a driven or reference dimension may follow
    /// the edited part), each top-level component's referenced configuration, fixed and suppression state, and its properties. Its save
    /// flag, update stamp and solved values may change.
    /// </summary>
    internal sealed record ParentSnapshot(string? Configuration, ParentFeature[] Tree, ReadModelContent.ReadDimension[] DrivingDimensions,
        ParentComponent[] Components, ReadModelContent.ReadProperty[] Properties, string Units)
    {
        /// <summary>The differences from a later snapshot, in words; empty when the assembly kept its structure.</summary>
        /// <param name="after">The snapshot after the rebuild.</param>
        /// <returns>The differences.</returns>
        internal string[] Differences(ParentSnapshot after)
        {
            var differences = new List<string>();
            if (Configuration != after.Configuration)
                differences.Add("its active configuration");
            if (!Tree.SequenceEqual(after.Tree))
                differences.Add("its feature tree, order or suppression");
            if (!DrivingDimensions.SequenceEqual(after.DrivingDimensions))
                differences.Add("a driving dimension");
            if (!Components.SequenceEqual(after.Components))
                differences.Add("a component's referenced configuration, fixed or suppression state");
            if (!Properties.SequenceEqual(after.Properties))
                differences.Add("its custom properties");
            if (Units != after.Units)
                differences.Add("its unit settings");
            return [.. differences];
        }
    }

    /// <summary>Reads what a referencing assembly must keep (<see cref="ParentSnapshot"/>).</summary>
    /// <param name="model">The assembly.</param>
    /// <param name="cancel">Cancels between reads.</param>
    /// <returns>The snapshot.</returns>
    internal static ParentSnapshot CaptureParent(ModelDoc2 model, CancellationToken cancel)
    {
        using var reads = JobCommandScope.Reads();
        var configuration = KitReader.ActiveConfigurationOf(model, DocTypes.FromSolidWorks(model.GetType()));
        var tree = new List<ParentFeature>();
        var driving = new List<ReadModelContent.ReadDimension>();
        Walk(model.FirstFeature(), depth: 0, subfeatures: false);
        var components = new List<ParentComponent>();
        if (model is AssemblyDoc assembly)
        {
            foreach (var item in ComObjects.AsArray(assembly.GetComponents(true)))
            {
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    if (item is not Component2 component)
                        throw new InvalidOperationException("SolidWorks did not return a complete component inventory.");
                    components.Add(new(component.Name2 ?? "", component.ReferencedConfiguration ?? "", component.IsFixed(), component.GetSuppression2()));
                }
                finally { ComObjects.Release(item); }
            }
        }
        return new(configuration, [.. tree], [.. driving.OrderBy(row => row.Name, StringComparer.Ordinal)],
            [.. components.OrderBy(row => row.Name, StringComparer.Ordinal)], ReadModelContent.ReadProperties(model, configuration, cancel),
            DocumentUnits.Read(model));

        void Walk(object? first, int depth, bool subfeatures)
        {
            var current = first;
            while (current is not null)
            {
                object? next;
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    if (current is not Feature feature || depth >= 64 || tree.Count >= 1_000_000)
                        throw new InvalidOperationException("SolidWorks did not return a complete feature inventory.");
                    tree.Add(new(feature.Name ?? "", feature.GetTypeName2() ?? "", depth, feature.IsSuppressed()));
                    ReadDriving(feature);
                    Walk(feature.GetFirstSubFeature(), depth + 1, subfeatures: true);
                    next = subfeatures ? feature.GetNextSubFeature() : feature.GetNextFeature();
                }
                finally { ComObjects.Release(current); }
                current = next;
            }
        }

        void ReadDriving(Feature feature)
        {
            var current = feature.GetFirstDisplayDimension();
            while (current is not null)
            {
                object? next;
                object? parameter = null;
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    if (current is not DisplayDimension display)
                        throw new InvalidOperationException("SolidWorks did not return a complete dimension inventory.");
                    parameter = display.GetDimension2(0);
                    if (parameter is not Dimension dimension)
                        throw new InvalidOperationException($"A dimension of '{feature.Name}' could not be read.");
                    if (dimension.DrivenState == (int)swDimensionDrivenState_e.swDimensionDriving)
                    {
                        if (dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is not double[] { Length: 1 } values ||
                            !double.IsFinite(values[0]))
                            throw new InvalidOperationException($"The driving dimension '{dimension.FullName}' could not be read.");
                        driving.Add(new(dimension.FullName ?? "", values[0]));
                    }
                    next = feature.GetNextDisplayDimension(display);
                }
                finally
                {
                    ComObjects.Release(parameter);
                    ComObjects.Release(current);
                }
                current = next;
            }
        }
    }

    /// <summary>
    /// Rebuilds each document of <see cref="Rebuilt"/> once, in order, with <c>EditRebuild3</c>: each after every referencing document it
    /// depends on, so it sees the edited part and the documents between.
    /// </summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="requireHolding">Checks the input hold before each rebuild.</param>
    /// <returns>The documents whose rebuild SolidWorks reported as failed.</returns>
    internal string[] RebuildParents(ISldWorks app, Action requireHolding)
    {
        var failed = new List<string>();
        foreach (var parent in Rebuilt)
        {
            requireHolding();
            using var live = AgentDocuments.Resolve(app, parent.DocumentRef);
            if (!live.Model.EditRebuild3())
                failed.Add(parent.Path.Length != 0 ? parent.Path : parent.Title);
        }
        return [.. failed];
    }
}
