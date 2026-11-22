using System.Diagnostics;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using static SwAgent.Study.StudyVariantPublicationProof;
using static SwAgent.Host.Jobs.PlanarStudyStep;

namespace SwAgent.Host.Jobs;

/// <summary>Rebuilds one captured read-only child on the exact isolated study STA.</summary>
internal static class StudyVariantAct
{
    internal const string Dimension = "D1@Boss-Extrude1";
    private const int PartType = (int)swDocumentTypes_e.swDocPART;
    private const int AssemblyType = (int)swDocumentTypes_e.swDocASSEMBLY;
    private static readonly StringComparer Paths = PathIdentity.Comparer;

    internal static JsonObject Run(ISldWorks app, StudyVariantRequest request, DataRoot data,
        Action<JobPhase> phase, CancellationToken cancel)
    {
        phase(JobPhase.Preflighting);
        RequireBound();
        Require(app.GetDocumentCount() == 0, "The exact hidden study generation must be empty before opening the capture.");
        using var capture = StudyVariantCapture.Open(request, data);
        phase(JobPhase.BackingUp);
        var paths = capture.Inputs.Select(file => file.Path).ToArray();
        StudyCaptureEligibility.RequireGraph(app, paths, cancel);
        StudyVariantPublication.RequireFresh(request, data, capture.Run);
        var stageLeaf = $".variant-unpublished-{Guid.NewGuid():N}";
        Authority authority;
        using (var stage = capture.Run.CreateChild(stageLeaf))
        {
            var portablePath = Path.Combine(stage.Path, StepName);
            var partVisible = app.GetDocumentVisible(PartType);
            var assemblyVisible = app.GetDocumentVisible(AssemblyType);
            using var ui = new UiDocumentScope();
            var openMs = 0L;
            var rebuildMs = 0L;
            var exportMs = 0L;
            string variantHash;
            StudyVariantGeometry.NativeBox native;
            var started = DateTimeOffset.UtcNow;
            try
            {
                phase(JobPhase.Acting);
                app.DocumentVisible(false, PartType);
                app.DocumentVisible(false, AssemblyType);
                RequireBound();
                capture.RequireCurrent();
                StudyCaptureEligibility.RequireGraph(app, paths, cancel);
                var clock = Stopwatch.StartNew();
                var flags = swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly |
                    swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight;
                int errors = 0, warnings = 0;
                var model = app.OpenDoc6(capture.Assembly, AssemblyType, (int)flags, string.Empty, ref errors, ref warnings);
                try
                {
                    const int expectedWarnings = (int)(swFileLoadWarning_e.swFileLoadWarning_NeedsRegen |
                        swFileLoadWarning_e.swFileLoadWarning_ReadOnly | swFileLoadWarning_e.swFileLoadWarning_SharingViolation);
                    Require(model is AssemblyDoc && Paths.Equals(model.GetPathName(), capture.Assembly) && !model.Visible &&
                        model.IsOpenedReadOnly() && errors == 0 && (warnings & ~expectedWarnings) == 0,
                        $"Could not open the pinned capture assembly in the hidden generation ({errors}/{warnings}).");
                    var assembly = (AssemblyDoc)model!;
                    var target = BindTarget(app, assembly, capture);
                    try
                    {
                        using var baseline = LivePartState.Capture(target, Dimension, cancel, compareStrict: true);
                        Require(LivePartDimension.SameValue(baseline.Metres, capture.DepthMetres) &&
                            baseline.NativeContentSha256() == capture.NativeSha256,
                            "The loaded study part does not reproduce its captured live content.");
                        var baselineSample = PlanarFaceProbe.Read(app, target, capture.Part, cancel, compareStrict: true, requireRectangularSolid: true);
                        var fixedAnchor = StudyVariantGeometry.Measure(baselineSample, request.Input.Datum, capture.DepthMetres);
                        openMs = clock.ElapsedMilliseconds;
                        RequireBound();
                        clock.Restart();
                        LivePartDimension.Set(target, Dimension, request.Input.DimensionMetres);
                        LivePartDimension.Rebuild(target);
                        Require(model!.EditRebuild3() && model.ForceRebuild3(true), "The isolated assembly did not rebuild.");
                        ComObjects.Release(BindTarget(app, assembly, capture));
                        using var variant = LivePartState.Capture(target, Dimension, cancel, compareStrict: true);
                        Require(LivePartDimension.SameValue(variant.Metres, request.Input.DimensionMetres) &&
                            baseline.GeometryChanged((PartDoc)target), "The rebuilt study child did not reproduce the requested dimension.");
                        variantHash = variant.NativeContentSha256();
                        var sample = PlanarFaceProbe.Read(app, target, capture.Part, cancel, compareStrict: true, requireRectangularSolid: true);
                        Require(sample["sourceNativeSha256"]?.GetValue<string>() == variantHash,
                            "The rebuilt native geometry changed during face sampling.");
                        native = StudyVariantGeometry.Measure(sample, request.Input.Datum, variant.Metres);
                        StudyVariantGeometry.RequireFixedAnchor(fixedAnchor, native);
                        rebuildMs = clock.ElapsedMilliseconds;

                        RequireBound();
                        capture.RequireCurrent();
                        stage.RequireCurrent();
                        clock.Restart();
                        ClosedPartStepExport.Write(target, capture.Part, portablePath, "Default");
                        exportMs = clock.ElapsedMilliseconds;
                        RequireBound();
                    }
                    finally { ComObjects.Release(target); }
                }
                finally { ComObjects.Release(model); }
            }
            finally
            {
                try { CloseOwned(app, ui, capture, paths); }
                finally
                {
                    try { app.DocumentVisible(assemblyVisible, AssemblyType); }
                    finally { app.DocumentVisible(partVisible, PartType); }
                }
            }

            phase(JobPhase.Verifying);
            RequireBound();
            Require(app.GetDocumentCount() == 0 && app.GetDocumentVisible(PartType) == partVisible &&
                app.GetDocumentVisible(AssemblyType) == assemblyVisible, "The isolated instance did not release its verified documents.");
            capture.RequireCurrent();
            StudyCaptureEligibility.RequireGraph(app, paths, cancel);
            var timings = new Timings(openMs, rebuildMs, exportMs, started, DateTimeOffset.UtcNow);
            authority = StudyVariantPublication.Prepare(request, data, capture, stage, native, variantHash, app.RevisionNumber(), timings);
            RequireBound();
            capture.RequireCurrent();
            RequireCandidate(stage, authority);
        }
        // NTFS cannot rename a directory with child handles open. This move creates an inert
        // candidate. The separate commit marker is written only after reacquiring both leases.
        capture.Run.PublishChild(stageLeaf, authority.Directory, FinalName(request));
        return StudyVariantPublication.Commit(request, data, capture.Run, authority, () =>
        {
            RequireBound();
            capture.RequireCurrent();
        });

        void RequireBound()
        {
            cancel.ThrowIfCancellationRequested();
            var pid = app.GetProcessID();
            using var process = Process.GetProcessById(pid);
            Require(request.Instance.Pid == pid && request.Instance.Start.UtcTicks == process.StartTime.ToUniversalTime().Ticks &&
                !app.Visible, "The exact hidden study generation changed or is visible.");
        }
    }

    private static ModelDoc2 BindTarget(ISldWorks app, AssemblyDoc assembly, StudyVariantCapture capture)
    {
        var components = ComObjects.AsArray(assembly.GetComponents(false));
        var expected = new HashSet<string>([capture.Part, capture.Sibling], Paths);
        ModelDoc2? target = null;
        try
        {
            Require(components.Length == 2 && app.GetDocumentCount() == 3,
                "The private assembly must resolve only the expected two native parts.");
            foreach (var item in components)
            {
                if (item is not Component2 component || component.IsSuppressed())
                    throw new IOException("A captured study component is suppressed or unresolved.");
                var path = component.GetPathName();
                Require(expected.Remove(path), "The opened assembly resolved a reference outside the pinned captured set.");
                var resolved = component.GetModelDoc2();
                try
                {
                    Require(resolved is ModelDoc2 model && model is PartDoc && !model.Visible && model.IsOpenedReadOnly() &&
                        Paths.Equals(model.GetPathName(), path) &&
                        capture.Run.Find(Path.GetFileName(path)) == capture.Inputs.Single(file => Paths.Equals(file.Path, path)).State.Identity,
                        "A resolved study component escaped its pinned native file.");
                    if (Paths.Equals(path, capture.Part))
                    {
                        target = (ModelDoc2)resolved!;
                        resolved = null;
                    }
                }
                finally { ComObjects.Release(resolved); }
            }
            Require(target is not null && expected.Count == 0, "The requested native child is missing or ambiguous in the opened assembly.");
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

    private static void CloseOwned(ISldWorks app, UiDocumentScope ui, StudyVariantCapture capture, string[] paths)
    {
        var owned = paths.ToHashSet(Paths);
        foreach (var document in ui.Inventory(app).OrderByDescending(document => Paths.Equals(document.Path, capture.Assembly)))
        {
            if (owned.Contains(document.Path) && ui.Inventory(app).Contains(document))
                app.QuitDoc(document.Path);
        }
    }
}
