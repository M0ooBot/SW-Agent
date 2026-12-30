using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.ComTypes;
using SolidWorks.Interop.sldworks;
using SwAgent.Spikes;

// SolidWorks 2024 faulted in sldasmu.dll shortly after an assembly with a distance mate and a drawing of it were closed.
// This repeats those calls, out of process and without SW-Agent, against a SolidWorks that run.py started (--pid), and says
// after each cycle whether that process is still there. It writes only into --work.
//
// Exit codes: 0 every cycle survived, 10 SolidWorks is gone, 1 anything else.

var options = new Dictionary<string, string>(StringComparer.Ordinal);
var known = new HashSet<string>(StringComparer.Ordinal)
{
    "pid", "work", "cycles", "settle-ms", "pause-ms", "command-in-progress", "no-mate", "no-drawing", "no-dims", "assembly-first",
    "minimize", "other-active", "event-sink", "raw-reply", "unadvise", "reopen", "hold-sink", "build-open", "close-open", "unadvise-cookie", "keep-others",
    "raw-docs", "count-sinks", "churn", "reads",
};
for (var i = 0; i < args.Length; i++)
{
    var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : "";
    if (!known.Contains(name))
    {
        Console.Error.WriteLine($"Unknown option: {args[i]}");
        return 2;
    }
    options[name] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
}
int Number(string name, int otherwise) => options.TryGetValue(name, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : otherwise;
bool Flag(string name) => options.ContainsKey(name);

var pid = Number("pid", 0);
// Every mode below closes documents or changes what is subscribed, so only a SolidWorks a run started may be driven.
if (!DisposableSolidWorks.IsMarked(pid))
{
    Console.Error.WriteLine($"PID {pid} is not a SolidWorks a run started: nothing is done.");
    return 2;
}
var cycles = Number("cycles", 1);
var settle = Number("settle-ms", 4000);
var pause = Number("pause-ms", 0);
var work = options["work"];
// --event-sink raw [--raw-reply ok|member-not-found]: our own IDispatch on the application's connection point, logging every
// call. --event-sink [fileopen|active|destroy|document]: one out-of-process subscriber, as SW-Agent has in a write. "active" and
// "destroy" are other application events (the second does not fire while SolidWorks runs); "document" subscribes the parts,
// the assembly and the drawing and nothing of the application. --unadvise after-opens|before-close: the application sink is
// added at the start of each cycle and removed after the two parts are opened, or before the drawing is closed.
// --reopen: build once without a sink, then each cycle only opens the saved assembly and drawing and closes them.
var sink = options.GetValueOrDefault("event-sink") is "true" ? "fileopen" : options.GetValueOrDefault("event-sink");
var unadvise = options.GetValueOrDefault("unadvise");
var reopen = Flag("reopen");
var reply = options.GetValueOrDefault("raw-reply") ?? "ok";
if (reply is not ("ok" or "member-not-found") || sink is not (null or "fileopen" or "active" or "destroy" or "document" or "docraw" or "raw") || unadvise is not (null or "after-opens" or "before-close"))
{
    Console.Error.WriteLine($"Unknown event sink '{sink}' or unadvise point '{unadvise}'.");
    return 2;
}
Directory.CreateDirectory(work);

using var log = new JsonLog("spike14").To(Console.Out);
using var sta = new Sta("spike14-sta", log, TimeSpan.FromSeconds(30));
using var process = Process.GetProcessById(pid);
var clock = Stopwatch.StartNew();
log.Event("sequence", new
{
    build = "minimal: two parts; assembly of them" + (Flag("no-mate") ? "" : " with a distance mate")
        + (Flag("no-drawing") ? "" : "; its drawing" + (Flag("no-dims") ? "" : " with model annotations") + (Flag("assembly-first") ? ", closed after the assembly" : ", closed first"))
        + "; assembly closed",
    cycle = reopen ? "open the saved assembly and drawing, close both (built once before)" : "build",
    cycles, sink = sink ?? "none", rawReply = sink == "raw" ? reply : null, unadvise = unadvise ?? "no", settle, pause,
    minimize = Flag("minimize"), otherActive = Flag("other-active"), commandInProgress = Flag("command-in-progress"),
});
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

// How many sinks SolidWorks says are advised on the application, whoever advised them; -1 if it will not say. Logged before
// each close, so that a run shows what was subscribed while the documents closed.
int ApplicationSinks()
{
    try
    {
        var iid = typeof(DSldWorksEvents).GUID;
        ((IConnectionPointContainer)app).FindConnectionPoint(ref iid, out var connection);
        connection!.EnumConnections(out var connections);
        var one = new CONNECTDATA[1];
        var count = 0;
        while (connections.Next(1, one, 0) == 0)
        {
            count++;
            System.Runtime.InteropServices.Marshal.ReleaseComObject(one[0].pUnk);
        }
        return count;
    }
    catch (Exception error) when (error is System.Runtime.InteropServices.COMException or NotImplementedException or InvalidCastException)
    {
        return -1;
    }
}

if (Flag("count-sinks"))
{
    log.Event("sinks", new { application = await sta.Run(ApplicationSinks) });
    return 0;
}

var done = 0;
try
{
    var events = 0;
    DSldWorksEvents_FileOpenPostNotifyEventHandler opened = path => { Interlocked.Increment(ref events); return 0; };
    DSldWorksEvents_ActiveDocChangeNotifyEventHandler activated = () => { Interlocked.Increment(ref events); return 0; };
    DSldWorksEvents_DestroyNotifyEventHandler destroyed = () => { Interlocked.Increment(ref events); return 0; };
    var advised = false;
    var raw = new SwAgent.Spikes.Spike14.RawSink(reply == "ok" ? 0 : SwAgent.Spikes.Spike14.RawSink.MemberNotFound, (dispId, name) =>
    {
        Interlocked.Increment(ref events);
        log.Event("invoke", new { dispId, name, ms = clock.ElapsedMilliseconds });
    });
    IConnectionPoint? point = null;
    var cookie = 0;
    // On the STA only.
    void Advise(bool on)
    {
        if (on == advised || sink is null or "document" or "docraw") return;
        var source = (DSldWorksEvents_Event)app;
        if (sink == "raw")
        {
            if (on)
            {
                var iid = typeof(DSldWorksEvents).GUID;
                ((IConnectionPointContainer)app).FindConnectionPoint(ref iid, out point);
                point!.Advise(raw, out cookie);
            }
            else point!.Unadvise(cookie);
        }
        else if (sink == "fileopen") { if (on) source.FileOpenPostNotify += opened; else source.FileOpenPostNotify -= opened; }
        else if (sink == "active") { if (on) source.ActiveDocChangeNotify += activated; else source.ActiveDocChangeNotify -= activated; }
        else { if (on) source.DestroyNotify += destroyed; else source.DestroyNotify -= destroyed; }
        advised = on;
        log.Event(on ? "sink.advised" : "sink.removed", new { sink, events });
    }
    var watched = new List<object>();
    void Watch(object model)
    {
        if (sink != "document") return;
        if (model is IPartDoc) ((DPartDocEvents_Event)model).DestroyNotify2 += _ => { Interlocked.Increment(ref events); return 0; };
        else if (model is IAssemblyDoc) ((DAssemblyDocEvents_Event)model).DestroyNotify2 += _ => { Interlocked.Increment(ref events); return 0; };
        else ((DDrawingDocEvents_Event)model).DestroyNotify2 += _ => { Interlocked.Increment(ref events); return 0; };
        watched.Add(model);
        log.Event("sink.advised", new { sink, watched = watched.Count });
    }
    // --hold-sink: advise and then only wait, for the caller to kill this process (a sink whose owner died).
    // --hold-sink --event-sink document: on every document open now.
    if (Flag("hold-sink"))
    {
        await sta.Run(() => Advise(true));
        if (sink == "document")
            await sta.Run(() =>
            {
                foreach (var model in (object[])app.GetDocuments()) Watch(model);
            });
        // --event-sink docraw: our own sink, answering nothing, on the event interface of every open document of the kinds
        // --raw-docs names (part,asm,drw; all without it): what a read job leaves advised, as SolidWorks sees it.
        var churn = Number("churn", 0);
        var given_ = new List<(IConnectionPoint Point, int Cookie)>();
        void AdviseDocuments()
        {
            var kinds = (options.GetValueOrDefault("raw-docs") ?? "part,asm,drw").Split(',');
            foreach (var model in (object[])(app.GetDocuments() ?? Array.Empty<object>()))
            {
                var (kind, type) = model is IPartDoc ? ("part", typeof(DPartDocEvents)) :
                    model is IAssemblyDoc ? ("asm", typeof(DAssemblyDocEvents)) : ("drw", typeof(DDrawingDocEvents));
                if (!kinds.Contains(kind)) continue;
                var iid = type.GUID;
                ((IConnectionPointContainer)model).FindConnectionPoint(ref iid, out var connection);
                connection!.Advise(new SwAgent.Spikes.Spike14.RawSink(0, (_, _) => Interlocked.Increment(ref events), type), out var issued);
                watched.Add(model);
                given_.Add((connection, issued));
                log.Event("sink.advised", new { sink, kind, cookie = issued });
            }
        }
        // As a read job does: advise on what is open, wait while it "runs", take the sinks off again, also from documents
        // that were closed meanwhile; again and again until this process is ended.
        // --reads same|other: during the wait, keep reading documents as a job does (path, stamp, save flag, configuration,
        // the feature tree, properties): every open one, or only a part of its own that the closer leaves open.
        var reading = options.GetValueOrDefault("reads");
        ModelDoc2? bystander = null;
        if (reading == "other")
            await sta.Run(() =>
            {
                bystander = New(8);
                bystander.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
                bystander.SketchManager.InsertSketch(true);
                bystander.SketchManager.CreateCornerRectangle(0, 0, 0, 0.02, 0.02, 0);
                _ = bystander.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false,
                    false, false, true, true, true, 0, 0, false);
            });
        var read = 0;
        void ReadDocument(ModelDoc2 model)
        {
            _ = (model.GetPathName(), model.GetTitle(), model.GetType(), model.GetUpdateStamp(), model.GetSaveFlag(), model.Visible);
            _ = model.ConfigurationManager.ActiveConfiguration?.Name;
            for (var feature = (Feature?)model.FirstFeature(); feature is not null; feature = (Feature?)feature.GetNextFeature())
                _ = (feature.Name, feature.GetTypeName2(), feature.IsSuppressed());
            _ = model.Extension.GetWhatsWrongCount();
            _ = model.Extension.get_CustomPropertyManager("").GetNames();
            read++;
        }
        async Task Meanwhile(int milliseconds)
        {
            if (reading is null) { await Task.Delay(milliseconds); return; }
            var until = clock.ElapsedMilliseconds + milliseconds;
            while (clock.ElapsedMilliseconds < until && !process.HasExited)
                try
                {
                    await sta.Run(() =>
                    {
                        if (reading == "other") ReadDocument(bystander!);
                        else
                            foreach (var model in (object[])(app.GetDocuments() ?? Array.Empty<object>()))
                                ReadDocument((ModelDoc2)model);
                    });
                }
                catch (System.Runtime.InteropServices.COMException) { } // a document that was being closed
        }
        if (sink == "docraw" && churn > 0)
        {
            log.Event("held", new { own = System.Environment.ProcessId, sink, cookie });
            while (!process.HasExited)
            {
                try
                {
                    await sta.Run(AdviseDocuments);
                    await Meanwhile(churn);
                    await sta.Run(() =>
                    {
                        var (removed, failed) = (0, 0);
                        for (var index = given_.Count - 1; index >= 0; index--)
                        {
                            try { given_[index].Point.Unadvise(given_[index].Cookie); removed++; }
                            catch (System.Runtime.InteropServices.COMException) { failed++; }
                            System.Runtime.InteropServices.Marshal.ReleaseComObject(given_[index].Point);
                        }
                        given_.Clear();
                        watched.Clear();
                        log.Event("sink.churned", new { removed, failed, read });
                    });
                }
                catch (System.Runtime.InteropServices.COMException error)
                {
                    log.Event("churn.failed", new { error = error.Message });
                }
                await Task.Delay(500);
            }
            return 0;
        }
        if (sink == "docraw")
            await sta.Run(AdviseDocuments);
        log.Event("held", new { own = System.Environment.ProcessId, sink, cookie });
        await Task.Delay(Timeout.Infinite);
    }
    if (!reopen && unadvise is null) await sta.Run(() => Advise(true));
    // --unadvise-cookie N: remove the application sink another process added under that cookie, then advise and remove one of
    // its own twice, to see which cookies SolidWorks hands out.
    if (Flag("unadvise-cookie"))
    {
        await sta.Run(() =>
        {
            var iid = typeof(DSldWorksEvents).GUID;
            ((IConnectionPointContainer)app).FindConnectionPoint(ref iid, out var connection);
            var removed = "removed";
            try { connection!.Unadvise(Number("unadvise-cookie", 0)); }
            catch (System.Runtime.InteropServices.COMException error) { removed = error.Message; }
            var own = new SwAgent.Spikes.Spike14.RawSink(0, (_, _) => { });
            var issued = new List<int>();
            for (var turn = 0; turn < 2; turn++)
            {
                connection!.Advise(own, out var given);
                issued.Add(given);
                connection.Unadvise(given);
            }
            log.Event("unadvised", new { cookie = Number("unadvise-cookie", 0), removed, issued });
        });
        return 0;
    }
    // --close-open: close the drawing and then the assembly that another run built and left open (--build-open). It fails
    // unless exactly one of each was there to close, and nothing more is closed then.
    if (Flag("close-open"))
    {
        var (drawings, assemblies) = await sta.Run(() =>
        {
            var open = ((object[])app.GetDocuments()).Cast<ModelDoc2>().ToArray();
            int Count(int type) => open.Count(item => item.GetType() == type);
            var found = (Count(3), Count(2));
            if (found == (1, 1))
                // Drawings (type 3), then assemblies (type 2).
                foreach (var model in open.Where(item => item.GetType() is 2 or 3).OrderByDescending(item => item.GetType()))
                    app.CloseDoc(model.GetTitle());
            return found;
        });
        log.Event("closing", new { application = await sta.Run(ApplicationSinks), drawings, assemblies, closed = drawings == 1 && assemblies == 1 });
        if ((drawings, assemblies) != (1, 1))
            return 1;
        Step("closed");
        if (!process.WaitForExit(settle))
        {
            _ = await sta.Run(() => { if (!Flag("keep-others")) app.CloseAllDocuments(true); return app.GetDocumentCount(); });
            if (!process.HasExited) log.Event("cycle.survived", new { cycle = 1 });
        }
        log.Event("result", new { gone = process.HasExited });
        return process.HasExited ? 10 : 0;
    }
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

    for (var cycle = reopen ? 0 : 1; cycle <= cycles; cycle++)
    {
        if (reopen && cycle > 0)
        {
            await sta.Run(() =>
            {
                Advise(true);
                var assembly = app.OpenDoc6(In("mated0.SLDASM"), 2, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("The assembly did not open.");
                var drawing = app.OpenDoc6(In("mated0.SLDDRW"), 3, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("The drawing did not open.");
                Watch(assembly);
                Watch(drawing);
                if (unadvise is not null) Advise(false);
                log.Event("sinks", new { application = ApplicationSinks(), cycle });
                app.CloseDoc(drawing.GetTitle());
                app.CloseDoc(assembly.GetTitle());
            });
            Step("reopened and closed");
            if (process.WaitForExit(settle)) break;
            _ = await sta.Run(() => app.GetDocumentCount());
            if (process.HasExited) break;
            done = cycle;
            log.Event("cycle.survived", new { cycle, events, ms = clock.ElapsedMilliseconds });
            continue;
        }
        if (!reopen && unadvise is not null) await sta.Run(() => Advise(true));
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
                    Watch(app.OpenDoc6(path, 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"{path} did not open."));
            }
            finally { app.DocumentVisible(true, 1); }
            if (unadvise == "after-opens") Advise(false);
            Watch(mated);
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
                Watch(sheet);
                if (unadvise == "before-close") Advise(false);
                if (!Flag("assembly-first") && !Flag("build-open")) app.CloseDoc(sheet.GetTitle());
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
        if (Flag("build-open"))
        {
            // Left selected, what the drawing's annotations pick makes a verified read refuse its window.
            await sta.Run(() => { sheet?.ClearSelection2(true); mated!.ClearSelection2(true); });
            log.Event("result", new { built = true, gone = process.HasExited });
            return process.HasExited ? 10 : 0;
        }
        log.Event("sinks", new { application = await sta.Run(ApplicationSinks), cycle });
        await sta.Run(() => app.CloseDoc(mated!.GetTitle()));
        Step("assembly closed");
        if (Flag("assembly-first") && !Flag("no-drawing"))
            await sta.Run(() => app.CloseDoc(sheet!.GetTitle()));
        if (Flag("command-in-progress")) await sta.Run(() => app.CommandInProgress = false);

        if (process.WaitForExit(settle)) break;
        // A call after the wait: a SolidWorks that holds its process open on a crash does not answer it.
        var left = await sta.Run(() => { if (!Flag("keep-others")) app.CloseAllDocuments(true); return app.GetDocumentCount(); });
        if (process.HasExited) break;
        done = cycle;
        if (cycle > 0) log.Event("cycle.survived", new { cycle, left, events, ms = clock.ElapsedMilliseconds });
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
