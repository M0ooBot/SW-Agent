#if DEBUG && HOLD_OFF_PROBE
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Measures one variant of a verified disposable assembly on the dedicated worker STA.</summary>
internal static class StudyVariantProbe
{
    internal const string Job = "studyVariantProbe";
    private const string Dimension = "D1@Boss-Extrude1";
    private const string CaptureFile = StudyCapturePublication.ManifestName;
    private const string StagedFile = "variant.step";
    private const int PartType = (int)swDocumentTypes_e.swDocPART;
    private const int AssemblyType = (int)swDocumentTypes_e.swDocASSEMBLY;
    private static readonly StringComparer Paths = PathIdentity.Comparer;

    internal static JsonObject Run(ISldWorks app, JsonElement payload, CancellationToken cancel)
    {
        var args = new Payload(payload, Job);
        var pid = args.RequiredInt("pid", 1, int.MaxValue);
        var started = args.RequiredValue("started");
        Require(started.ValueKind == JsonValueKind.Number && started.TryGetInt64(out _),
            "Study generation ticks must be numeric.");
        var expectedTicks = started.GetInt64();
        var generation = FixtureGeneration.Read(app);
        Require(generation.Pid == pid && generation.Started.UtcTicks == expectedTicks && app.GetDocumentCount() == 0,
            "The study slot must contain the exact empty SolidWorks generation.");
        if (args.OptionalBool("prepareBackground", false))
        {
            args.RejectUnknown();
            cancel.ThrowIfCancellationRequested();
            var visibleBefore = app.Visible;
            var backgroundBefore = app.UserControlBackground;
            app.UserControlBackground = true;
            if (app.Visible)
                app.Visible = false;
            Require(FixtureGeneration.Read(app) == generation && !app.Visible && app.GetDocumentCount() == 0,
                "SolidWorks did not keep the exact empty study generation in background mode.");
            return new JsonObject
            {
                ["pid"] = pid,
                ["started"] = expectedTicks,
                ["visibleBefore"] = visibleBefore,
                ["backgroundBefore"] = backgroundBefore,
                ["visibleAfter"] = app.Visible,
                ["backgroundAfter"] = app.UserControlBackground,
            };
        }
        Require(!app.Visible, "The exact empty study generation is not hidden.");
        var startedUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
        var manifestPath = args.RequiredString("captureManifest");
        var digest = args.RequiredString("captureSha256");
        var outputLeaf = args.RequiredString("outputLeaf");
        var length = args.RequiredValue("dimensionMetres");
        args.RejectUnknown();
        Require(length.ValueKind == JsonValueKind.Number && length.TryGetDouble(out _),
            "Study variant dimension must be numeric.");
        var variantDepth = length.GetDouble();
        Require(variantDepth is >= .010 and <= .060 && ClosedStepPlan.IsStepLeaf(outputLeaf) &&
            digest.Length == 64 && digest.All(char.IsAsciiHexDigit), "Invalid study variant depth, STEP leaf or capture digest.");
        if (Path.GetDirectoryName(manifestPath) is not { } runPath || Path.GetDirectoryName(runPath) is not { } fixture ||
            !Paths.Equals(Path.GetFileName(manifestPath), CaptureFile) || !Paths.Equals(Path.GetFileName(runPath), "study-run") ||
            !Path.GetFileName(fixture).StartsWith("swagent-component-restore-", StringComparison.Ordinal) ||
            !Paths.Equals(Path.GetDirectoryName(fixture), Path.TrimEndingDirectorySeparator(Path.GetTempPath())))
            throw new IOException("The capture manifest must be in the disposable study-capture fixture.");

        using var run = OutputDirectory.Pin(runPath, FileObjectIdentity.ReadDirectory(runPath));
        using var manifestLease = run.OpenForBackup(CaptureFile, StudyCapturePublication.MaxManifestBytes);
        var capture = StudyCapturePublication.ReadCommitted(run, manifestLease, digest);
        var sourcePid = capture.GetProperty("sourcePid").GetInt32();
        Require(sourcePid > 0 && sourcePid != generation.Pid &&
            long.TryParse(capture.GetProperty("sourceStartUtcTicks").GetString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var sourceStart) && sourceStart > 0 &&
            capture.GetProperty("runFolderIdentity").Deserialize<FileObjectIdentity>() == run.Identity,
            "The study slot must differ from the source generation and hold the captured run directory.");

        var inputs = ReadFiles(capture, "capturedFiles");
        var originals = ReadFiles(capture, "originalInputs");
        var originalIds = originals.Select(file => file.State.Identity).ToHashSet();
        Require(inputs.Length == 3 && originals.Length == 3 && originalIds.Count == 3 &&
            inputs.Select(file => file.State.Identity).Distinct().Count() == 3 &&
            inputs.All(file => !originalIds.Contains(file.State.Identity) &&
                Paths.Equals(Path.GetDirectoryName(file.Path), run.Path)),
            "The capture is incomplete or aliases an original input.");
        var parent = inputs[0].Path;
        var child = inputs[1].Path;
        var sibling = inputs[2].Path;
        Require(Paths.Equals(Path.GetExtension(parent), ".SLDASM") && ClosedStepPlan.IsPartLeaf(Path.GetFileName(child)) &&
            ClosedStepPlan.IsPartLeaf(Path.GetFileName(sibling)) &&
            Paths.Equals(capture.GetProperty("targetPath").GetString(), originals[1].Path) &&
            Paths.Equals(capture.GetProperty("followerPath").GetString(), originals[2].Path),
            "The capture does not identify one parent assembly and its two matching parts.");
        var expectedDepth = capture.GetProperty("capturedChildDepthMetres").GetDouble();
        Require(LivePartDimension.SameValue(expectedDepth, .030) && !LivePartDimension.SameValue(expectedDepth, variantDepth),
            "The fixture must carry the verified dirty 30 mm capture and a distinct variant.");

        using var parentPin = run.OpenForBackup(Path.GetFileName(parent));
        using var childPin = run.OpenForBackup(Path.GetFileName(child));
        using var siblingPin = run.OpenForBackup(Path.GetFileName(sibling));
        OutputDirectory.OutputFile[] pins = [parentPin, childPin, siblingPin];
        RequireFiles(inputs, pins);
        RequireReferences(app, parent, child, sibling, cancel);
        Require(run.Find(outputLeaf) is null, "The study STEP destination must be new.");
        using var work = run.CreateChild("variant-" + Guid.NewGuid().ToString("N"));
        var staged = Path.Combine(work.Path, StagedFile);

        var partVisible = app.GetDocumentVisible(PartType);
        var assemblyVisible = app.GetDocumentVisible(AssemblyType);
        using var ui = new UiDocumentScope();
        var owned = inputs.Select(file => file.Path).ToHashSet(Paths);
        var openMs = 0L;
        var rebuildMs = 0L;
        var exportMs = 0L;
        string? variantHash = null;
        JsonObject? variantFaces = null;
        try
        {
            app.DocumentVisible(false, PartType);
            app.DocumentVisible(false, AssemblyType);
            RequireBound();
            RequireFiles(inputs, pins);
            var clock = Stopwatch.StartNew();
            var flags = swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly |
                swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight;
            int errors = 0, warnings = 0;
            var model = app.OpenDoc6(parent, AssemblyType, (int)flags, string.Empty, ref errors, ref warnings);
            try
            {
                // The three read pins deny write opens. Require read-only binding despite known sharing warnings.
                const int expectedWarnings = (int)(swFileLoadWarning_e.swFileLoadWarning_NeedsRegen |
                    swFileLoadWarning_e.swFileLoadWarning_ReadOnly | swFileLoadWarning_e.swFileLoadWarning_SharingViolation);
                Require(model is AssemblyDoc && Paths.Equals(model.GetPathName(), parent) && !model.Visible &&
                    model.IsOpenedReadOnly() && errors == 0 && (warnings & ~expectedWarnings) == 0,
                    $"Could not open the verified assembly in the hidden study generation ({errors}/{warnings}).");
                var assembly = (AssemblyDoc)model!;
                var target = WithResolvedChild(assembly, child, sibling, run, inputs);
                try
                {
                    openMs = clock.ElapsedMilliseconds;
                    using var baseline = LivePartState.Capture(target, Dimension, cancel, compareStrict: true);
                    Require(LivePartDimension.SameValue(baseline.Metres, expectedDepth) &&
                        baseline.NativeContentSha256() == capture.GetProperty("liveChildFingerprint").GetString(),
                        "The loaded study child does not reproduce its captured live content.");

                    RequireBound();
                    clock.Restart();
                    LivePartDimension.Set(target, Dimension, variantDepth);
                    LivePartDimension.Rebuild(target);
                    Require(model!.EditRebuild3() && model.ForceRebuild3(true), "The isolated assembly did not rebuild.");
                    ComObjects.Release(WithResolvedChild(assembly, child, sibling, run, inputs));
                    using var variant = LivePartState.Capture(target, Dimension, cancel, compareStrict: true);
                    Require(LivePartDimension.SameValue(variant.Metres, variantDepth) && baseline.GeometryChanged((PartDoc)target),
                        "The rebuilt study child did not reproduce the requested dimension.");
                    variantHash = variant.NativeContentSha256();
                    variantFaces = PlanarFaceProbe.Read(app, target, child, cancel, compareStrict: true);
                    Require(variantFaces["sourceNativeSha256"]?.GetValue<string>() == variantHash,
                        $"The rebuilt variant hash {variantHash} disagrees with planar snapshot {variantFaces["sourceNativeSha256"]}.");
                    rebuildMs = clock.ElapsedMilliseconds;

                    RequireBound();
                    RequireFiles(inputs, pins);
                    clock.Restart();
                    ClosedPartStepExport.Write(target, child, staged, "Default");
                    exportMs = clock.ElapsedMilliseconds;
                    RequireBound();
                }
                finally { ComObjects.Release(target); }
            }
            finally { ComObjects.Release(model); }
        }
        finally
        {
            try { CloseOwned(app, ui, parent, owned); }
            finally
            {
                try { app.DocumentVisible(assemblyVisible, AssemblyType); }
                finally { app.DocumentVisible(partVisible, PartType); }
            }
        }

        RequireBound();
        Require(app.GetDocumentCount() == 0 && app.GetDocumentVisible(PartType) == partVisible &&
            app.GetDocumentVisible(AssemblyType) == assemblyVisible, "The study fixture did not leave its owned instance clean.");
        RequireFiles(inputs, pins);
        RequireReferences(app, parent, child, sibling, cancel);
        using var output = work.Open(StagedFile);
        Require(output.State.Length > 0, "The study variant did not produce STEP bytes.");
        output.MoveNoReplace(run, outputLeaf);
        var finishedUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
        return new JsonObject
        {
            ["pid"] = pid,
            ["started"] = expectedTicks,
            ["solidWorksRevision"] = app.RevisionNumber(),
            ["captureManifest"] = manifestPath,
            ["captureSha256"] = manifestLease.State.Sha256,
            ["sourcePid"] = sourcePid,
            ["sourceStartUtcTicks"] = capture.GetProperty("sourceStartUtcTicks").GetString(),
            ["capturedDepthMetres"] = expectedDepth,
            ["variantDepthMetres"] = variantDepth,
            ["variantNativeSha256"] = variantHash,
            ["variantPlanarFaces"] = variantFaces,
            ["stepPath"] = Path.Combine(run.Path, outputLeaf),
            ["stepSha256"] = output.State.Sha256,
            ["openMs"] = openMs,
            ["rebuildMs"] = rebuildMs,
            ["exportMs"] = exportMs,
            ["startedCadUtcTicks"] = startedUtcTicks.ToString(CultureInfo.InvariantCulture),
            ["finishedCadUtcTicks"] = finishedUtcTicks.ToString(CultureInfo.InvariantCulture),
            ["remainingDocuments"] = app.GetDocumentCount(),
        };

        void RequireBound()
        {
            cancel.ThrowIfCancellationRequested();
            run.RequireCurrent();
            Require(FixtureGeneration.Read(app) == generation && !app.Visible, "The hidden study generation changed.");
        }
    }

    private static CapturedFile[] ReadFiles(JsonElement manifest, string name) =>
        manifest.GetProperty(name).EnumerateArray().Select(row => new CapturedFile(
            row.GetProperty("path").GetString() ?? throw new IOException("A capture path is missing."),
            row.GetProperty("state").Deserialize<FileFingerprint>() ?? throw new IOException("A capture fingerprint is missing."))).ToArray();

    private static void RequireFiles(CapturedFile[] expected, OutputDirectory.OutputFile[] pinned)
    {
        foreach (var (file, pin) in expected.Zip(pinned))
        {
            var state = pin.ReadCurrentState();
            Require(state.Identity == file.State.Identity && state.Length == file.State.Length &&
                state.Sha256 == file.State.Sha256, "A pinned capture input changed.");
        }
    }

    private static void RequireReferences(ISldWorks app, string parent, string child, string sibling, CancellationToken cancel)
    {
        Require(ClosedPartReferenceGraph.ReadDirect(app, parent).ToHashSet(Paths).SetEquals([child, sibling]),
            "The captured assembly refers outside the exact checked file set.");
        Require(ClosedPartReferenceGraph.ReadDirect(app, child).Length == 0 &&
            ClosedPartReferenceGraph.ReadDirect(app, sibling).Length == 0,
            "The captured children must have no further dependencies.");
        var graph = ClosedPartReferenceGraph.Inspect(app, parent, cancel);
        Require(graph.Select(node => node.Path).ToHashSet(Paths).SetEquals([parent, child, sibling]) &&
            graph.Skip(1).All(node => node.References.Length == 0), "The captured assembly's dependency closure changed.");
    }

    private static ModelDoc2 WithResolvedChild(AssemblyDoc assembly, string child, string sibling, OutputDirectory run, CapturedFile[] inputs)
    {
        var components = ComObjects.AsArray(assembly.GetComponents(false));
        var expected = new HashSet<string>([child, sibling], Paths);
        ModelDoc2? target = null;
        try
        {
            Require(components.Length == 2, "The private study assembly does not resolve to two components.");
            foreach (var item in components)
            {
                if (item is not Component2 component)
                    throw new IOException("A study component is unresolved.");
                var path = component.GetPathName();
                Require(expected.Remove(path), "SolidWorks resolved a component outside the captured set.");
                var resolved = component.GetModelDoc2();
                try
                {
                    Require(resolved is ModelDoc2 model && model is PartDoc && !model.Visible && model.IsOpenedReadOnly() &&
                        Paths.Equals(model.GetPathName(), path) &&
                        run.Find(Path.GetFileName(path)) == inputs.Single(file => Paths.Equals(file.Path, path)).State.Identity,
                        "A study component escaped its pinned capture file.");
                    if (Paths.Equals(path, child))
                    {
                        target = (ModelDoc2)resolved!;
                        resolved = null;
                    }
                }
                finally { ComObjects.Release(resolved); }
            }
            Require(target is not null && expected.Count == 0, "The requested variant child was not uniquely resolved.");
            var result = target!;
            target = null;
            return result;
        }
        finally
        {
            ComObjects.Release(target);
            foreach (var item in components)
                ComObjects.Release(item);
        }
    }

    private static void CloseOwned(ISldWorks app, UiDocumentScope ui, string parent, HashSet<string> owned)
    {
        foreach (var document in ui.Inventory(app).OrderByDescending(document => Paths.Equals(document.Path, parent)))
        {
            if (owned.Contains(document.Path) && ui.Inventory(app).Contains(document))
                app.QuitDoc(document.Path);
        }
    }

    private static void Require(bool condition, string error)
    {
        if (!condition)
            throw new IOException(error);
    }

    private sealed record CapturedFile(string Path, FileFingerprint State);
}
#endif
