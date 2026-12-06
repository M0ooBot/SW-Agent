using System.Globalization;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// A live edit of a part that visible open assemblies reference (SPEC/11 §6.4, issue #12 ask 4). The generalization of the
/// loaded-child dimension write: the part's loaded model is edited in place, never through a second copy; afterwards each
/// referencing assembly is rebuilt once with <c>EditRebuild3</c> (never <c>ForceRebuild3</c> on an assembly, gotcha 93) and
/// reported as dirtied. Each referencing assembly may turn dirty and change its update stamp, but must keep its feature tree and
/// properties; and the part and every referencing assembly must keep their health (no sketch left in edit, no moved rollback bar,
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

    /// <summary>
    /// Whether a referencing assembly kept its structure (SPEC/11 §6.4 item 3): the same configuration, feature tree and properties.
    /// Its save flag, update stamp and solved values may change with the rebuild.
    /// </summary>
    /// <param name="before">The assembly before the edit.</param>
    /// <param name="after">The assembly after the rebuild.</param>
    /// <returns>Whether it is preserved.</returns>
    internal static bool ParentPreserved(ReadModelState before, ReadModelState after) =>
        before.Configuration == after.Configuration && before.Content is { } content && after.Content is { } current &&
        content.Features.SequenceEqual(current.Features, StringComparer.Ordinal) && content.Properties.SequenceEqual(current.Properties);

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
