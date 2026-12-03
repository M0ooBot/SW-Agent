#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static partial class AgentAcceptanceFixture
{
    private static JsonObject ReopenSavedAssembly(ISldWorks app, HiddenDoc<ModelDoc2> hidden, string fixtureInstance, string path,
        string expectedHash, string expectedChildren, FrameInputHold hold, CancellationToken cancel)
    {
        var directory = RequireSaveSetFixturePath(fixtureInstance, path, assembly: true);
        var supplied = JsonSerializer.Deserialize<Dictionary<string, string>>(expectedChildren);
        if (supplied is not { Count: 2 } || supplied.Any(item => !ClosedStepPlan.IsPartLeaf(item.Key) ||
                item.Value is not { Length: 64 } || !item.Value.All(char.IsAsciiHexDigit)))
            throw new IOException("Supply both expected saved child leaves and hashes.");
        var children = supplied.ToDictionary(item => Path.Combine(directory, item.Key), item => item.Value, PathIdentity.Comparer);
        var expected = children.ToDictionary(PathIdentity.Comparer);
        expected.Add(path, expectedHash);
        var state = AgentDocuments.Inventory(app);
        if (state.Length != expected.Count || state.Any(doc => !expected.ContainsKey(doc.Path) ||
                doc.Dirty || !AgentDocuments.IsOriginatingDocument(doc.DocumentRef)))
            throw new IOException("Independent reopen needs only the exact clean worker-owned assembly and its already saved child fixtures.");
        foreach (var item in expected)
            RequireHash(item.Key, item.Value);
        var baseline = state.Single(doc => PathIdentity.Comparer.Equals(doc.Path, path));
        using (var assembly = AgentDocuments.Resolve(app, baseline.DocumentRef))
        {
            if (assembly.Model is not AssemblyDoc ||
                !children.Keys.ToHashSet(PathIdentity.Comparer).SetEquals(
                    AgentAssemblySnapshot.Read(assembly.Model, cancel).Components.Select(item => item.Path)))
                throw new IOException("The owned live assembly did not reference exactly the expected saved child set.");
        }

        foreach (var document in state.OrderByDescending(doc => doc.Type))
        {
            var inventory = AgentDocuments.Inventory(app);
            if (!inventory.Contains(document))
            {
                if (inventory.Any(doc => PathIdentity.Comparer.Equals(doc.Path, document.Path)))
                    throw new IOException("A fixture identity changed before independent reopen.");
                continue;
            }
            AgentDocuments.RequireUniqueCloseAlias(inventory, document);
            RequireHold();
            app.CloseDoc(document.Title);
            if (AgentDocuments.Inventory(app).Any(doc => doc.DocumentRef == document.DocumentRef))
                throw new IOException($"The disposable fixture '{document.Title}' did not close.");
        }
        ClosedNeutralImport.RequireEmpty(app);
        RequireHold();
        var resolved = hidden.With(path, model =>
        {
            var components = ComObjects.AsArray(((AssemblyDoc)model).GetComponents(false));
            try
            {
                var found = new HashSet<string>(PathIdentity.Comparer);
                foreach (var row in components)
                {
                    if (row is not Component2 occurrence)
                        throw new IOException("A reopened occurrence is unreadable.");
                    var child = occurrence.GetModelDoc2();
                    try
                    {
                        if (child is not PartDoc || child is not ModelDoc2 part ||
                            !children.TryGetValue(part.GetPathName(), out var digest) ||
                            !PathIdentity.Comparer.Equals(occurrence.GetPathName(), part.GetPathName()) ||
                            !found.Add(part.GetPathName()))
                            throw new IOException($"Reopened occurrence '{occurrence.Name2}' did not load the exact expected native part.");
                        RequireHash(part.GetPathName(), digest);
                    }
                    finally { ComObjects.Release(child); }
                }
                if (!found.SetEquals(children.Keys))
                    throw new IOException("The independently reopened assembly did not resolve both saved parts.");
                return found.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            finally
            {
                foreach (var component in components)
                    ComObjects.Release(component);
            }
        }, cancel, allowedOpenWarnings: 0);
        ClosedNeutralImport.RequireEmpty(app);
        foreach (var item in expected)
            RequireHash(item.Key, item.Value);
        return new JsonObject
        {
            ["assembly"] = path,
            ["assemblySha256"] = expectedHash,
            ["startedWithEmptyInventory"] = true,
            ["resolvedChildPaths"] = JsonSerializer.SerializeToNode(resolved),
            ["childSha256"] = JsonSerializer.SerializeToNode(children),
        };

        static void RequireHash(string file, string hash)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(LivePartWritePreflight.ReadFile(file).Sha256, hash))
                throw new IOException($"The disposable native file '{file}' did not match its expected saved digest.");
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!hold.IsHolding)
                throw new IOException("SolidWorks input was released during independent reopen.");
        }
    }
    private static JsonObject CloseSaveSetPart(ISldWorks app, string fixtureInstance, string path, string hash, FrameInputHold hold)
    {
        _ = RequireSaveSetFixturePath(fixtureInstance, path, assembly: false);
        AgentDocumentState[] inventory = AgentDocuments.Inventory(app);
        foreach (var document in inventory)
        {
            _ = RequireSaveSetFixturePath(fixtureInstance, document.Path, assembly: false);
            if (document.Dirty || !AgentDocuments.IsOriginatingDocument(document.DocumentRef))
                throw new IOException("The save-set teardown only closes clean, owned parts in the pinned fixture.");
        }
        return CloseSavedStudy(app, path, hash, hold);
    }

    private static string RequireSaveSetFixturePath(string fixtureInstance, string path, bool assembly)
    {
        const string prefix = "e3saveset";
        if (fixtureInstance.Length != prefix.Length + 14 || !fixtureInstance.StartsWith(prefix, StringComparison.Ordinal) ||
            !fixtureInstance[prefix.Length..].All(char.IsAsciiHexDigit))
            throw new IOException("This action requires an isolated first-save acceptance instance.");
        var output = Path.Combine(@"C:\SwAgentSpikes", fixtureInstance + "-output");
        var directory = Path.GetDirectoryName(path);
        var leaf = Path.GetFileName(path);
        if (directory is null ||
            (assembly ? !ClosedStepPlan.IsAssemblyLeaf(leaf) : !ClosedStepPlan.IsPartLeaf(leaf)) ||
            !(PathIdentity.Comparer.Equals(directory, output) ||
                !assembly && PathIdentity.Comparer.Equals(directory, Path.Combine(output, "failure"))) ||
            !PathIdentity.Comparer.Equals(path, WritePreflight.ResolveDeclaredPath(path, "Disposable first-save fixture")))
            throw new IOException("The exact native path must be in this pinned first-save fixture folder.");
        return directory;
    }

}
#endif
