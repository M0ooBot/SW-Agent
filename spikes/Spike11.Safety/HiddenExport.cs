using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;

namespace SwAgent.Spikes.Spike11;

/// <summary>
/// S0c: <c>IModelDocExtension.SaveAs3</c> with <c>swSaveAsOptions_Copy</c> to STEP on a part that is loaded but
/// hidden (a component of a visible open assembly), while a different document is active. Does the STEP hold the
/// target's body or the active document's? Then the same with the hidden part dirty: are unsaved edits included?
/// Bodies are told apart by solid count and size: target 10 x 20 x 30 mm (one solid), the active part two
/// cylinders 60 x 10 x 70 mm (two solids), the assembly a 10 x 20 x 30 box plus an 80 mm disc.
/// </summary>
public static class HiddenExport
{
    public static async Task Run(Probe p)
    {
        string dir = Path.Combine(p.Folder, "s0c");
        string outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);
        string target = Path.Combine(dir, "target.SLDPRT");
        string partner = Path.Combine(dir, "partner.SLDPRT");
        string holder = Path.Combine(dir, "holder.SLDASM");
        string other = Path.Combine(dir, "other.SLDPRT");

        await p.Run("s0c.build", app =>
        {
            p.BoxPart(app, target, 10, 20, 30);
            p.CylinderPart(app, partner, 40, 5);
            var o = p.NewPart(app);
            Probe.Extrude(o, Probe.Plane(o, 0), sm =>
            {
                Probe.Circle(sm, 0, 0, 5);
                Probe.Circle(sm, 50, 0, 5);
            }, 70 * Probe.Mm);
            o.EditRebuild3();
            Probe.SaveAs(o, other);
            var a = p.NewAssembly(app);
            var asm = (AssemblyDoc)a;
            Probe.Add(asm, target, 0, 0, 0);
            Probe.Add(asm, partner, 100, 0, 0);
            a.EditRebuild3();
            Probe.SaveAs(a, holder);
            Probe.CloseAllOwn(app, p.Log);
        });

        await p.Run("s0c.open", app =>
        {
            Probe.Open(app, holder);
            Probe.Open(app, other);
            p.Log.Event("s0c.opened", new { active = Probe.ActiveTitle(app), docs = Probe.Docs(app) });
        });

        int n = 0;
        async Task Case(string name, string activate, string format, Action<ISldWorks>? before = null, bool legacyCall = false)
        {
            n++;
            string output = Path.Combine(outDir, $"{n:00}-{name}.{format}");
            int dialogs = p.Watch.Count;
            var result = await p.Run($"s0c.{name}", app =>
            {
                before?.Invoke(app);
                var t = app.GetOpenDocumentByName(target) as ModelDoc2 ?? throw new InvalidOperationException("Target not loaded.");
                var source = activate == "self" ? (app.GetOpenDocumentByName(other) as ModelDoc2)! : t;
                var toActivate = activate switch
                {
                    "other" or "self" => app.GetOpenDocumentByName(other) as ModelDoc2,
                    "assembly" => app.GetOpenDocumentByName(holder) as ModelDoc2,
                    _ => throw new ArgumentException(activate),
                };
                Probe.Activate(app, toActivate!);
                var docsBefore = Probe.Docs(app);
                string? activeBefore = Probe.ActiveTitle(app);
                int errors = 0, warnings = 0;
                bool ok;
                int legacy = 0;
                string? error = null;
                try
                {
                    if (legacyCall)
                    {
                        legacy = source.SaveAs3(output, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                            (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy));
                        ok = legacy == 0;
                    }
                    else
                    {
                        ok = source.Extension.SaveAs3(output, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                            (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy),
                            null, null, ref errors, ref warnings);
                    }
                }
                catch (Exception ex)
                {
                    ok = false;
                    error = Probe.Describe(ex);
                }
                var docsAfter = Probe.Docs(app);
                return new
                {
                    name,
                    call = legacyCall ? "IModelDoc2.SaveAs3" : "IModelDocExtension.SaveAs3",
                    source = source.GetTitle(),
                    sourceVisible = source.Visible,
                    sourceDirty = source.GetSaveFlag(),
                    activeBefore,
                    activeAfter = Probe.ActiveTitle(app),
                    ok, errors, warnings, legacy, error,
                    docsUnchanged = docsBefore.SequenceEqual(docsAfter),
                    docsBefore, docsAfter,
                };
            });
            var files = Directory.GetFiles(outDir, $"{n:00}-*").Select(f => new { file = Path.GetFileName(f), bytes = new FileInfo(f).Length }).ToList();
            object? content = null;
            if (File.Exists(output))
                content = format == "STEP" ? Probe.ReadStep(output) : Stl.Read(output);
            p.Log.Event("s0c.case", new { result, output, exists = File.Exists(output), files, content, dialogs = p.Watch.Since(dialogs) });
        }

        await Case("hidden-clean-other-active", "other", "STEP");
        await Case("hidden-clean-assembly-active", "assembly", "STEP");
        await Case("hidden-clean-other-active-legacy-call", "other", "STEP", legacyCall: true);
        await Case("control-active-other", "self", "STEP");
        await Case("hidden-clean-other-active-stl", "other", "STL");
        await Case("hidden-dirty-other-active", "other", "STEP", before: app =>
        {
            var t = (ModelDoc2)app.GetOpenDocumentByName(target);
            var dimension = t.Parameter("D1@Boss-Extrude1") as Dimension ?? throw new InvalidOperationException("No D1@Boss-Extrude1.");
            int set = dimension.SetSystemValue3(0.050, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
            bool rebuilt = t.EditRebuild3();
            p.Log.Event("s0c.dirtied", new { set, rebuilt, dirty = t.GetSaveFlag(), visible = t.Visible, active = Probe.ActiveTitle(app),
                holderDirty = ((ModelDoc2)app.GetOpenDocumentByName(holder)).GetSaveFlag() });
        });
        await Case("hidden-dirty-assembly-active", "assembly", "STEP");
        await p.Run("s0c.close", app => Probe.CloseAllOwn(app, p.Log));
    }
}

/// <summary>A binary STL's triangle count and box (millimetres as written).</summary>
public static class Stl
{
    public sealed record StlSummary(long Bytes, uint Triangles, bool LengthMatches, double[]? Size);

    public static StlSummary Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 84) return new(bytes.Length, 0, false, null);
        uint count = BitConverter.ToUInt32(bytes, 80);
        bool matches = bytes.Length == 84 + 50L * count;
        if (!matches) return new(bytes.Length, count, false, null);
        double[] box = [double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue];
        for (int t = 0; t < count; t++)
        {
            int at = 84 + t * 50 + 12;
            for (int v = 0; v < 3; v++)
                for (int i = 0; i < 3; i++)
                {
                    double value = BitConverter.ToSingle(bytes, at + v * 12 + i * 4);
                    box[i] = Math.Min(box[i], value);
                    box[i + 3] = Math.Max(box[i + 3], value);
                }
        }
        return new(bytes.Length, count, true, [Math.Round(box[3] - box[0], 3), Math.Round(box[4] - box[1], 3), Math.Round(box[5] - box[2], 3)]);
    }
}
