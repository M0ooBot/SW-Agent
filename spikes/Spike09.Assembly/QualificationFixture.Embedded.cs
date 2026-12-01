using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike09;

internal static partial class QualificationFixture
{
    private sealed record SolidBodyWitness(int Faces, int Edges, double[] Box);

    private static OccurrenceWitness SaveEmbeddedFixture(ISldWorks app, SwSession session, string target, string[] parts,
        HashSet<string> family, Dictionary<string, string> hashes, StagingOwnership staging, OccurrenceWitness occurrence, JsonLog log)
    {
        if (!Directory.EnumerateFiles(Path.GetDirectoryName(target)!).Where(path => !Path.GetFileName(path).StartsWith("~$", StringComparison.Ordinal))
                .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(family))
            throw new InvalidOperationException("Only the freshly generated fixture family may be saved.");
        var before = Snap.Of(app);
        if (!before.Readable || before.Pid != session.Pid || !HasExactStagedFamily(before.Documents, family, occurrence) ||
            occurrence.VirtualDocument is not { Dirty: true, Visible: false, Type: 1 })
            throw new InvalidOperationException("The disposable embedded part is not the exact tracked hidden draft.");
        var fingerprints = new Dictionary<string, string>(hashes, StringComparer.OrdinalIgnoreCase);
        if (staging.Source is not { } source || staging.SourceHash is not { } sourceHash)
            throw new InvalidOperationException("The exact independently generated virtual source has no fingerprint.");
        fingerprints.Add(source, sourceHash);
        RequireFixtureHashes(fingerprints);

        using var com = new ComScope();
        var model = com.Add(Docs.Find(app, target));
        if (model is not AssemblyDoc assembly || !StringComparer.OrdinalIgnoreCase.Equals(model.GetPathName(), target) ||
            model.IsOpenedReadOnly() || !model.Visible || !model.IsEditingSelf())
            throw new InvalidOperationException("The generated assembly no longer binds its exact native path.");
        var bound = RebindOccurrence(assembly, com.Add(model.Extension), occurrence.PersistentReference, occurrence.Name, com);
        var beforeSave = ReadOccurrence(app, bound, null, source, occurrence.PersistentReference, com, includeGeometry: true);
        if (beforeSave.VirtualDocument != occurrence.VirtualDocument || beforeSave.Geometry is not { Length: > 0 })
            throw new InvalidOperationException("The exact hidden virtual geometry could not be measured before save.");

        int errors = 0, warnings = 0;
        if (!model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) || errors != 0 || warnings != 0)
            throw new IOException($"Could not save the exact generated assembly with its embedded part ({errors}/{warnings}).");
        if (model.GetSaveFlag() || !StringComparer.OrdinalIgnoreCase.Equals(model.GetPathName(), target))
            throw new IOException("The generated assembly did not become a clean saved native document.");
        var savedAssembly = Hash(target);
        if (savedAssembly == hashes[target])
            throw new IOException("Saving the embedded part did not change the generated assembly bytes.");
        fingerprints[target] = savedAssembly;
        RequireFixtureHashes(fingerprints);
        hashes[target] = savedAssembly;
        staging.Occurrence = beforeSave;
        log.Event("qualificationFixture.embeddedSaved", new { session.Pid, target, hash = savedAssembly, beforeSave });
        CloseOccurrenceFamily(app, target, parts, family, beforeSave, com);
        staging.Occurrence = null;
        return beforeSave;
    }

    private static (IReadOnlyList<DocState> Inventory, StageWitness? Witness, OccurrenceWitness? Occurrence) ReopenSavedEmbeddedFixture(
        ISldWorks app, SwSession session, string target, string[] parts, HashSet<string> family, Dictionary<string, string> hashes,
        StagingOwnership staging, OccurrenceWitness previous, JsonLog log)
    {
        var empty = Snap.Of(app);
        if (!empty.Readable || empty.Pid != session.Pid || empty.Documents.Count != 0)
            throw new InvalidOperationException("The saved virtual fixture must be reopened from an empty pinned inventory.");
        RequireFixtureHashes(hashes);
        foreach (var part in parts)
            RequireWritable(Docs.Open(app, part, swOpenDocOptions_e.swOpenDocOptions_Silent));
        RequireWritable(Docs.Open(app, target, swOpenDocOptions_e.swOpenDocOptions_Silent));

        using var com = new ComScope();
        var model = com.Add(Docs.Find(app, target));
        if (model is not AssemblyDoc assembly || !StringComparer.OrdinalIgnoreCase.Equals(model.GetPathName(), target) ||
            model.GetSaveFlag() || !model.Visible || model.IsOpenedReadOnly())
            throw new InvalidOperationException("The generated assembly did not reopen clean and writable.");
        var extension = com.Add(model.Extension);
        var component = RebindOccurrence(assembly, extension, previous.PersistentReference, previous.Name, com);
        var witness = ReadOccurrence(app, component, null, previous.FixtureSourcePath, previous.PersistentReference, com, includeGeometry: true);
        staging.Occurrence = witness;
        var inventory = Snap.Of(app);
        if (!inventory.Readable || inventory.Pid != session.Pid || !HasExactStagedFamily(inventory.Documents, family, witness) ||
            inventory.Documents.Any(document => document.Dirty != false) ||
            witness.VirtualDocument is not { Dirty: false, Visible: false, Type: 1 } || !witness.Loaded || !witness.Virtual ||
            witness.Suppression is not (2 or 3) || !SameGeometry(previous.Geometry, witness.Geometry) ||
            !string.Equals(witness.Configuration, previous.Configuration, StringComparison.Ordinal))
            throw new InvalidOperationException("The embedded part did not reopen clean and hidden with the same face count, edge count and body box.");
        var selection = com.Add(model.SelectionManager as SelectionMgr);
        if (selection is null || selection.GetSelectedObjectCount2(-1) != 0)
            throw new InvalidOperationException("The reopened assembly has an unexpected selection.");
        RequireFixtureHashes(hashes);
        log.Event("qualificationFixture.embeddedReopened", new { session.Pid, target, witness, documents = inventory.Documents });
        return (inventory.Documents, null, witness);

        static void RequireWritable(OpenResult result)
        {
            if (result is not { Ok: true, Errors: 0, Warnings: 0, ReadOnly: false })
                throw new IOException($"The generated saved virtual family did not reopen exactly: {result}.");
        }
    }

    private static SolidBodyWitness[] ReadSolidGeometry(ModelDoc2 child, ComScope com)
    {
        var raw = child is PartDoc part ? part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[] : null;
        if (raw is not [var item] || com.Add(item) is not Body2 body ||
            body.GetBodyBox() is not double[] { Length: 6 } box || box.Any(value => !double.IsFinite(value)) ||
            body.GetFaceCount() < 1 || body.GetEdgeCount() < 1)
            throw new InvalidOperationException("The generated virtual fixture no longer has its one inspectable solid body.");
        return [new(body.GetFaceCount(), body.GetEdgeCount(), box)];
    }

    private static bool SameGeometry(SolidBodyWitness[]? before, SolidBodyWitness[]? after) =>
        before is [var left] && after is [var right] &&
        left.Faces == right.Faces && left.Edges == right.Edges &&
        left.Box.Zip(right.Box).All(pair => Math.Abs(pair.First - pair.Second) <= 1e-8);
}
