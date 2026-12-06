using System.Diagnostics;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike11;

/// <summary>
/// SPEC/11 S4b acceptance fixtures, built and held open in the spike's own SolidWorks for a test-instance bridge to attach to:
/// <list type="bullet">
/// <item><c>s4b-loaded</c> (§6.4, #12 ask 4): an open assembly that loads two saved parts hidden, with its rollback bar left above its
/// last feature, the way a user leaves one on purpose (#25).</item>
/// <item><c>s4b-session</c> (§6.5, §6.6, #20, #22): an empty session for the parts the runner creates through SW-Agent, and an output
/// folder for the first-save set.</item>
/// </list>
/// While it holds, the spike stands in for the user: a file <c>hand-edit-&lt;n&gt;.json</c> naming an open document's title in the
/// run folder makes it edit that document by hand (a custom property, which sets the save flag, or with {"title", "kind": "geometry"}
/// a driving dimension and a rebuild), and it answers with
/// <c>hand-edit-&lt;n&gt;.done</c>. The release file ends the hold; the spike then closes its own documents.
/// </summary>
public static class S4bFixtures
{
    public static async Task Loaded(Probe p, int holdMinutes)
    {
        string dir = Path.Combine(p.Folder, "s4b-loaded");
        Directory.CreateDirectory(dir);
        string plate = Path.Combine(dir, "plate.SLDPRT"), peg = Path.Combine(dir, "peg.SLDPRT");
        string holder = Path.Combine(dir, "holder.SLDASM");
        string planeName = "";
        await p.Run("s4b.loaded.build", app =>
        {
            p.BoxPart(app, plate, 40, 30, 10);
            p.CylinderPart(app, peg, 4, 25);
            var a = p.NewAssembly(app);
            var asm = (AssemblyDoc)a;
            Probe.Add(asm, plate, 0, 0, 0);
            Probe.Add(asm, peg, 0.08, 0, 0);
            a.EditRebuild3();
            // An assembly feature after the components, for the rollback bar to sit above.
            Probe.Require(a.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0), "select the assembly's front plane");
            var plane = a.FeatureManager.InsertRefPlane((int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance, 0.02, 0, 0, 0, 0)
                as Feature ?? throw new InvalidOperationException("No reference plane in the assembly.");
            planeName = plane.Name;
            a.ClearSelection2(true);
            a.EditRebuild3();
            Probe.SaveAs(a, holder);
            Probe.CloseAllOwn(app, p.Log);
        }, minutes: 10);

        var opened = await p.Run("s4b.loaded.open", app =>
        {
            var a = Probe.Open(app, holder);
            // The rollback bar the user left up: above the assembly's last feature.
            var rolled = a.FeatureManager.EditRollback((int)swMoveRollbackBarTo_e.swMoveRollbackBarToBeforeFeature, planeName);
            var last = a.FeatureByPositionReverse(0) as Feature;
            return new { rolled, lastRolledBack = last?.IsRolledBack(), active = Probe.ActiveTitle(app), docs = Probe.Docs(app) };
        });
        await Hold(p, "s4b-loaded", holdMinutes, new { holder, plate, peg, planeName, opened });
    }

    public static async Task Session(Probe p, int holdMinutes)
    {
        string dir = Path.Combine(p.Folder, "s4b-session");
        string output = Path.Combine(dir, "saveset");
        Directory.CreateDirectory(output);
        await Hold(p, "s4b-session", holdMinutes, new { output, docs = await p.Run("s4b.session.docs", app => Probe.Docs(app)) });
    }

    private static async Task Hold(Probe p, string name, int holdMinutes, object fixture)
    {
        string release = Path.Combine(p.RunFolder, "release");
        string ready = Path.Combine(p.RunFolder, "ready.json");
        var instance = OwnedInstances.Require(p.Session.Pid);
        File.WriteAllText(ready, System.Text.Json.JsonSerializer.Serialize(new
        {
            pid = p.Session.Pid,
            startTicks = instance.StartTimeUtcTicks,
            revision = p.Session.Revision,
            fixture,
            release,
            runFolder = p.RunFolder,
        }, Probe.Indented));
        p.Log.Event($"{name}.ready", new { ready, release, holdMinutes });
        var deadline = DateTime.UtcNow.AddMinutes(holdMinutes);
        using var process = Process.GetProcessById(p.Session.Pid);
        while (!File.Exists(release) && DateTime.UtcNow < deadline)
        {
            p.Cancel.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                p.Log.Event($"{name}.solidWorksExited", new { at = JsonLog.Now() });
                return;
            }
            foreach (var request in Directory.GetFiles(p.RunFolder, "hand-edit-*.json"))
                await HandEdit(p, request);
            await Task.Delay(1000, p.Cancel);
        }
        p.Log.Event($"{name}.released", new { byFile = File.Exists(release), docs = await p.Run($"{name}.after", app => Probe.Docs(app)) });
    }

    // The user's hand edit of an open document: a custom property, which sets its save flag and raises a change notice.
    // A geometry edit from outside SW-Agent: the first driving dimension of the first feature that has one grows by a tenth, and the
    // part rebuilds. The kind of edit a user makes in the dimension box, from another COM client.
    private static (bool Edited, string Detail) ChangeFirstDimension(ModelDoc2 model)
    {
        for (var feature = (Feature?)model.FirstFeature(); feature is not null; feature = (Feature?)feature.GetNextFeature())
        {
            for (var display = (DisplayDimension?)feature.GetFirstDisplayDimension(); display is not null;
                display = (DisplayDimension?)feature.GetNextDisplayDimension(display))
            {
                if (display.GetDimension2(0) is not Dimension dimension || dimension.DrivenState != (int)swDimensionDrivenState_e.swDimensionDriving)
                    continue;
                var value = dimension.SystemValue;
                var status = dimension.SetSystemValue3(value * 1.1, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                var rebuilt = model.EditRebuild3();
                return (status == (int)swSetValueReturnStatus_e.swSetValue_Successful && rebuilt,
                    $"{dimension.FullName} {value} to {dimension.SystemValue}, rebuilt {rebuilt}");
            }
        }
        return (false, "no driving dimension");
    }

    private static async Task HandEdit(Probe p, string request)
    {
        string done = Path.ChangeExtension(request, ".done");
        if (File.Exists(done))
            return;
        // A request is a title (a custom property edit) or {"title": ..., "kind": "geometry"} (a dimension change and rebuild).
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(request));
        var (title, geometry) = json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
            ? (json.RootElement.GetProperty("title").GetString()!, json.RootElement.TryGetProperty("kind", out var kind) && kind.GetString() == "geometry")
            : (json.RootElement.GetString()!, false);
        var answer = await p.Run("s4b.handEdit", app =>
        {
            // GetOpenDocumentByName does not find an untitled document by its title: match the open documents' titles instead.
            var model = ((object[]?)app.GetDocuments() ?? []).OfType<ModelDoc2>()
                .FirstOrDefault(open => string.Equals(open.GetTitle(), title, StringComparison.OrdinalIgnoreCase));
            if (model is null)
                return new { title, kind = geometry ? "geometry" : "property", edited = false, dirty = false, stampBefore = 0, stampAfter = 0,
                    detail = (string?)"no open document has that title" };
            var before = model.GetUpdateStamp();
            bool edited;
            string detail;
            if (geometry)
                (edited, detail) = ChangeFirstDimension(model);
            else
            {
                var added = model.Extension.get_CustomPropertyManager("").Add3("HandEdit", (int)swCustomInfoType_e.swCustomInfoText, "by hand",
                    (int)swCustomPropertyAddOption_e.swCustomPropertyReplaceValue);
                (edited, detail) = (added == 0 || added == 1, "custom property HandEdit");
            }
            return new { title, kind = geometry ? "geometry" : "property", edited, dirty = model.GetSaveFlag(), stampBefore = before,
                stampAfter = model.GetUpdateStamp(), detail = (string?)detail };
        });
        File.WriteAllText(done, System.Text.Json.JsonSerializer.Serialize(answer));
        p.Log.Event("s4b.handEdit", answer);
    }
}
