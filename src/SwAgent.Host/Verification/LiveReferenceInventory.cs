using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Verification;

internal sealed record LiveOccurrence(string Owner, string Name, string Path, string Configuration,
    int Suppression, Guid? Model, string? ActiveConfiguration, bool Direct = false);

/// <summary>Reads the tree in occurrence context, without switching configuration or resolving components.</summary>
internal static class LiveReferenceInventory
{
    internal static IReadOnlyList<LiveOccurrence> Read(ModelDoc2 model, string owner,
        UiDocumentScope identities, CancellationToken cancel)
    {
        var manager = model.ConfigurationManager;
        Configuration? configuration = null;
        Component2? root = null;
        try
        {
            configuration = manager?.ActiveConfiguration;
            root = configuration?.GetRootComponent3(false);
            if (root is null)
                throw new InvalidOperationException($"The active component tree of '{owner}' is unavailable.");
            return Walk(Children(root), Describe, Children, item => ComObjects.Release(item), cancel);
        }
        finally
        {
            ComObjects.Release(root);
            ComObjects.Release(configuration);
            ComObjects.Release(manager);
        }

        LiveOccurrence Describe(Component2 component)
        {
            if (component.IsVirtual)
                throw SafetyRules.Attach(new InvalidOperationException($"Embedded component '{component.Name2}' has unavailable ownership evidence."),
                    SafetyRules.ProofReadEmbeddedOwnership);
            var name = component.Name2;
            var config = component.ReferencedConfiguration;
            var path = ReadScope.Canonical(component.GetPathName());
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(config) || !File.Exists(path))
                throw SafetyRules.Attach(new InvalidOperationException($"The occurrence '{name}' in '{owner}' has incomplete reference evidence."),
                    SafetyRules.ProofReadOccurrenceEvidence);

            var suppression = component.GetSuppression2();
            var suppressed = component.IsSuppressed();
            var loaded = component.GetModelDoc2();
            try
            {
                if (loaded is null && suppressed)
                    return new(owner, name, path, config, suppression, null, null);
                if (loaded is not ModelDoc2 dependency)
                    throw SafetyRules.Attach(new InvalidOperationException($"The loaded model of occurrence '{name}' in '{owner}' is unavailable."),
                        SafetyRules.ProofReadLightweightOccurrence);
                var identity = identities.Identify(dependency);
                if (string.IsNullOrEmpty(identity.Path) ||
                    !PathIdentity.Comparer.Equals(path, ReadScope.Canonical(identity.Path)))
                    throw SafetyRules.Attach(new InvalidOperationException($"The occurrence '{name}' does not match its loaded model path."),
                        SafetyRules.ProofReadOccurrenceEvidence);
                var active = KitReader.ActiveConfigurationOf(dependency, DocTypes.FromSolidWorks(dependency.GetType()));
                return new(owner, name, path, config, suppression, identity.Identity, active);
            }
            finally { ComObjects.Release(loaded); }
        }
    }

    internal static IReadOnlyList<LiveOccurrence> Walk<T>(IReadOnlyList<T> roots,
        Func<T, LiveOccurrence> describe, Func<T, IReadOnlyList<T>> children, Action<T> release,
        CancellationToken cancel)
    {
        var result = new List<LiveOccurrence>();
        Visit(roots, 0);
        return result;

        void Visit(IReadOnlyList<T> siblings, int depth)
        {
            try
            {
                if (depth > 128)
                    throw new InvalidOperationException("SolidWorks did not return a complete component tree.");
                foreach (var item in siblings)
                {
                    cancel.ThrowIfCancellationRequested();
                    var occurrence = describe(item) with { Direct = depth == 0 };
                    result.Add(occurrence);
                    Visit(children(item), depth + 1);
                }
            }
            finally
            {
                foreach (var item in siblings)
                    release(item);
            }
        }
    }

    internal static void RequireComparable(IEnumerable<LiveOccurrence> occurrences, IReadOnlySet<Guid> inventory)
    {
        foreach (var occurrence in occurrences)
        {
            if (occurrence.Model is not { } loaded)
                continue;
            if (!inventory.Contains(loaded))
                throw new InvalidOperationException($"Loaded occurrence '{occurrence.Name}' has no matching live document baseline.");
            if (!StringComparer.Ordinal.Equals(occurrence.Configuration, occurrence.ActiveConfiguration))
                throw new InvalidOperationException($"Occurrence '{occurrence.Name}' uses '{occurrence.Configuration}', but its live fingerprint is only available for '{occurrence.ActiveConfiguration}'.");
        }
    }

    private static Component2[] Children(Component2 component)
    {
        var raw = component.GetChildren();
        if (raw is null)
            return [];
        if (raw is object[] values && values.All(value => value is Component2))
            return values.Cast<Component2>().ToArray();
        foreach (var item in ComObjects.AsArray(raw))
            ComObjects.Release(item);
        throw new InvalidOperationException("SolidWorks returned a malformed component array.");
    }
}
