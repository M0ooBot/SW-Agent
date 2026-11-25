using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Checks the narrow in-place assembly route before any child release or mutation.</summary>
internal sealed class LiveAssemblyWriteScope(string parentPath, string firstPath, string secondPath, AttachedInstance instance)
{
    internal static (string Parent, string Sibling)? DiscoverLoadedChild(string path, AttachedInstance instance,
        WriteOwnership ownership)
    {
        var targets = DocumentWritePreflight.Classify([path], instance.Pid, ownership.Instances, ownership.Problems);
        if (targets is not [{ State: DocumentWritePreflight.State.Loaded } loaded])
            return null;
        var session = ownership.Instances.Single(value => value.Pid == instance.Pid);
        if (ownership.Problems.Length == 0 && PathIdentity.Comparer.Equals(loaded.SavedPath, path) &&
            session.References.Length == 2 && session.References.Where(reference =>
                PathIdentity.Comparer.Equals(reference.Held, path)).ToArray() is [var owned] &&
            session.References.Where(reference =>
                !PathIdentity.Comparer.Equals(reference.Held, path) &&
                PathIdentity.Comparer.Equals(reference.Holder, owned.Holder)).ToArray() is [var other])
            return (owned.Holder, other.Held);
        throw new IOException($"No qualified in-place edit can preserve the referencing documents for {loaded.Display}.");
    }

    internal T WithOwnedAssembly<T>(Func<ModelDoc2, ModelDoc2, ModelDoc2, T> action, CancellationToken cancel,
        bool allowReleased = false)
    {
        var app = (ISldWorks)instance.App;
        if (!StepRevisionQualification.AllowsCapability(app.RevisionNumber(), WriteCapabilities.LoadedAssemblyRestore))
            throw new IOException("The component route requires SolidWorks 2026 SP0.");
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected now: {busy}");

        var targets = new[] { parentPath, firstPath, secondPath };
        foreach (var path in targets)
            _ = WritePreflight.ResolveDeclaredPath(path, "The declared assembly or component");
        var ownership = WriteOwnership.Capture(instance, cancel);
        if (ownership.Problems.Length != 0)
            throw new IOException(string.Join(" ", ownership.Problems));
        var classified = DocumentWritePreflight.Classify(targets, instance.Pid, ownership.Instances, ownership.Problems);
        var session = ownership.Instances.Single(value => value.Pid == instance.Pid);
        RequireInPlaceOwnership(targets, classified, session);

        using var identities = new UiDocumentScope();
        var parentObject = app.GetOpenDocumentByName(parentPath);
        object?[] top = [];
        object? first = null, second = null;
        try
        {
            if (parentObject is not (ModelDoc2 parent and AssemblyDoc assembly) ||
                !parent.Visible || parent.IsOpenedReadOnly() ||
                identities.Active(app) != identities.Identify(parent) ||
                !ComObjects.AsStrings(parent.GetConfigurationNames()).SequenceEqual(["Default"]) ||
                KitReader.ActiveConfigurationOf(parent, DocType.Assembly) != "Default")
                throw new IOException($"'{parentPath}' must be the exact active saved writable assembly in its single Default configuration.");

            top = ComObjects.AsArray(assembly.GetComponents(true));
            if (top is not [Component2 left, Component2 right])
                throw new IOException("The component route requires exactly two top-level part instances.");
            if (!PathIdentity.Comparer.Equals(left.GetPathName(), firstPath))
                (left, right) = (right, left);
            RequireResolved(left, firstPath);
            RequireResolved(right, secondPath);
            first = left.GetModelDoc2();
            second = right.GetModelDoc2();
            var firstModel = RequireChild(first, firstPath);
            var secondModel = RequireChild(second, secondPath);
            if (identities.Identify(firstModel) == identities.Identify(secondModel) || identities.Inventory(app).Length != 3)
                throw new IOException("The two component identities and complete session inventory must be known.");
            return action(parent, firstModel, secondModel);
        }
        finally
        {
            ComObjects.Release(second);
            ComObjects.Release(first);
            foreach (var item in top)
                ComObjects.Release(item);
            ComObjects.Release(parentObject);
        }

        static void RequireResolved(Component2 component, string child)
        {
            if (!PathIdentity.Comparer.Equals(component.GetPathName(), child) ||
                (swComponentSuppressionState_e)component.GetSuppression() is not
                (swComponentSuppressionState_e.swComponentResolved or swComponentSuppressionState_e.swComponentFullyResolved) ||
                component.ReferencedConfiguration != "Default")
                throw new IOException($"'{child}' must be a unique fully resolved Default component. The parent will stay open.");
        }

        ModelDoc2 RequireChild(object? document, string child)
        {
            if (document is not (PartDoc and ModelDoc2 model) || model.Visible || !allowReleased && model.IsOpenedReadOnly() ||
                !PathIdentity.Comparer.Equals(model.GetPathName(), child))
                throw new IOException($"'{child}' must be a unique fully resolved writable component-only part. The parent will stay open.");
            return model;
        }
    }

    internal static void RequireInPlaceOwnership(string[] paths, DocumentWritePreflight.Target[] states,
        WriteOwnership.Inventory session)
    {
        var protectedParents = DocumentWritePreflight.DescribeReferencingDocuments(states.Skip(1).ToArray(), session);
        if (states is not
            [{ State: DocumentWritePreflight.State.Visible }, { State: DocumentWritePreflight.State.Loaded },
                { State: DocumentWritePreflight.State.Loaded }] ||
            !PathIdentity.Comparer.Equals(states[0].SavedPath, paths[0]) ||
            !PathIdentity.Comparer.Equals(states[1].SavedPath, paths[1]) ||
            !PathIdentity.Comparer.Equals(states[2].SavedPath, paths[2]) ||
            session.Documents.Length != 3 ||
            session.UnloadedReferences.Length != 0 ||
            session.References.Length != 2 ||
            !session.References.All(row => PathIdentity.Comparer.Equals(row.Holder, paths[0])) ||
            protectedParents.Length != 1)
        {
            var observed = string.Join(", ", states.Select(item => item.Display));
            var parents = string.Join(", ", protectedParents.Prepend(paths[0]).Distinct(PathIdentity.Comparer));
            throw new IOException($"No verified in-place route can preserve the entire assembly while editing these components. Referencing documents kept open: {parents}. Observed targets: {observed}.");
        }
    }
}
