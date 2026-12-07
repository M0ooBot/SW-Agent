using System.Diagnostics;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike11;

/// <summary>
/// SPEC/11 S4a acceptance fixtures, built and held open in the spike's own SolidWorks for a test-instance bridge to attach to:
/// <list type="bullet">
/// <item><c>s4a-export</c> (#43): eight parts in an open assembly (twelve components): two plain, four with equations, one
/// derived from another part (an external reference), one with two solids, and one of the plain ones dirty; plus a closed part
/// with equations outside the assembly.</item>
/// <item><c>s4a-reparse</c> (§6.7): a part and a bystander opened through a directory junction, plus a closed part with
/// equations and a plain closed part.</item>
/// </list>
/// The spike holds the session until the release file in the run folder appears, then closes its own documents.
/// </summary>
public static class S4aFixtures
{
    public static async Task Export(Probe p, int holdMinutes)
    {
        string dir = Path.Combine(p.Folder, "s4a");
        Directory.CreateDirectory(dir);
        string Part(string name) => Path.Combine(dir, name + ".SLDPRT");
        string[] equationParts = [Part("gear-a"), Part("gear-b"), Part("gear-c"), Part("gear-d")];
        string block = Part("block"), pin = Part("pin"), derived = Part("derived"), twin = Part("twin");
        string closedEquations = Part("closed-gear");
        string holder = Path.Combine(dir, "holder.SLDASM");

        await p.Run("s4a.build", app =>
        {
            p.BoxPart(app, block, 10, 20, 30);
            p.CylinderPart(app, pin, 5, 40);
            double size = 20;
            foreach (var path in equationParts.Append(closedEquations))
            {
                var doc = p.NewPart(app);
                Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Circle(sm, 0, 0, size / 2), 10 * Probe.Mm);
                doc.EditRebuild3();
                AddEquation(doc, size / 2, p.Log);
                Probe.SaveAs(doc, path);
                size += 5;
            }
            var d = p.NewPart(app);
            var inserted = ((PartDoc)d).InsertPart3(block, (int)swInsertPartOptions_e.swInsertPartImportSolids, "");
            Probe.Require(inserted is not null, "insert the base part");
            d.EditRebuild3();
            Probe.SaveAs(d, derived);
            var t = p.NewPart(app);
            Probe.Extrude(t, Probe.Plane(t, 0), sm =>
            {
                Probe.Circle(sm, 0, 0, 5);
                Probe.Circle(sm, 50, 0, 5);
            }, 70 * Probe.Mm);
            t.EditRebuild3();
            Probe.SaveAs(t, twin);

            // AddComponent5 needs each part loaded: they are still open from their saves.
            var a = p.NewAssembly(app);
            var asm = (AssemblyDoc)a;
            double x = 0;
            string[] components = [block, pin, .. equationParts, derived, twin, block, pin, equationParts[0], equationParts[1]];
            foreach (var path in components)
            {
                Probe.Add(asm, path, x, 0, 0);
                x += 120;
            }
            a.EditRebuild3();
            Probe.SaveAs(a, holder);
            Probe.CloseAllOwn(app, p.Log);
        }, minutes: 10);

        var opened = await p.Run("s4a.open", app =>
        {
            Probe.Open(app, holder);
            // One loaded part with unsaved changes: its STEP includes them and the result says so.
            var loaded = (ModelDoc2)app.GetOpenDocumentByName(pin);
            var dimension = loaded.Parameter("D1@Boss-Extrude1") as Dimension ?? throw new InvalidOperationException("No D1@Boss-Extrude1 on pin.");
            dimension.SetSystemValue3(0.045, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
            loaded.EditRebuild3();
            return new { active = Probe.ActiveTitle(app), docs = Probe.Docs(app) };
        });
        string[] parts = [block, pin, .. equationParts, derived, twin];
        await Hold(p, "s4a", holdMinutes, new { holder, block, pin, derived, twin, equationParts, closedEquations, parts, opened });
    }

    public static async Task Reparse(Probe p, int holdMinutes)
    {
        string root = Path.Combine(p.Folder, "s4a-reparse");
        string real = Path.Combine(root, "real");
        string link = Path.Combine(root, "linked");
        Directory.CreateDirectory(real);
        // A closed part with equations, for the Guarded STEP scope preflight in a session without an assembly open.
        string closedEquations = Path.Combine(root, "closed", "closed-gear.SLDPRT");
        // A plain closed part for the legacy closed STEP route (#5), in a folder of its own.
        string closedPlain = Path.Combine(root, "legacy", "plain.SLDPRT");
        await p.Run("s4a.reparse.build", app =>
        {
            p.BoxPart(app, Path.Combine(real, "jpart.SLDPRT"), 12, 24, 36);
            p.CylinderPart(app, Path.Combine(real, "jbystander.SLDPRT"), 8, 30);
            var gear = p.NewPart(app);
            Probe.Extrude(gear, Probe.Plane(gear, 0), sm => Probe.Circle(sm, 0, 0, 10), 10 * Probe.Mm);
            gear.EditRebuild3();
            AddEquation(gear, 12, p.Log);
            Probe.SaveAs(gear, closedEquations);
            p.BoxPart(app, closedPlain, 15, 15, 15);
            Probe.CloseAllOwn(app, p.Log);
        });
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, real })
            start.ArgumentList.Add(argument);
        using (var junction = Process.Start(start)!)
        {
            junction.WaitForExit();
            Probe.Require(junction.ExitCode == 0, "create the junction: " + junction.StandardError.ReadToEnd());
        }
        string part = Path.Combine(link, "jpart.SLDPRT");
        string bystander = Path.Combine(link, "jbystander.SLDPRT");
        var opened = await p.Run("s4a.reparse.open", app =>
        {
            Probe.Open(app, bystander);
            var target = Probe.Open(app, part);
            Probe.Activate(app, target);
            return new { active = Probe.ActiveTitle(app), docs = Probe.Docs(app) };
        });
        await Hold(p, "s4a-reparse", holdMinutes, new { part, bystander, link, real, closedEquations, closedPlain, opened });
    }

    /// <summary>
    /// <c>s4a-context</c> (SPEC/11 §6.3 item 3): two closed in-context parts, each made by inserting a 10x20x30 mm base part.
    /// <c>cderived</c>'s base <c>cbase</c> stays closed; <c>dderived</c>'s base <c>dbase</c> is open, visible and dirty, with its
    /// depth changed from 30 to 45 mm. The STEP of each shows which state the export used.
    /// </summary>
    public static async Task Context(Probe p, int holdMinutes)
    {
        string root = Path.Combine(p.Folder, "s4a-context");
        string closedBase = Path.Combine(root, "closed", "cbase.SLDPRT"), closedDerived = Path.Combine(root, "closed", "cderived.SLDPRT");
        string dirtyBase = Path.Combine(root, "dirty", "dbase.SLDPRT"), dirtyDerived = Path.Combine(root, "dirty", "dderived.SLDPRT");
        await p.Run("s4a.context.build", app =>
        {
            foreach (var (basePart, derived) in new[] { (closedBase, closedDerived), (dirtyBase, dirtyDerived) })
            {
                p.BoxPart(app, basePart, 10, 20, 30);
                var d = p.NewPart(app);
                var inserted = ((PartDoc)d).InsertPart3(basePart, (int)swInsertPartOptions_e.swInsertPartImportSolids, "");
                Probe.Require(inserted is not null, "insert the base part");
                d.EditRebuild3();
                Probe.SaveAs(d, derived);
            }
            Probe.CloseAllOwn(app, p.Log);
        });
        var opened = await p.Run("s4a.context.open", app =>
        {
            var basePart = Probe.Open(app, dirtyBase);
            var dimension = basePart.Parameter("D1@Boss-Extrude1") as Dimension ?? throw new InvalidOperationException("No D1@Boss-Extrude1 on dbase.");
            dimension.SetSystemValue3(0.045, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
            basePart.EditRebuild3();
            return new { active = Probe.ActiveTitle(app), docs = Probe.Docs(app), depth = dimension.SystemValue, dirty = basePart.GetSaveFlag() };
        });
        await Hold(p, "s4a-context", holdMinutes, new { closedBase, closedDerived, dirtyBase, dirtyDerived, opened });
    }

    // An equation driving the extrude depth. EquationMgr.Add2 refuses some forms on some revisions, so the forms are tried in turn
    // and the first that adds an equation is kept; the part must end with at least one.
    private static void AddEquation(ModelDoc2 doc, double depthMm, JsonLog log)
    {
        var equations = doc.GetEquationMgr();
        string value = depthMm.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] forms = [$"\"D1@Boss-Extrude1\" = {value}", $"\"D1@Boss-Extrude1\"= {value}mm", $"\"D1@Boss-Extrude1\" = {value}mm"];
        var attempts = new List<object>();
        foreach (var form in forms)
        {
            int added = equations.Add2(-1, form, true);
            if (added < 0)
                added = equations.Add3(-1, form, true, (int)swInConfigurationOpts_e.swAllConfiguration, null);
            attempts.Add(new { form, added, count = equations.GetCount() });
            if (added >= 0 && equations.GetCount() > 0)
                break;
        }
        doc.EditRebuild3();
        log.Event("s4a.equation", new { title = doc.GetTitle(), attempts, count = equations.GetCount() });
        Probe.Require(equations.GetCount() > 0, "add an equation to " + doc.GetTitle());
    }

    /// <summary>
    /// <c>s6-standalone</c> (S6 follow-up, SPEC/11 §6.4 item 7): <c>block</c> and <c>derived</c>, an inserted part of it, each open in its
    /// own window, no assembly; <c>block</c> active and clean.
    /// </summary>
    public static async Task Standalone(Probe p, int holdMinutes)
    {
        string dir = Path.Combine(p.Folder, "s6-standalone");
        Directory.CreateDirectory(dir);
        string block = Path.Combine(dir, "block.SLDPRT"), derived = Path.Combine(dir, "derived.SLDPRT");
        await p.Run("s6.standalone.build", app =>
        {
            p.BoxPart(app, block, 10, 20, 30);
            var d = p.NewPart(app);
            Probe.Require(((PartDoc)d).InsertPart3(block, (int)swInsertPartOptions_e.swInsertPartImportSolids, "") is not null, "insert the base part");
            d.EditRebuild3();
            Probe.SaveAs(d, derived);
            Probe.CloseAllOwn(app, p.Log);
        });
        var opened = await p.Run("s6.standalone.open", app =>
        {
            var target = Probe.Open(app, block);
            Probe.Open(app, derived);
            Probe.Activate(app, target);
            return new { active = Probe.ActiveTitle(app), docs = Probe.Docs(app) };
        });
        await Hold(p, "s6-standalone", holdMinutes, new { block, derived, opened });
    }

    /// <summary>
    /// <c>s6-gaps</c> (S6 follow-up, review finding 9): <c>block</c> open in its own window and loaded by two open assemblies,
    /// <c>holder</c> (with <c>other</c>, <c>derived</c>, an inserted part of <c>block</c>, and <c>shared</c>, opened read-only first) and
    /// <c>holder2</c>; every document clean. <c>shared</c> stands for a part loaded read-only from a shared folder (third review, finding A).
    /// </summary>
    public static async Task Gaps(Probe p, int holdMinutes)
    {
        string dir = Path.Combine(p.Folder, "s6-gaps");
        Directory.CreateDirectory(dir);
        string Part(string name) => Path.Combine(dir, name + ".SLDPRT");
        string block = Part("block"), other = Part("other"), derived = Part("derived"), shared = Part("shared");
        string holder = Path.Combine(dir, "holder.SLDASM"), holder2 = Path.Combine(dir, "holder2.SLDASM");
        await p.Run("s6.gaps.build", app =>
        {
            p.BoxPart(app, block, 10, 20, 30);
            p.CylinderPart(app, other, 5, 40);
            p.CylinderPart(app, shared, 6, 30);
            var d = p.NewPart(app);
            Probe.Require(((PartDoc)d).InsertPart3(block, (int)swInsertPartOptions_e.swInsertPartImportSolids, "") is not null, "insert the base part");
            d.EditRebuild3();
            Probe.SaveAs(d, derived);
            foreach (var (path, parts) in new[] { (holder, new[] { block, other, derived, shared }), (holder2, new[] { block }) })
            {
                var a = p.NewAssembly(app);
                double x = 0;
                foreach (var part in parts)
                {
                    Probe.Add((AssemblyDoc)a, part, x, 0, 0);
                    x += 120;
                }
                a.EditRebuild3();
                Probe.SaveAs(a, path);
            }
            Probe.CloseAllOwn(app, p.Log);
        }, minutes: 10);
        var opened = await p.Run("s6.gaps.open", app =>
        {
            // The part first: opened after an assembly loaded it, OpenDoc6 answers AlreadyOpen and opens no window (spike 3).
            Probe.Open(app, block);
            Probe.Open(app, shared, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
            Probe.Open(app, holder2);
            var target = Probe.Open(app, holder);
            Probe.Activate(app, target);
            return new { active = Probe.ActiveTitle(app), docs = Probe.Docs(app) };
        });
        await Hold(p, "s6-gaps", holdMinutes, new { holder, holder2, block, other, derived, shared, opened });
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
        }, Probe.Indented));
        p.Log.Event($"{name}.ready", new { ready, release, holdMinutes });
        var deadline = DateTime.UtcNow.AddMinutes(holdMinutes);
        using var process = Process.GetProcessById(p.Session.Pid);
        while (!File.Exists(release) && DateTime.UtcNow < deadline)
        {
            p.Cancel.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                // Not started through this Process object, so its exit code is not readable here.
                p.Log.Event($"{name}.solidWorksExited", new { at = JsonLog.Now() });
                return;
            }
            await Task.Delay(2000, p.Cancel);
        }
        p.Log.Event($"{name}.released", new { byFile = File.Exists(release), docs = await p.Run($"{name}.after", app => Probe.Docs(app)) });
    }
}
