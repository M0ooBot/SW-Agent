using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Verification;
using SwAgent.Internal;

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
internal sealed record LoadedPartEdit(AgentDocumentState[] Parents)
{
    /// <summary>The visible documents that hold a saved part, by path or, for an untitled holder, by title.</summary>
    /// <param name="path">The part's saved path.</param>
    /// <param name="inventory">The attached instance's ownership inventory.</param>
    /// <returns>The holders, distinct and ordered.</returns>
    internal static string[] Holders(string path, WriteOwnership.Inventory inventory) =>
        [.. inventory.References.Where(reference => PathIdentity.Comparer.Equals(reference.Held, path))
            .Select(reference => reference.Holder).Where(holder => holder.Length != 0 && !PathIdentity.Comparer.Equals(holder, path))
            .Distinct(PathIdentity.Comparer).Order(StringComparer.OrdinalIgnoreCase)];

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
        ParentComponent[] Components, ReadModelContent.ReadProperty[] Properties)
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
            return [.. differences];
        }
    }

    /// <summary>Reads what a referencing assembly must keep (<see cref="ParentSnapshot"/>).</summary>
    /// <param name="model">The assembly.</param>
    /// <param name="cancel">Cancels between reads.</param>
    /// <returns>The snapshot.</returns>
    internal static ParentSnapshot CaptureParent(ModelDoc2 model, CancellationToken cancel)
    {
        var configuration = KitReader.ActiveConfigurationOf(model, DocType.Assembly);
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
            [.. components.OrderBy(row => row.Name, StringComparer.Ordinal)], ReadModelContent.ReadProperties(model, configuration, cancel));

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

    /// <summary>Rebuilds each referencing assembly once, in plan order, with <c>EditRebuild3</c>.</summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="requireHolding">Checks the input hold before each rebuild.</param>
    /// <returns>The assemblies whose rebuild SolidWorks reported as failed.</returns>
    internal string[] RebuildParents(ISldWorks app, Action requireHolding)
    {
        var failed = new List<string>();
        foreach (var parent in Parents)
        {
            requireHolding();
            using var live = AgentDocuments.Resolve(app, parent.DocumentRef);
            if (!live.Model.EditRebuild3())
                failed.Add(parent.Path.Length != 0 ? parent.Path : parent.Title);
        }
        return [.. failed];
    }
}
