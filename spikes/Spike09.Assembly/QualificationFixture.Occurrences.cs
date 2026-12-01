using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike09;

internal static partial class QualificationFixture
{
    private sealed record OccurrenceWitness(string Name, string Path, string Configuration, int Suppression,
        bool Virtual, bool Loaded, bool Fixed, double[]? Transform, string? ChildPath, string? ChildTitle,
        string? ExternalPath, string FixtureSourcePath, byte[] PersistentReference, DocState? VirtualDocument, SolidBodyWitness[]? Geometry = null);

    private static OccurrenceWitness? StageOccurrence(ISldWorks app, ModelDoc2 model, AssemblyDoc assembly,
        SwSession session, string state, string runFolder, HashSet<string> family, StagingOwnership staging, ComScope com)
    {
        if (state is not ("suppressed" or "lightweight" or "virtual" or "virtual-saved"))
            return null;
        var virtualPart = state is "virtual" or "virtual-saved";
        var fixtureSource = Path.Combine(runFolder, "X3Occurrence.SLDPRT");
        var before = Occurrences().ToDictionary(item => item.Name2, item => item.GetPathName(), StringComparer.Ordinal);
        if (File.Exists(fixtureSource) || Directory.Exists(fixtureSource))
            throw new IOException("The occurrence source path is already in use.");
        OwnDocuments.ClaimFile(fixtureSource);
        staging.Source = fixtureSource;
        Component2 occurrence;
        string title;
        using (var source = new ComScope())
        {
            var child = source.Add(app.NewDocument(SwInstalls.PartTemplate(session.Version), 0, 0, 0) as ModelDoc2)
                ?? throw new InvalidOperationException("Could not create the disposable occurrence source.");
            OwnDocuments.ClaimUntitled(session.Pid, child.GetTitle());
            ModelEdits.AddSketchAndBoss(child, 0, 0, 20, 25);
            int errors = 0, warnings = 0;
            if (!source.Add(child.Extension).SaveAs3(fixtureSource, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings) ||
                errors != 0 || !File.Exists(fixtureSource) || child.GetSaveFlag() ||
                !StringComparer.OrdinalIgnoreCase.Equals(child.GetPathName(), fixtureSource))
                throw new IOException($"Could not save the exact disposable occurrence source ({errors}/{warnings}).");

            staging.SourceHash = Hash(fixtureSource);
            Activate(app, model, com);
            occurrence = com.Add(assembly.AddComponent5(fixtureSource, 0, "", false, "", .25, 0, 0))
                ?? throw new InvalidOperationException("Could not insert the independent disposable occurrence.");
            if (before.ContainsKey(occurrence.Name2) ||
                !StringComparer.OrdinalIgnoreCase.Equals(occurrence.GetPathName(), fixtureSource))
                throw new InvalidOperationException("The inserted occurrence did not bind its independent disposable source.");
            title = child.GetTitle();
        }
        var open = Snap.Of(app);
        var sourceDocument = open.Documents.SingleOrDefault(doc => StringComparer.OrdinalIgnoreCase.Equals(doc.Title, title));
        var expectedPaths = family.Append(fixtureSource).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!open.Readable || open.Pid != session.Pid || open.Documents.Count != expectedPaths.Count ||
            !expectedPaths.SetEquals(open.Documents.Select(doc => doc.Path)) ||
            sourceDocument is not { Dirty: false, Type: (int)swDocumentTypes_e.swDocPART } ||
            !StringComparer.OrdinalIgnoreCase.Equals(sourceDocument.Path, fixtureSource))
            throw new InvalidOperationException("The exact clean external source and full owned inventory cannot be verified for a narrow close.");
        app.QuitDoc(title);
        Activate(app, model, com);

        if (virtualPart)
        {
            if (!occurrence.MakeVirtual2(false))
                throw new InvalidOperationException("Could not virtualize the single independent disposable occurrence.");
            var after = Occurrences();
            var additions = after.Where(item => !before.ContainsKey(item.Name2)).ToArray();
            if (additions is not [var added] || added is not { IsVirtual: true } ||
                com.Add(added.GetModelDoc2() as ModelDoc2) is not { } child)
                throw new InvalidOperationException("The independent occurrence did not become one loaded virtual part.");
            occurrence = added;
            var path = child.GetPathName();
            var childTitle = child.GetTitle();
            var expectedVirtualPath = Path.Combine(Path.GetTempPath(), $"swx{session.Pid}", "VC~~", "Drive",
                "Copy of X3Occurrence^Drive.SLDPRT");
            if (path.Length == 0 && childTitle.Contains("X3Occurrence^Drive", StringComparison.OrdinalIgnoreCase))
                OwnDocuments.ClaimUntitled(session.Pid, childTitle);
            else if (StringComparer.OrdinalIgnoreCase.Equals(path, expectedVirtualPath))
                OwnDocuments.ClaimFile(path);
            else
                throw new InvalidOperationException($"The virtualized occurrence has an unexpected native document path: '{path}'.");
            if (after.Length != before.Count + 1 || before.Any(entry => !after.Any(item =>
                    item.Name2 == entry.Key && StringComparer.OrdinalIgnoreCase.Equals(item.GetPathName(), entry.Value) && !item.IsVirtual)))
                throw new InvalidOperationException("Virtual staging changed an original occurrence.");
        }
        else
        {
            var suppression = state == "suppressed" ? swComponentSuppressionState_e.swComponentSuppressed
                : swComponentSuppressionState_e.swComponentLightweight;
            var status = occurrence.SetSuppression2((int)suppression);
            if (occurrence.GetSuppression2() != (int)suppression)
                throw new InvalidOperationException($"Could not stage the {state} occurrence ({status}).");
        }

        model.ClearSelection2(true);
        var extension = com.Add(model.Extension);
        if (extension.GetPersistReference3(occurrence) is not byte[] { Length: > 0 } token)
            throw new InvalidOperationException("The staged occurrence has no persistent native identity.");
        staging.Occurrence = ReadOccurrence(app, occurrence, virtualPart ? null : fixtureSource, fixtureSource, token, com);
        var rebound = RebindOccurrence(assembly, extension, token, occurrence.Name2, com);
        var witness = ReadOccurrence(app, rebound, virtualPart ? null : fixtureSource, fixtureSource, token, com);
        if (witness.Loaded != virtualPart || witness.Virtual != virtualPart ||
            witness.Configuration.Length == 0)
            throw new InvalidOperationException("The staged virtual or unloaded occurrence did not retain its native state.");
        return witness;

        Component2[] Occurrences() => (assembly.GetComponents(false) as object[] ??
            throw new InvalidOperationException("The occurrence inventory is unavailable."))
            .Select(item => com.Add((Component2)item)).ToArray();
    }

    private static OccurrenceWitness ReadOccurrence(ISldWorks app, Component2 occurrence, string? externalPath, string fixtureSource, byte[] token, ComScope com, bool includeGeometry = false)
    {
        var child = com.Add(occurrence.GetModelDoc2() as ModelDoc2); // This does not resolve a lightweight or suppressed component.
        DocState? virtualDocument = null;
        if (occurrence.IsVirtual && child is not null)
        {
            var snapshot = Snap.Of(app);
            if (!snapshot.Readable)
                throw new InvalidOperationException("The virtual occurrence document inventory is unreadable.");
            virtualDocument = snapshot.Documents.SingleOrDefault(doc =>
                doc.Title == child.GetTitle() && doc.Path == child.GetPathName());
            if (virtualDocument is not null && !SameNative(child, com.Add(Docs.Find(app, virtualDocument.Title))))
                throw new InvalidOperationException("The virtual inventory document is not the staged occurrence model.");
        }
        var frame = com.Add(occurrence.Transform2)?.ArrayData as double[];
        if (frame is not null && (frame.Length != 16 || frame.Any(value => !double.IsFinite(value))))
            throw new InvalidOperationException("The staged occurrence transform is incomplete.");
        return new(occurrence.Name2, occurrence.GetPathName(), occurrence.ReferencedConfiguration,
            occurrence.GetSuppression2(), occurrence.IsVirtual, child is not null, occurrence.IsFixed(), frame,
            child?.GetPathName(), child?.GetTitle(), externalPath, fixtureSource, token, virtualDocument,
            includeGeometry && child is not null ? ReadSolidGeometry(child, com) : null);
    }

    private static bool HasExactStagedFamily(IReadOnlyList<DocState> documents, HashSet<string> family, OccurrenceWitness? occurrence) =>
        family.SetEquals(documents.Where(doc => !IsTrackedVirtual(doc, occurrence)).Select(doc => doc.Path)) &&
        documents.Count == family.Count + (occurrence?.VirtualDocument is null ? 0 : 1);

    private static bool HasOnlyStagedFamily(IReadOnlyList<DocState> documents, HashSet<string> family, OccurrenceWitness? occurrence) =>
        documents.All(doc => family.Contains(doc.Path) || IsTrackedVirtual(doc, occurrence) ||
            occurrence?.ExternalPath is { } path && StringComparer.OrdinalIgnoreCase.Equals(doc.Path, path));

    private static bool IsTrackedVirtual(DocState doc, OccurrenceWitness? occurrence) =>
        occurrence?.VirtualDocument is { } owned && owned.Path == doc.Path && owned.Title == doc.Title && owned.Type == doc.Type;

    private static OccurrenceWitness CloseOccurrenceFamily(ISldWorks app, string target, string[] parts, HashSet<string> family,
        OccurrenceWitness staged, ComScope com)
    {
        var model = com.Add(Docs.Find(app, target)) ??
            throw new InvalidOperationException("The exact staged assembly disappeared before teardown.");
        var extension = com.Add(model.Extension);
        var occurrence = RebindOccurrence((AssemblyDoc)model, extension, staged.PersistentReference, staged.Name, com);
        if (occurrence.IsVirtual != staged.Virtual)
            throw new InvalidOperationException("The staged occurrence changed its external or virtual identity.");
        var final = ReadOccurrence(app, occurrence, staged.ExternalPath, staged.FixtureSourcePath, staged.PersistentReference, com,
            includeGeometry: staged.Geometry is not null);
        var expandedFamily = family.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (staged.ExternalPath is { } source)
        {
            expandedFamily.Add(source);
            CloseFamily(app, target, [.. parts, source], expandedFamily);
        }
        else
        {
            var child = com.Add(occurrence.GetModelDoc2() as ModelDoc2);
            var snapshot = Snap.Of(app);
            var assembly = snapshot.Documents.Single(doc => StringComparer.OrdinalIgnoreCase.Equals(doc.Path, target));
            if (!snapshot.Readable || !HasOnlyStagedFamily(snapshot.Documents, family, staged) ||
                snapshot.Documents.Count(doc => StringComparer.OrdinalIgnoreCase.Equals(doc.Title, assembly.Title)) != 1 ||
                snapshot.Documents.Any(doc => IsTrackedVirtual(doc, staged)) &&
                (child is null || !SameNative(child, com.Add(Docs.Find(app, staged.VirtualDocument!.Title)))))
                throw new InvalidOperationException("The exact virtual fixture cannot be closed safely.");
            app.QuitDoc(assembly.Title);
            var after = Snap.Of(app);
            if (!after.Readable || !HasOnlyStagedFamily(after.Documents, family, staged) ||
                after.Documents.Any(doc => StringComparer.OrdinalIgnoreCase.Equals(doc.Path, target)))
                throw new InvalidOperationException("The virtual fixture assembly did not close cleanly.");
            if (after.Documents.SingleOrDefault(doc => IsTrackedVirtual(doc, staged)) is { } stillOpen)
            {
                if (child is null || !SameNative(child, com.Add(Docs.Find(app, stillOpen.Title))) ||
                    after.Documents.Count(doc => StringComparer.OrdinalIgnoreCase.Equals(doc.Title, stillOpen.Title)) != 1)
                    throw new InvalidOperationException("A remaining virtual document cannot be safely identified.");
                app.QuitDoc(stillOpen.Title);
            }
            CloseFamily(app, target, parts, expandedFamily);
        }
        return final;
    }

    private static Component2 RebindOccurrence(AssemblyDoc assembly, ModelDocExtension extension, byte[] original,
        string name, ComScope com)
    {
        var native = com.Add(extension.GetObjectByPersistReference3(original, out int status));
        if (status == 0)
        {
            var occurrence = native as Component2 ?? (native is Feature feature ? com.Add(feature.GetSpecificFeature2()) as Component2 : null);
            if (occurrence is not null && Matches(occurrence))
                return occurrence;
        }
        else if (status == (int)swPersistReferencedObjectStates_e.swPersistReferencedObject_Suppressed)
        {
            var candidates = assembly.GetComponents(false) as object[] ??
                throw new InvalidOperationException("The suppressed occurrence inventory is unavailable.");
            foreach (var item in candidates)
                com.Add(item);
            if (candidates.Length > 65_536 || candidates.Length != assembly.GetComponentCount(false) ||
                candidates.Any(item => item is not Component2))
                throw new InvalidOperationException("The suppressed occurrence inventory is malformed or exceeds the verified bound.");

            // Status 2 may return an object. Only the checked native inventory can prove the suppressed occurrence.
            var matches = candidates.Cast<Component2>().Where(item =>
                item.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentSuppressed && Matches(item)).ToArray();
            if (matches is [var suppressed]) return suppressed;
        }
        throw new InvalidOperationException($"The staged occurrence could not be rebound by native token ({status}).");

        bool Matches(Component2 occurrence) => occurrence.Name2 == name &&
            extension.GetPersistReference3(occurrence) is byte[] current &&
            extension.IsSamePersistentID(original, current) == (int)swObjectEquality.swObjectSame;
    }

    private static bool SameNative(object left, object? right)
    {
        if (right is null)
            return false;
        var a = Marshal.GetIUnknownForObject(left);
        try
        {
            var b = Marshal.GetIUnknownForObject(right);
            try { return a == b; }
            finally { Marshal.Release(b); }
        }
        finally { Marshal.Release(a); }
    }
}
