using System.Diagnostics;
using System.Globalization;
using SolidWorks.Interop.sldworks;
using SwAgent.Spikes;

// SolidWorks 2024 faulted in sldasmu.dll shortly after an assembly with a distance mate and a drawing of it were closed.
// This repeats those calls, out of process and without SW-Agent, against a SolidWorks that run.py started (--pid), and says
// after each cycle whether that process is still there. It writes only into --work.
//
// Exit codes: 0 every cycle survived, 10 SolidWorks is gone, 1 anything else.

var options = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i++)
{
    var name = args[i].TrimStart('-');
    options[name] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
}
int Number(string name, int otherwise) => options.TryGetValue(name, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : otherwise;
bool Flag(string name) => options.ContainsKey(name);

var pid = Number("pid", 0);
var cycles = Number("cycles", 1);
var settle = Number("settle-ms", 4000);
var pause = Number("pause-ms", 0);
var work = options["work"];
Directory.CreateDirectory(work);

using var log = new JsonLog("spike14").To(Console.Out);
using var sta = new Sta("spike14-sta", log, TimeSpan.FromSeconds(30));
using var process = Process.GetProcessById(pid);
var clock = Stopwatch.StartNew();
void Step(string step) => log.Event("step", new { step, ms = clock.ElapsedMilliseconds });

ISldWorks? app = null;
while (app is null)
{
    if (process.HasExited) return 10;
    if (clock.Elapsed > TimeSpan.FromMinutes(30)) throw new TimeoutException("SolidWorks did not become ready.");
    await Task.Delay(1000);
    app = await sta.Run(() => RunningObjectTable.TryGet(pid) is ISldWorks found && found.StartupProcessCompleted ? found : null);
}
log.Event("attached", new { pid, revision = await sta.Run(() => app.RevisionNumber()) });

int errors = 0, warnings = 0;
string In(string leaf) => Path.Combine(work, leaf);
ModelDoc2 New(int preference, int paper = 0, double width = 0, double height = 0) =>
    (ModelDoc2)app.NewDocument(app.GetUserPreferenceStringValue(preference), paper, width, height)
    ?? throw new InvalidOperationException($"No template (preference {preference}).");
void SaveAs(ModelDoc2 model, string path)
{
    if (!model.Extension.SaveAs3(path, 0, 1, null, null, ref errors, ref warnings))
        throw new InvalidOperationException($"{path} was not saved ({errors}).");
}

var done = 0;
try
{
    if (Flag("event-sink"))
        await sta.Run(() => ((DSldWorksEvents_Event)app).FileOpenPostNotify += path =>
        {
            log.Event("opened", new { file = Path.GetFileName(path) });
            return 0;
        });
    var parts = new[] { In("p2.SLDPRT"), In("p3.SLDPRT") };
    await sta.Run(() =>
    {
        for (var index = 0; index < parts.Length; index++)
        {
            var part = New(8);
            part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
            part.SketchManager.InsertSketch(true);
            part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.021 + 0.0005 * index, 0.02, 0);
            _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
                false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
            part.ClearSelection2(true);
            _ = part.Extension.get_CustomPropertyManager("").Add3("seed", 30, "1", 1);
            SaveAs(part, parts[index]);
            app.CloseDoc(part.GetTitle());
        }
    });
    Step("parts");

    for (var cycle = 1; cycle <= cycles; cycle++)
    {
        var assemblyPath = In($"mated{cycle}.SLDASM");
        ModelDoc2? mated = null, sheet = null;
        if (Flag("command-in-progress")) await sta.Run(() => app.CommandInProgress = true);
        await sta.Run(() =>
        {
            mated = New(9);
            var title = mated.GetTitle();
            app.DocumentVisible(false, 1);
            try
            {
                foreach (var path in parts)
                    _ = app.OpenDoc6(path, 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"{path} did not open.");
            }
            finally { app.DocumentVisible(true, 1); }
            app.ActivateDoc3(title, false, 0, ref errors);
            var holder = (AssemblyDoc)mated;
            _ = holder.AddComponent5(parts[0], 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
            var second = (Component2)(holder.AddComponent5(parts[1], 0, "", false, "", 0, 0, 0.1) ?? throw new InvalidOperationException("No component."));
            mated.ClearSelection2(true);
            if (!Flag("no-mate"))
            {
                var picked = mated.Extension.SelectByID2("Front Plane@" + second.Name2 + "@" + Path.GetFileNameWithoutExtension(title), "PLANE", 0, 0, 0, false, 1, null, 0)
                    && mated.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, true, 1, null, 0);
                if (!picked || holder.AddMate5(5, 0, false, 0.05, 0.05, 0.05, 0, 0, 0, 0, 0, false, false, 0, out _) is null)
                    throw new InvalidOperationException("No distance mate.");
                mated.ClearSelection2(true);
            }
            mated.ForceRebuild3(false);
            SaveAs(mated, assemblyPath);
        });
        Step("assembly");
        if (!Flag("no-drawing"))
        {
            await sta.Run(() =>
            {
                sheet = New(10, 12, 0.297, 0.21);
                _ = ((DrawingDoc)sheet).CreateDrawViewFromModelView3(assemblyPath, "*Right", 0.12, 0.1, 0) ?? throw new InvalidOperationException("No view.");
                if (!Flag("no-dims")) _ = ((DrawingDoc)sheet).InsertModelAnnotations3(0, 32776, true, false, true, true);
                SaveAs(sheet, In($"mated{cycle}.SLDDRW"));
                if (!Flag("assembly-first")) app.CloseDoc(sheet.GetTitle());
            });
            Step("drawing");
        }
        if (Flag("minimize"))
            await sta.Run(() =>
            {
                app.ActivateDoc3(mated!.GetTitle(), false, 0, ref errors);
                ((ModelView)mated.ActiveView).FrameState = 1; // swWindowMinimized
            });
        if (Flag("other-active"))
            await sta.Run(() => { _ = New(8); });
        if (pause > 0) await Task.Delay(pause);
        await sta.Run(() => app.CloseDoc(mated!.GetTitle()));
        Step("assembly closed");
        if (Flag("assembly-first") && !Flag("no-drawing"))
            await sta.Run(() => app.CloseDoc(sheet!.GetTitle()));
        if (Flag("command-in-progress")) await sta.Run(() => app.CommandInProgress = false);

        if (process.WaitForExit(settle)) break;
        // A call after the wait: a SolidWorks that holds its process open on a crash does not answer it.
        var left = await sta.Run(() => { app.CloseAllDocuments(true); return app.GetDocumentCount(); });
        if (process.HasExited) break;
        done = cycle;
        log.Event("cycle.survived", new { cycle, left, ms = clock.ElapsedMilliseconds });
    }
}
catch (Exception error)
{
    log.Event("failed", new { error = error.Message, type = error.GetType().Name });
    process.WaitForExit(10_000);
    if (!process.HasExited)
    {
        log.Event("result", new { done, cycles, gone = false });
        return 1;
    }
}
log.Event("result", new { done, cycles, gone = process.HasExited });
return process.HasExited ? 10 : 0;
