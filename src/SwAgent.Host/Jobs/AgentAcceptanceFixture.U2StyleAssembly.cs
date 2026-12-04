#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class AgentAcceptanceFixture
{
    private const string StyleAssembly = "U2StyleAssembly.sldasm";
    private const string StylePart = "U2StyleSpline.sldprt";
    private const string StyleSketch = "U2 Acceptance Style Spline";

    private sealed record StyleSeed(string Path, string Sha256);

    private static JsonObject PrepareU2StyleAssembly(ISldWorks app, string instance, string path,
        FrameInputHold hold, CancellationToken cancel)
    {
        var folder = RequireStyleFixturePath(instance, path);
        using var parent = OutputDirectory.Pin(@"C:\SwAgentSpikes", FileObjectIdentity.ReadDirectory(@"C:\SwAgentSpikes"));
        using var ui = new UiDocumentScope();
        RequireHold();
        if (ui.Inventory(app).Length != 0)
            throw new IOException("Prepare the style assembly in an empty disposable session.");

        // These same-revision originals are the empty assembly and saved layout
        // qualified by the seeded assembly harness. Only their private copies are opened.
        var (assemblySeed, partSeed) = app.RevisionNumber() switch
        {
            "32.5.0" => (
                new StyleSeed(@"C:\SwAgentBuild\spec10-2024\x3\create-8d6546a1df07\p\AppData\Local\SwAgentData-e3assemblycreate01716d2d82\backups\c_01M8YHKN8HBY6RHGX3TC4J5JVX\checkpoint-67b01e3d1eaa489c91b65211a26b0e8f\checkpoint-67b01e3d1eaa489c91b65211a26b0e8f.sldasm",
                    "63615E2030DFFAA6F800F41998E32F8D002529BFF804AF1235D7FC2D22B6584A"),
                new StyleSeed(@"C:\SwAgentSpikes\e3saveset0984c795bcbb4e-output\Layout.sldprt",
                    "BCC5C4AB83F7C4AF5E85C6CF14AACA8AC9DCC4AFD2A87CCCA83F9875A0CA281D")),
            "34.0.0" => (
                new StyleSeed(@"C:\Users\M0obo\AppData\Local\SwAgentData-e3assemblycreatea8a95fac2e\backups\c_01M8V6FE9CCGCDA6GBFN7FZZN4\checkpoint-e19c97a809d74e9aa7e077277a1e5f64\checkpoint-e19c97a809d74e9aa7e077277a1e5f64.sldasm",
                    "36FE85F17792BA0895010D67966DAAADC366EF10FE09B9DCCEF308F0E6505F52"),
                new StyleSeed(@"C:\SwAgentSpikes\e3saveset1c48444cab9442-output\Layout.sldprt",
                    "04F92507D8C1703B05C9DBA1625579B48F11EA14F1A001092E18AE3E1E43FE24")),
            _ => throw new IOException("No same-revision style assembly seeds are qualified."),
        };

        var partPath = Path.Combine(folder, StylePart);
        using var output = parent.CreateChild(Path.GetFileName(folder));
        using var backup = output.CreateChild("backup");
        using var assemblyOriginal = OutputDirectory.Pin(Path.GetDirectoryName(assemblySeed.Path)!,
            FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(assemblySeed.Path)!));
        using var partOriginal = OutputDirectory.Pin(Path.GetDirectoryName(partSeed.Path)!,
            FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(partSeed.Path)!));
        using var assemblySource = assemblyOriginal.OpenForBackup(Path.GetFileName(assemblySeed.Path));
        using var partSource = partOriginal.OpenForBackup(Path.GetFileName(partSeed.Path));
        using var assemblyBackup = Stage(assemblySeed, assemblySource, StyleAssembly);
        using var partBackup = Stage(partSeed, partSource, StylePart);
        var blankAssembly = FileFingerprint.Read(path);
        var blankPart = FileFingerprint.Read(partPath);
        if (blankAssembly.Sha256 != assemblySeed.Sha256 || blankPart.Sha256 != partSeed.Sha256 ||
            blankAssembly.Identity == assemblyBackup.State.Identity || blankPart.Identity == partBackup.State.Identity)
            throw new IOException("The exact staged native destinations no longer match the checked seeds.");
        using var reads = new AssemblyReads();
        var workingDirectory = app.GetCurrentWorkingDirectory();
        try
        {
            foreach (var input in new[] { path, partPath })
                foreach (var search in new[] { false, true })
                {
                    RequireHold();
                    if (app.GetDocumentDependencies2(input, false, search, false) is not (null or object[] { Length: 0 }))
                        throw new IOException($"Disposable seed '{input}' has a native dependency.");
                }

            var part = Open(partPath, false, blankPart);
            RequireActive(part, part);
            var extension = reads.Keep(part.Extension);
            var manager = reads.Keep(part.SketchManager);
            if (!extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0))
                throw new IOException("The saved layout has no selectable Front Plane.");
            RequireActive(part, part);
            manager.InsertSketch(true);
            var sketch = reads.Keep(manager.ActiveSketch);
            // The same control polygon and degree-7 style-spline sentinel as the
            // independently verified U2 first-save style refusal fixture.
            double[] points = [-.06, .005, 0, -.05, .018, 0, -.04, .009, 0, -.025, .02, 0,
                -.005, -.01, 0, .015, -.004, 0, .027, .006, 0, .04, .012, 0, .052, -.006, 0,
                .063, -.01, 0, -999999999, -999999999, -999999969];
            RequireActive(part, part);
            if (sketch is null || sketch.Is3D() ||
                reads.Keep(manager.CreateSpline2(points, true)) is not SketchSpline { IsStyleSpline: true })
                throw new IOException("The saved layout did not accept the disposable native planar style spline.");
            RequireActive(part, part);
            ((Feature)sketch).Name = StyleSketch;
            RequireActive(part, part);
            manager.InsertSketch(true);
            RequireActive(part, part);
            part.ClearSelection2(true);
            _ = ReadStyleSketch(part, reads);
            Save(part, partBackup, blankPart, part);
            var savedPart = FileFingerprint.Read(partPath);

            var model = Open(path, true, blankAssembly);
            var assembly = (AssemblyDoc)model;
            RequireActive(model, part, model);
            if (AgentAssemblySnapshot.Read(model, cancel) is not { Components.Length: 0, Mates.Length: 0 })
                throw new IOException("The checked assembly seed is not empty.");
            RequireActive(model, part, model);
            var component = reads.Keep(assembly.AddComponent5(partPath, 0, "", false, "", 0, 0, 0) as Component2);
            if (component is null || !PathIdentity.Comparer.Equals(component.GetPathName(), partPath))
                throw new IOException("The native assembly did not bind the exact saved style part.");
            RequireActive(model, part, model);
            RequireOccurrence(model, partPath, cancel);
            Save(model, assemblyBackup, blankAssembly, part, model);
            var savedAssembly = FileFingerprint.Read(path);

            RequireActive(model, part, model);
            if (model.GetSaveFlag() || part.GetSaveFlag())
                throw new IOException("The independently reopened scratch family must first close cleanly.");
            app.QuitDoc(path);
            RequireHold();
            var left = ui.Inventory(app);
            if (left is [var remaining] && remaining == ui.Identify(part) && !part.GetSaveFlag())
                app.QuitDoc(partPath);
            RequireHold();
            if (ui.Inventory(app).Length != 0)
                throw new IOException("The exact clean style fixture did not close for an independent reopen.");

            if (FileFingerprint.Read(partPath) != savedPart)
                throw new IOException("The exact saved style part changed before independent reopen.");
            var reopened = Open(path, true, savedAssembly);
            var proof = ObserveU2StyleAssembly(app, instance, path, hold, cancel);
            RequireActive(reopened, reopened, reads.Keep(app.GetOpenDocumentByName(partPath) as ModelDoc2)
                ?? throw new IOException("The reopened assembly did not load the exact saved component."));
            VerifySeed(assemblySeed, assemblySource, assemblyOriginal, assemblyBackup, StyleAssembly);
            VerifySeed(partSeed, partSource, partOriginal, partBackup, StylePart);
            if (FileFingerprint.Read(path) != savedAssembly || FileFingerprint.Read(partPath) != savedPart)
                throw new IOException("Independent reopening changed the native saved files.");
            proof["reopened"] = true;
            proof["backup"] = JsonSerializer.SerializeToNode(new
            {
                assembly = new { path = Path.Combine(backup.Path, StyleAssembly), state = assemblyBackup.State },
                part = new { path = Path.Combine(backup.Path, StylePart), state = partBackup.State },
            }, JsonSerializerOptions.Web);
            return proof;
        }
        finally { AgentAssemblyCreate.RestoreWorkingDirectory(app, workingDirectory); }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            parent.RequireCurrent();
            if (!hold.IsHolding)
                throw new IOException("Input authority was released from the disposable style fixture.");
        }

        void RequireActive(ModelDoc2 active, params ModelDoc2[] expected)
        {
            RequireHold();
            output.RequireCurrent();
            if (ui.Active(app) != ui.Identify(active) ||
                !expected.Select(ui.Identify).ToHashSet().SetEquals(ui.Inventory(app)))
                throw new IOException("The active model or exact disposable style inventory changed.");
            RequireHold();
        }

        OutputDirectory.OutputFile Stage(StyleSeed seed, OutputDirectory.OutputFile source, string leaf)
        {
            RequireHold();
            output.RequireCurrent();
            backup.RequireCurrent();
            if (source.State.Sha256 != seed.Sha256)
                throw new IOException($"The verified seed for '{leaf}' changed.");
            source.CopyBackup(Path.Combine(backup.Path, leaf));
            source.CopyBackup(Path.Combine(output.Path, leaf));
            using var staged = output.OpenForBackup(leaf);
            var retained = backup.OpenForBackup(leaf);
            if (staged.State.Sha256 == seed.Sha256 && retained.State.Sha256 == seed.Sha256 &&
                new[] { staged.State.Identity, retained.State.Identity, source.State.Identity }.Distinct().Count() == 3)
                return retained;
            retained.Dispose();
            throw new IOException($"The disposable copy and recovery backup for '{leaf}' could not be verified.");
        }

        void VerifySeed(StyleSeed seed, OutputDirectory.OutputFile source, OutputDirectory directory,
            OutputDirectory.OutputFile retained, string leaf)
        {
            RequireHold();
            if (directory.Find(Path.GetFileName(seed.Path)) != source.State.Identity ||
                source.ReadCurrentState() != source.State || backup.Find(leaf) != retained.State.Identity ||
                retained.ReadCurrentState() != retained.State)
                throw new IOException($"A pinned original or its recovery backup changed for '{leaf}'.");
        }

        ModelDoc2 Open(string file, bool assembly, FileFingerprint expected)
        {
            output.RequireCurrent();
            if (FileFingerprint.Read(file) != expected)
                throw new IOException($"The checked native input changed before open: '{file}'.");
            RequireHold();
            var options = swOpenDocOptions_e.swOpenDocOptions_Silent |
                (assembly ? swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight : 0);
            int errors = 0, warnings = 0;
            var opened = reads.Keep(app.OpenDoc6(file,
                (int)(assembly ? swDocumentTypes_e.swDocASSEMBLY : swDocumentTypes_e.swDocPART),
                (int)options, "", ref errors, ref warnings) as ModelDoc2);
            if (opened is null || (assembly ? opened is not AssemblyDoc : opened is not PartDoc) ||
                errors != 0 || warnings != 0 || opened.IsOpenedReadOnly() || opened.GetSaveFlag() ||
                !PathIdentity.Comparer.Equals(opened.GetPathName(), file) || FileFingerprint.Read(file) != expected)
                throw new IOException($"The disposable native seed '{file}' did not open cleanly ({errors}/{warnings}).");
            return opened;
        }

        void Save(ModelDoc2 model, OutputDirectory.OutputFile retained, FileFingerprint staged, params ModelDoc2[] expected)
        {
            RequireActive(model, expected);
            var file = model.GetPathName();
            var leaf = Path.GetFileName(file);
            if (!PathIdentity.Comparer.Equals(Path.GetDirectoryName(file), folder) ||
                backup.Find(leaf) != retained.State.Identity || retained.ReadCurrentState() != retained.State ||
                FileFingerprint.Read(file) != staged || !model.GetSaveFlag())
                throw new IOException($"The native save for '{leaf}' lost its checked destination or backup.");
            RequireActive(model, expected);
            int errors = 0, warnings = 0;
            if (!model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) ||
                errors != 0 || warnings != 0 || model.GetSaveFlag() ||
                FileFingerprint.Read(file).Sha256 == staged.Sha256)
                throw new IOException($"The exact disposable native save failed for '{leaf}' ({errors}/{warnings}).");
        }
    }

    private static JsonObject ObserveU2StyleAssembly(ISldWorks app, string instance, string path,
        FrameInputHold hold, CancellationToken cancel)
    {
        var folder = RequireStyleFixturePath(instance, path);
        var partPath = Path.Combine(folder, StylePart);
        using var output = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
        using var ui = new UiDocumentScope();
        using var reads = new AssemblyReads();
        if (!hold.IsHolding)
            throw new IOException("The style fixture observation lost input authority.");
        using var assembly = AgentDocuments.Resolve(app, path);
        using var part = AgentDocuments.Resolve(app, partPath);
        var (snapshot, occurrence) = RequireOccurrence(assembly.Model, partPath, cancel);
        var native = ((AssemblyDoc)assembly.Model).GetComponents(true);
        if (native is not object[] { Length: 1 } components || reads.Keep(components[0]) is not Component2 component ||
            reads.Keep(component.GetModelDoc2() as ModelDoc2) is not { } loaded || ui.Identify(loaded) != ui.Identify(part.Model) ||
            part.State.Configuration != occurrence.Configuration || assembly.State.Dirty || part.State.Dirty ||
            ui.Active(app) != ui.Identify(assembly.Model) || ui.Inventory(app).Length != 2 ||
            AgentDocuments.Inventory(app).Length != 2)
            throw new IOException("The reopened style fixture does not have the exact clean active assembly and resolved part.");
        var sketch = ReadStyleSketch(part.Model, reads);
        output.RequireCurrent();
        cancel.ThrowIfCancellationRequested();
        if (!hold.IsHolding)
            throw new IOException("The style fixture observation lost input authority.");
        return (JsonObject)JsonSerializer.SerializeToNode(new
        {
            assembly = assembly.State, part = part.State, sketch, isStyleSpline = true,
            occurrence, snapshotSha256 = snapshot.Fingerprint(),
            assemblyFile = FileFingerprint.Read(path), partFile = FileFingerprint.Read(partPath),
        }, JsonSerializerOptions.Web)!;
    }

    private static (AgentAssemblySnapshot Snapshot, AssemblyOccurrence Occurrence) RequireOccurrence(ModelDoc2 model,
        string partPath, CancellationToken cancel)
    {
        var snapshot = AgentAssemblySnapshot.Read(model, cancel);
        if (snapshot.Components is not [var occurrence] || occurrence.Virtual || occurrence.DocumentDirty != false ||
            !PathIdentity.Comparer.Equals(occurrence.Path, partPath) || snapshot.Mates.Length != 0)
            throw new IOException("Expected exactly one clean, resolved, external style part and no mates.");
        return (snapshot, occurrence);
    }

    private static string ReadStyleSketch(ModelDoc2 part, AssemblyReads reads)
    {
        var feature = reads.Keep(((PartDoc)part).FeatureByName(StyleSketch) as Feature);
        if (feature is null || reads.Keep(feature.GetSpecificFeature2()) is not Sketch sketch || sketch.Is3D() ||
            sketch.GetSketchSegments() is not object[] { Length: 1 } segments ||
            reads.Keep(segments[0]) is not SketchSpline { IsStyleSpline: true } ||
            reads.Keep(reads.Keep(part.SketchManager).ActiveSketch) is not null)
            throw new IOException("The exact named 2D sketch does not contain one native style spline outside sketch editing.");
        return feature.Name;
    }

    private static string RequireStyleFixturePath(string instance, string path)
    {
        const string prefix = "e3saveset";
        if (instance.Length != prefix.Length + 14 || !instance.StartsWith(prefix, StringComparison.Ordinal) ||
            !instance[prefix.Length..].All(char.IsAsciiHexDigit))
            throw new IOException("Use an exact disposable U2 acceptance instance for the style fixture.");
        var folder = Path.Combine(@"C:\SwAgentSpikes", instance + "-output");
        if (!PathIdentity.Comparer.Equals(path, Path.Combine(folder, StyleAssembly)))
            throw new IOException("Use the exact private style assembly destination.");
        return folder;
    }
}
#endif
