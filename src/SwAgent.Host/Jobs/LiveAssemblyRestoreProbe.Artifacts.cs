#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal sealed partial class LiveAssemblyRestoreProbe
{
    private const double SavedDepth = .025;
    private const double UnsavedDepth = .022;

    private static bool Verified(Observation observation) =>
        observation.GeometryMatches && observation.ParentEditsMatch && observation.SaveFlagMatches;

    private static PartState ReadPart(ModelDoc2 model)
    {
        using var reads = new ComReads();
        var depth = reads.Add(model.Parameter(DimensionName) as Dimension)
            ?? throw new IOException("The target has no depth dimension.");
        var extension = reads.Add(model.Extension)!;
        return new(depth.SystemValue, model.GetSaveFlag(), model.GetUpdateStamp(), extension.NeedsRebuild2,
            extension.GetWhatsWrongCount(), KitReader.ActiveConfigurationOf(model, DocType.Part));
    }

    private static void ApplyDepth(ModelDoc2 model, double depth)
    {
        using var reads = new ComReads();
        var dimension = reads.Add(model.Parameter(DimensionName) as Dimension)
            ?? throw new IOException("The target has no depth dimension.");
        Require(dimension.SetSystemValue3(depth, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null) == 0 &&
            model.EditRebuild3() && Near(dimension.SystemValue, depth), "Could not rebuild the known unsaved extrusion edit.");
    }

    private void InspectArtifact(string path, FileFingerprint file, double expectedDepth, bool rebuild,
        JsonObject evidence, string label, Action checkInventory, Action<string, ModelDoc2> close, Action requireSource)
    {
        checkInventory();
        Require(FileFingerprint.Read(path) == file && ClosedPartReferenceGraph.ReadDirect(app, path).Length == 0,
            "The private archive changed or has unexpected dependencies.");
        using var reads = new ComReads();
        Require(reads.Add(app.GetOpenDocumentByName(path) as ModelDoc2) is null, "The private archive is already open.");
        var host = new SldWorksHiddenDocHost(app, generation.Pid, generation.Started);
        int type = (int)swDocumentTypes_e.swDocPART;
        bool previous = host.GetDocumentVisible(type);
        int count = app.GetDocumentCount();
        int errors;
        int warnings;
        ModelDoc2? model;
        try
        {
            host.SetDocumentVisible(false, type);
            model = reads.Add(UndoProbeJob.OpenNative(app, path, readOnly: !rebuild, out errors, out warnings));
        }
        finally { host.SetDocumentVisible(previous, type); }

        var trace = new JsonObject { ["path"] = path, ["errors"] = errors, ["warnings"] = warnings };
        evidence[label] = trace;
        Require(model is not null && Paths.Equals(model.GetPathName(), path) &&
            (warnings & (int)swFileLoadWarning_e.swFileLoadWarning_AlreadyOpen) == 0,
            "The archive open did not identify the expected new document. Any uncertain document was preserved.");
        bool inspectionCompleted = false;
        try
        {
            Require(app.GetDocumentCount() == count + 1 && errors == 0 &&
                (warnings == 0 || rebuild && warnings == (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen) &&
                model!.IsOpenedReadOnly() == !rebuild && !model.Visible && FileFingerprint.Read(path) == file,
                "The independent archive opened with unexpected settings.");
            requireSource();
            var initial = ReadPart(model!);
            trace["initial"] = JsonSerializer.SerializeToNode(initial);
            Require(Near(initial.Depth, expectedDepth), "The independent archive did not hold the expected dimension.");
            if (rebuild)
            {
                Require(model!.ForceRebuild3(true), "The private working copy would not rebuild.");
                int saveErrors = 0, saveWarnings = 0;
                Require(FileFingerprint.Read(path) == file, "The private working copy changed before saving.");
                bool saved = model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref saveErrors, ref saveWarnings);
                trace["save"] = JsonSerializer.SerializeToNode(new { saved, saveErrors, saveWarnings });
                Require(saved && saveErrors == 0 && saveWarnings == 0 && FileFingerprint.Read(path).Identity == file.Identity,
                    "The private rebuilt copy could not be saved to its owned file.");
            }

            var final = ReadPart(model!);
            trace["final"] = JsonSerializer.SerializeToNode(final);
            Require(Healthy(final, expectedDepth, dirty: false) &&
                model is PartDoc, "The independently opened artifact is not a healthy saved part.");
            var bodies = ComObjects.AsArray(((PartDoc)model!).GetBodies2((int)swBodyType_e.swSolidBody, false));
            foreach (var body in bodies)
                reads.Add(body);
            Require(bodies is [Body2], "The artifact does not hold one solid.");
            var solid = (Body2)bodies[0]!;
            Require(FaceAt(solid, expectedDepth, reads) is not null && FaceAt(solid, 0, reads) is not null,
                "The independent solid did not have the expected planar end faces.");
            trace["solidEndFaceMetres"] = expectedDepth;
            trace["sha256"] = FileFingerprint.Read(path).Sha256;
            requireSource();
            inspectionCompleted = true;
        }
        finally
        {
            try { close(path, model!); }
            catch (Exception ex) when (!inspectionCompleted && IsProbeFailure(ex))
            {
                trace["cleanupError"] = ex.Message;
            }
        }
        Require(app.GetDocumentCount() == count, "Private verification changed the source inventory.");
        requireSource();
    }

    private static bool Healthy(PartState state, double depth, bool dirty) =>
        Near(state.Depth, depth) && state.Dirty == dirty && state.Diagnostics == 0 && state.NeedsRebuild == 0 &&
        state.Configuration == "Default";

    private sealed record PartState(double Depth, bool Dirty, int Stamp, int NeedsRebuild, int Diagnostics, string? Configuration);
}
#endif
