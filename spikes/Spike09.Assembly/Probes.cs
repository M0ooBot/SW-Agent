using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike09;

internal sealed partial class Experiment
{
    private static List<Feature> Mates(ModelDoc2 doc, ComScope com)
    {
        var result = new List<Feature>();
        for (var feature = com.Add(doc.FirstFeature() as Feature); feature is not null; feature = com.Add(feature.GetNextFeature() as Feature))
        {
            if (feature.GetTypeName2() != "MateGroup") continue;
            for (var mate = com.Add(feature.GetFirstSubFeature() as Feature); mate is not null; mate = com.Add(mate.GetNextSubFeature() as Feature))
                if (mate.GetTypeName2().StartsWith("Mate", StringComparison.Ordinal)) result.Add(mate);
        }
        return result;
    }

    private static string Reference(ModelDocExtension extension, object entity)
    {
        var bytes = extension.GetPersistReference3(entity) as byte[];
        return bytes is { Length: > 0 } ? Convert.ToBase64String(bytes) : "";
    }

    private async Task Identity()
    {
        string path = Path.Combine(folder, "Identity.SLDASM");
        var (tokens, expectedNames) = await RunOwned(app =>
        {
            using var com = new ComScope();
            var f = CreateFixture(app, com);
            var anchor = Insert(f.Doc, f.Anchor, com);
            var follower = Insert(f.Doc, f.Follower, com, 0.10);
            _ = Mate(f.Doc, OccurrencePlane(anchor, 0, com), OccurrencePlane(follower, 0, com), swMateType_e.swMateCOINCIDENT, com);
            RequireSave(Save(f.Doc, path));
            var feature = Mates(f.Doc, com).Single();
            var extension = com.Add(f.Doc.Extension);
            IdentityToken[] baseline = [
                new("component", follower.Name2, Reference(extension, follower), follower.GetID()),
                new("mateFeature", feature.Name, Reference(extension, feature), null),
            ];
            log.Event("identity.before", new { tokens = baseline });
            _ = Insert(f.Doc, f.Driver, com, 0.05);
            var afterAct = IdentityChild.Resolve(f.Doc, baseline);
            log.Event("identity.afterAct", new { tokens = afterAct });
            IdentityChild.Check(afterAct, baseline.Select(token => token.OriginalName).ToArray());
            feature.Name = "ProbeMateRenamed";
            RenameComponent(app, f.Doc, follower);
            var afterRename = IdentityChild.Resolve(f.Doc, baseline);
            log.Event("identity.afterRename", new { tokens = afterRename, mateActual = feature.Name, componentActual = follower.Name2 });
            Require(feature.Name == "ProbeMateRenamed" && follower.Name2.StartsWith("ProbeComponentRenamed-", StringComparison.Ordinal),
                "The component and mate feature renames did not both take effect.");
            string[] names = [follower.Name2, feature.Name];
            IdentityChild.Check(afterRename, names);
            return (baseline, names);
        });

        var input = Path.Combine(folder, "identity-in.json");
        var output = Path.Combine(folder, "identity-out.json");
        await File.WriteAllTextAsync(input, JsonSerializer.Serialize(new IdentityInput(path, tokens, expectedNames)));
        var start = new ProcessStartInfo(System.Environment.ProcessPath ?? throw new InvalidOperationException("Process path unavailable.")) { UseShellExecute = false };
        foreach (var arg in new[] { "--read-identities", session.Pid.ToString(CultureInfo.InvariantCulture), input, output })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start identity child.");
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException)
        {
            child.Kill();
            throw new InvalidOperationException("Identity child did not finish within 30 seconds.");
        }
        if (child.ExitCode != 0) throw new InvalidOperationException($"Identity child exited {child.ExitCode}.");
        using var result = JsonDocument.Parse(await File.ReadAllTextAsync(output));
        log.Event("identity.freshStaProcess", result.RootElement.Clone());
    }

    private static void RenameComponent(ISldWorks app, ModelDoc2 doc, Component2 component)
    {
        int preference = (int)swUserPreferenceToggle_e.swExtRefUpdateCompNames;
        bool original = app.GetUserPreferenceToggle(preference);
        try
        {
            app.SetUserPreferenceToggle(preference, false);
            Require(!app.GetUserPreferenceToggle(preference), "Could not clear the component rename preference.");
            if (!component.Select4(false, null, false)) throw new InvalidOperationException("Could not select component for rename.");
            string before = component.Name2;
            component.Name2 = "ProbeComponentRenamed";
            if (component.Name2 == before) throw new InvalidOperationException("Component rename did not take.");
        }
        finally
        {
            RestoreRenamePreference(app, preference, original);
            doc.ClearSelection2(true);
        }
    }

    private static void RestoreRenamePreference(ISldWorks app, int preference, bool original)
    {
        try
        {
            app.SetUserPreferenceToggle(preference, original);
            Require(app.GetUserPreferenceToggle(preference) == original, "Readback disagreed with the saved preference.");
        }
        catch (Exception ex)
        {
            throw new RestoreFailedException($"Component rename preference restoration could not be verified: {ex.Message}");
        }
    }

    private static object Inventory(ISldWorks app)
    {
        var snapshot = Snap.Of(app);
        if (!snapshot.Readable) throw new InvalidOperationException("Could not read complete open inventory.");
        using var com = new ComScope();
        var states = snapshot.Documents.OrderBy(doc => doc.Title, StringComparer.Ordinal).Select(state =>
        {
            var doc = com.Add(Docs.Find(app, state.Path.Length == 0 ? state.Title : state.Path))
                ?? throw new InvalidOperationException($"Could not find {state.Title}.");
            var manager = com.Add(doc.SelectionManager as SelectionMgr)
                ?? throw new InvalidOperationException($"Could not read selection in {state.Title}.");
            var extension = com.Add(doc.Extension);
            var picks = Enumerable.Range(1, manager.GetSelectedObjectCount2(-1)).Select(index =>
            {
                var item = com.Add(manager.GetSelectedObject6(index, -1));
                string reference = item is null ? "" : Reference(extension, item);
                Require(reference.Length > 0, $"No persistent reference for selection {index} in {state.Title}.");
                return new { type = manager.GetSelectedObjectType3(index, -1), mark = manager.GetSelectedObjectMark(index),
                    reference, name = (item as Feature)?.Name };
            }).ToArray();
            var configuration = com.Add(doc.GetActiveConfiguration() as Configuration);
            Require(configuration is not null, $"No active configuration in {state.Title}.");
            return new { state, stamp = doc.GetUpdateStamp(), configuration = configuration!.Name, picks,
                readOnly = doc.IsOpenedReadOnly(), features = ModelReads.Tree(doc) };
        }).ToArray();
        return new { snapshot.ActiveDocument, snapshot.DocumentVisible, states };
    }

    private sealed record InterferenceResult(double Volume, string[] Occurrences);

    private void Interference(ISldWorks app, Fixture f, ComScope com)
    {
        var anchor = Insert(f.Doc, f.Anchor, com);
        var driver = Insert(f.Doc, f.Driver, com, 0.015);
        Place(app, f.Doc, anchor, 0, true, com);
        Place(app, f.Doc, driver, 0.015, false, com);
        string[] expected = [anchor.Name2, driver.Name2];
        Array.Sort(expected, StringComparer.Ordinal);
        RequireSave(Save(f.Doc, Path.Combine(folder, "Interference.SLDASM")));
        var plane = Plane(f.Doc, 0, com);
        var selection = com.Add(f.Doc.SelectionManager as SelectionMgr) ?? throw new InvalidOperationException("No assembly selection manager.");
        if (!plane.Select2(false, 11) || selection.GetSelectedObjectCount2(-1) != 1 || selection.GetSelectedObjectMark(1) != 11)
            throw new InvalidOperationException("Could not establish the nonempty marked assembly selection witness.");
        _ = Measure("markedPlane");
        f.Doc.ClearSelection2(true);
        Require(f.Doc.ForceRebuild3(false), "The assembly could not rebuild before the component-pair trial.");
        RequireSave(Save(f.Doc, Path.Combine(folder, "Interference.SLDASM")));
        Require(anchor.Select4(false, null, false) && driver.Select4(true, null, false) &&
            selection.GetSelectedObjectCount2(-1) == 2, "Could not select both overlapping components.");
        var pair = Measure("componentPair");
        Require(pair.Count == 1 && pair.Results.Length == pair.Count && double.IsFinite(pair.Results[0].Volume) &&
            pair.Results[0].Volume > 0 && expected.SequenceEqual(pair.Results[0].Occurrences, StringComparer.Ordinal),
            "Interference read did not return the expected positive volume for the two overlapping occurrences.");

        (int Count, InterferenceResult[] Results) Measure(string trial)
        {
            var before = Inventory(app);
            var hashes = FileHashes();
            var manager = com.Add(((AssemblyDoc)f.Doc).InterferenceDetectionManager);
            int count;
            InterferenceResult[] results;
            try
            {
                manager.TreatCoincidenceAsInterference = false;
                manager.TreatSubAssembliesAsComponents = false;
                manager.IncludeMultibodyPartInterferences = false;
                manager.MakeInterferingPartsTransparent = false;
                count = manager.GetInterferenceCount();
                results = (manager.GetInterferences() as object[] ?? []).Select(item =>
                {
                    var interference = com.Add((Interference)item);
                    var occurrences = (com.Add(interference.Components) as object[] ?? [])
                        .Select(component => com.Add((Component2)component).Name2)
                        .Order(StringComparer.Ordinal).ToArray();
                    return new InterferenceResult(interference.Volume, occurrences);
                }).ToArray();
            }
            finally { manager.Done(); }
            var after = Inventory(app);
            var afterHashes = FileHashes();
            bool inventoryEqual = JsonSerializer.Serialize(before) == JsonSerializer.Serialize(after);
            bool filesEqual = hashes.SequenceEqual(afterHashes, StringComparer.Ordinal);
            log.Event("interference.read", new { trial, count, results, expected, before, after, hashes, afterHashes, inventoryEqual, filesEqual });
            log.Event("interference.classified", new { trial, verifiedRead = inventoryEqual && filesEqual });
            return (count, results);
        }
    }

    private static double[] Frame(Component2 component, ComScope com) =>
        com.Add(component.Transform2).ArrayData as double[]
        ?? throw new InvalidOperationException($"Cannot read {component.Name2} transform.");

    private static double Delta(double[] before, double[] after) =>
        before.Zip(after, (left, right) => Math.Abs(left - right)).Max();

    private static object[] Equations(EquationMgr manager) => Enumerable.Range(0, manager.GetCount())
        .Select(index => (object)new { text = manager.Equation[index], value = manager.Value[index], global = manager.GlobalVariable[index] }).ToArray();

    private static string AngleDimension(ModelDoc2 doc, Feature feature, ComScope com)
    {
        var display = com.Add(feature.GetFirstDisplayDimension() as DisplayDimension)
            ?? throw new InvalidOperationException($"No displayed dimension for {feature.Name}.");
        var dimension = com.Add(display.GetDimension2(0))
            ?? throw new InvalidOperationException($"No dimension for {feature.Name}.");
        var full = dimension.FullName;
        var separator = full.LastIndexOf('@');
        if (separator <= 0) throw new InvalidOperationException($"Unexpected angle dimension full name {full} in {doc.GetTitle()}.");
        return full[..separator];
    }

    private static void RemoveMate(ModelDoc2 doc, Feature feature, ComScope com)
    {
        doc.ClearSelection2(true);
        if (!feature.Select2(false, 0) || !com.Add(doc.Extension).DeleteSelection2(0))
            throw new InvalidOperationException($"Could not remove {feature.Name}.");
        doc.ClearSelection2(true);
    }

    private static Entity CylindricalFace(Component2 component, ComScope com)
    {
        var body = com.Add(component.GetBody() as Body2) ?? throw new InvalidOperationException($"No body in {component.Name2}.");
        for (var face = com.Add(body.GetFirstFace() as Face2); face is not null; face = com.Add(face.GetNextFace() as Face2))
            if (com.Add(face.GetSurface() as Surface)?.IsCylinder() == true) return (Entity)face;
        throw new InvalidOperationException($"No cylindrical face in {component.Name2}.");
    }

    private static void CylinderMate(ModelDoc2 doc, Component2 first, Component2 second, swMateType_e type, ComScope com)
    {
        var selection = com.Add(doc.SelectionManager as SelectionMgr) ?? throw new InvalidOperationException("No assembly selection manager.");
        var data = com.Add(selection.CreateSelectData());
        data.Mark = 1;
        doc.ClearSelection2(true);
        try
        {
            if (!CylindricalFace(first, com).Select4(false, data) || !CylindricalFace(second, com).Select4(true, data))
                throw new InvalidOperationException($"Could not select both cylinders for {type}.");
            var mate = com.Add(((AssemblyDoc)doc).AddMate5((int)type, (int)swMateAlign_e.swMateAlignCLOSEST, false,
                0, 0, 0, 1, 1, 0, 0, 0, false, false, 0, out int status));
            if (mate is null || status != (int)swAddMateError_e.swAddMateError_NoError)
                throw new InvalidOperationException($"Cylinder mate {type} failed: {(swAddMateError_e)status}.");
        }
        finally { doc.ClearSelection2(true); }
    }

    private static void Place(ISldWorks app, ModelDoc2 doc, Component2 component, double x, bool fixedPosition, ComScope com)
    {
        var assembly = (AssemblyDoc)doc;
        doc.ClearSelection2(true);
        if (component.IsFixed())
        {
            if (!component.Select4(false, null, false)) throw new InvalidOperationException($"Could not select {component.Name2} to float it.");
            assembly.UnfixComponent();
        }
        var math = com.Add((MathUtility)app.GetMathUtility());
        var frame = com.Add((MathTransform)math.CreateTransform(new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, x, 0, 0, 1, 0, 0, 0 }));
        component.Transform2 = frame;
        if (fixedPosition)
        {
            if (!component.Select4(false, null, false)) throw new InvalidOperationException($"Could not select {component.Name2} to fix it.");
            assembly.FixComponent();
        }
        doc.ClearSelection2(true);
        if (component.IsFixed() != fixedPosition || Delta(Frame(component, com), (double[])frame.ArrayData) > Tolerance)
            throw new InvalidOperationException($"Could not place {component.Name2} at the requested frame.");
    }

    private void Drive(ISldWorks app, Fixture f, ComScope com, bool verifyMotion = true)
    {
        var anchor = Insert(f.Doc, f.Anchor, com);
        var secondAnchor = Insert(f.Doc, f.Anchor, com, 0.08);
        var driver = Insert(f.Doc, f.Driver, com);
        var drivenGear = Insert(f.Doc, f.Driver, com, 0.08);
        var follower = Insert(f.Doc, f.Follower, com, 0.04);
        Place(app, f.Doc, anchor, 0, true, com);
        Place(app, f.Doc, secondAnchor, 0.08, true, com);
        Place(app, f.Doc, driver, 0, false, com);
        Place(app, f.Doc, drivenGear, 0.08, false, com);
        Place(app, f.Doc, follower, 0.04, false, com);
        foreach (var component in new[] { driver, drivenGear })
            _ = Mate(f.Doc, Plane(f.Doc, 0, com), OccurrencePlane(component, 0, com), swMateType_e.swMateCOINCIDENT, com);
        CylinderMate(f.Doc, anchor, driver, swMateType_e.swMateCONCENTRIC, com);
        CylinderMate(f.Doc, secondAnchor, drivenGear, swMateType_e.swMateCONCENTRIC, com);
        CylinderMate(f.Doc, driver, drivenGear, swMateType_e.swMateGEAR, com);
        _ = Mate(f.Doc, OccurrencePlane(driver, 1, com), OccurrencePlane(follower, 1, com), swMateType_e.swMateCOINCIDENT, com);
        Feature AddAngle(double radians) => Mate(f.Doc, Plane(f.Doc, 1, com), OccurrencePlane(driver, 1, com),
            swMateType_e.swMateANGLE, com, radians, swMateAlign_e.swMateAlignALIGNED);
        var setup = AddAngle(Math.PI / 6);
        if (!f.Doc.EditRebuild3()) throw new InvalidOperationException("Initial angle did not rebuild.");
        RemoveMate(f.Doc, setup, com);

        var equations = com.Add(f.Doc.GetEquationMgr());
        if (equations.Add2(-1, "\"ProbeExisting\" = 17", true) < 0)
            throw new InvalidOperationException("Could not add unrelated equation.");
        RequireSave(Save(f.Doc, Path.Combine(folder, "Drive.SLDASM")));
        if (!verifyMotion) return;
        var hashes = FileHashes();
        Component2[] components = [anchor, secondAnchor, driver, drivenGear, follower];
        double[][] Frames() => components.Select(component => Frame(component, com)).ToArray();
        var baseline = Frames();
        var before = Equations(equations);
        var matesBefore = Mates(f.Doc, com).Select(feature => feature.Name).ToArray();
        bool driverFixed = driver.IsFixed();
        bool followerFixed = follower.IsFixed();
        var angle = AddAngle(Math.PI / 6);
        string name = AngleDimension(f.Doc, angle, com);
        int global = equations.Add2(-1, "\"ProbeDrive\" = 30deg", true);
        int link = equations.Add2(-1, $"\"{name}\" = \"ProbeDrive\"", true);
        log.Event("drive.setup", new { global, link, angle = angle.Name, dimension = name, equations = Equations(equations), driverFixed, followerFixed, baseline });
        if (global < 0 || link < 0) throw new InvalidOperationException("Failed to insert temporary equation and global.");

        double[][] Step(int degrees, string stage)
        {
            equations.Equation[global] = $"\"ProbeDrive\" = {degrees.ToString(CultureInfo.InvariantCulture)}deg";
            int evaluated = equations.EvaluateAll();
            bool rebuilt = f.Doc.EditRebuild3();
            var frames = Frames();
            int mateError = angle.GetErrorCode2(out bool warning);
            double? dimensionRadians = ModelReads.Dimension(f.Doc, name);
            log.Event(stage, new { degrees, evaluated, rebuilt, frames, equations = Equations(equations), mateError, warning, dimensionRadians });
            Require(rebuilt && mateError == 0 && !warning &&
                dimensionRadians is double actual && Math.Abs(actual - degrees * Math.PI / 180) <= Tolerance,
                $"The assembly plane angle did not solve at {degrees} degrees.");
            return frames;
        }

        var turned = Step(60, "drive.turned");
        var returned = Step(30, "drive.returned");
        int linkDeleted = equations.Delete(link);
        int globalDeleted = equations.Delete(global);
        RemoveMate(f.Doc, angle, com);
        bool finalRebuild = f.Doc.EditRebuild3();
        var final = Frames();
        var finalEquations = Equations(equations);
        var matesAfter = Mates(f.Doc, com).Select(feature => feature.Name).ToArray();
        var turnDeltas = baseline.Zip(turned, Delta).ToArray();
        var returnDeltas = baseline.Zip(returned, Delta).ToArray();
        var finalDeltas = baseline.Zip(final, Delta).ToArray();
        bool equationsEqual = Same(before, finalEquations);
        bool filesEqual = hashes.SequenceEqual(FileHashes(), StringComparer.Ordinal);
        var errors = ModelReads.WhatsWrong(f.Doc);
        double YawDelta(int index) => Math.Atan2(turned[index][1], turned[index][0]) - Math.Atan2(baseline[index][1], baseline[index][0]);
        log.Event("drive.summary", new
        {
            componentNames = components.Select(component => component.Name2).ToArray(), baseline, turned, returned, final, linkDeleted, globalDeleted, finalRebuild, matesBefore, matesAfter,
            turnDeltas, returnDeltas, finalDeltas, tolerance = Tolerance, driverYaw = YawDelta(2), drivenYaw = YawDelta(3), followerYaw = YawDelta(4),
            beforeEquations = before, finalEquations, equationsEqual, filesEqual, saveFlag = f.Doc.GetSaveFlag(), errors,
        });
        Require(!driverFixed && !followerFixed && turnDeltas[0] <= Tolerance && turnDeltas[1] <= Tolerance &&
            Math.Abs(YawDelta(2) - Math.PI / 6) <= Tolerance && Math.Abs(YawDelta(3) + Math.PI / 6) <= Tolerance &&
            Math.Abs(YawDelta(4) - Math.PI / 6) <= Tolerance, "The gear train and floating follower did not turn as expected.");
        Require(returnDeltas.All(delta => delta <= Tolerance) && finalDeltas.All(delta => delta <= Tolerance) &&
            finalRebuild && errors.Count == 0 && equationsEqual && filesEqual && f.Doc.GetSaveFlag() &&
            matesBefore.SequenceEqual(matesAfter, StringComparer.Ordinal), "The temporary drive did not leave the expected final state.");
    }
}
