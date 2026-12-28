using System.Diagnostics;
using System.Globalization;
using SolidWorks.Interop.sldworks;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike16;

// After one refused save, later saves in that SolidWorks write their file but report a copy and leave the save flag set
// (docs/spikes/16-save-veto-state.md). This drives a SolidWorks a run started (--pid) through a list of steps, out of process and
// without SW-Agent. Fixtures are built and saved before the first step, so that no step but the named ones saves anything.
//
//   --steps "probe,refuse:part:save3:1,probe,close-refused,probe"
//
//   probe[:command|copyfirst]  open the next unused part, change it, save it (Save3, the Save command, or Save3 after a copy
//                              save of the same part); is it still unsaved?
//   user:LEAF              change the existing part LEAF and save it with the Save command, nothing subscribed.
//                          (--build no skips the fixtures, for a folder that has them.)
//   refuse:DOC:HOW[:V[:H]] DOC part|asm|drw|child; HOW save3|saveas-copy|saveas|command; the sink writes V (default 1; "none"
//                          writes nothing) and returns HRESULT H (default 0). The sink is removed afterwards, the document stays.
//   readonly:HOW           the part set read-only, saved (save3), set writable again: nothing refuses from a sink.
//   then the things tried to clear it: close-refused, allow-refused, saveas-copy, saveas, rebuild, rebuild-refused, closeall,
//   newdoc, newdoc-save, setsaveflag, cip, reopen-refused, save-refused-again, export-step, unsubscribed
//
// Exit codes: 0 all steps ran, 2 bad arguments or a SolidWorks no run started, 1 anything else.

var options = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i++)
{
    var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : "";
    if (name is not ("pid" or "work" or "steps" or "build") || i + 1 >= args.Length)
    {
        Console.Error.WriteLine($"Unknown or incomplete option: {args[i]}");
        return 2;
    }
    options[name] = args[++i];
}
var pid = int.Parse(options["pid"], CultureInfo.InvariantCulture);
if (!DisposableSolidWorks.IsMarked(pid))
{
    Console.Error.WriteLine($"PID {pid} is not a SolidWorks a run started: nothing is done.");
    return 2;
}
var work = options["work"];
var steps = options["steps"].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
Directory.CreateDirectory(work);

using var log = new JsonLog("spike16").To(Console.Out);
using var sta = new Sta("spike16-sta", log, TimeSpan.FromSeconds(30));
using var process = Process.GetProcessById(pid);
var clock = Stopwatch.StartNew();

ISldWorks? app = null;
while (app is null)
{
    if (process.HasExited) return 1;
    if (clock.Elapsed > TimeSpan.FromMinutes(30)) throw new TimeoutException("SolidWorks did not become ready.");
    await Task.Delay(1000);
    app = await sta.Run(() => RunningObjectTable.TryGet(pid) is ISldWorks found && found.StartupProcessCompleted ? found : null);
}
log.Event("attached", new { pid, revision = await sta.Run(() => app.RevisionNumber()), steps });

int errors = 0, warnings = 0;
string In(string leaf) => Path.Combine(work, leaf);
ModelDoc2 New(int preference, double width = 0, double height = 0) =>
    (ModelDoc2)app.NewDocument(app.GetUserPreferenceStringValue(preference), preference == 10 ? 12 : 0, width, height)
    ?? throw new InvalidOperationException($"No template (preference {preference}).");
void SaveAs(ModelDoc2 model, string path, int saveOptions = 1)
{
    if (!model.Extension.SaveAs3(path, 0, saveOptions, null, null, ref errors, ref warnings))
        throw new InvalidOperationException($"{path} was not saved ({errors}).");
}
void Part(string leaf, double width)
{
    var part = New(8);
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, width, 0.02, 0);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    part.ClearSelection2(true);
    SaveAs(part, In(leaf));
    app.CloseDoc(part.GetTitle());
}
ModelDoc2 Open(string leaf, int type) =>
    app.GetOpenDocumentByName(In(leaf)) as ModelDoc2
    ?? app.OpenDoc6(In(leaf), type, 1, "", ref errors, ref warnings)
    ?? throw new InvalidOperationException($"{leaf} did not open ({errors}).");
var changes = 0;
void Change(ModelDoc2 model)
{
    var properties = model.Extension.get_CustomPropertyManager("");
    _ = properties.Add3("Unsaved", 30, (++changes).ToString(CultureInfo.InvariantCulture), 1);
    model.SetSaveFlag();
}
string Stamp(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks.ToString(CultureInfo.InvariantCulture) : "none";

var probes = steps.Count(step => step.StartsWith("probe", StringComparison.Ordinal));
ModelDoc2? refused = null;
var refusedLeaf = "";
var probe = 0;
try
{
    if (options.GetValueOrDefault("build") != "no") await sta.Run(() =>
    {
        for (var index = 0; index < probes; index++) Part($"probe{index}.SLDPRT", 0.02 + 0.0002 * index);
        Part("target.SLDPRT", 0.03);
        Part("child.SLDPRT", 0.031);
        Part("spare.SLDPRT", 0.032);
        var assembly = New(9);
        var title = assembly.GetTitle();
        _ = Open("child.SLDPRT", 1);
        app.ActivateDoc3(title, false, 0, ref errors);
        _ = ((AssemblyDoc)assembly).AddComponent5(In("child.SLDPRT"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
        SaveAs(assembly, In("holder.SLDASM"));
        var drawing = New(10, 0.297, 0.21);
        _ = ((DrawingDoc)drawing).CreateDrawViewFromModelView3(In("spare.SLDPRT"), "*Front", 0.12, 0.1, 0) ?? throw new InvalidOperationException("No view.");
        SaveAs(drawing, In("sheet.SLDDRW"));
        app.CloseAllDocuments(true);
    });
    log.Event("built", new { probes });

    foreach (var step in steps)
    {
        var parts = step.Split(':');
        await sta.Run(() =>
        {
            var heard = new List<string>();
            void Heard(string name, object?[] values) => heard.Add(values.Length == 2 && values[0] is int type ? $"{name}({type})" : name);
            object? Save(ModelDoc2 model, string how, string leaf)
            {
                if (how == "command")
                {
                    app.ActivateDoc3(model.GetTitle(), false, 0, ref errors);
                    return new { returned = app.RunCommand(2, "") };
                }
                if (how is "saveas-copy" or "saveas")
                {
                    var path = In($"{how}-{changes}-{leaf}");
                    var done = model.Extension.SaveAs3(path, 0, how == "saveas" ? 1 : 3, null, null, ref errors, ref warnings);
                    return new { returned = done, errors, written = File.Exists(path) };
                }
                var saved = model.Save3(1 | (model is IAssemblyDoc ? 8 : 0), ref errors, ref warnings);
                return new { returned = saved, errors, warnings };
            }
            switch (parts[0])
            {
                case "probe":
                {
                    var leaf = $"probe{probe++}.SLDPRT";
                    var model = Open(leaf, 1);
                    Change(model);
                    var how = parts.Length > 1 ? parts[1] : "save3";
                    // "nosink": nothing is subscribed, as for a person's save with no SW-Agent job running.
                    var sink = how == "nosink" ? null : SaveSink.Advise(model, new Answer(0, 0), Heard);
                    var before = Stamp(In(leaf));
                    if (how == "copyfirst")
                    {
                        // As SW-Agent takes its live copy of an unsaved document before a write.
                        _ = Save(model, "saveas-copy", leaf);
                        how = "save3";
                    }
                    var call = Save(model, how, leaf);
                    var unsaved = model.GetSaveFlag();
                    sink?.Unadvise();
                    log.Event("probe", new { step, unsaved, written = Stamp(In(leaf)) != before, call, heard });
                    app.CloseDoc(model.GetTitle());
                    break;
                }
                case "refuse":
                {
                    var (kind, how) = (parts[1], parts[2]);
                    var value = parts.Length > 3 ? parts[3] == "none" ? (int?)null : int.Parse(parts[3], CultureInfo.InvariantCulture) : 1;
                    var hresult = parts.Length > 4 ? unchecked((int)Convert.ToInt64(parts[4], 16)) : 0;
                    var (leaf, type) = kind switch { "asm" or "child" => ("holder.SLDASM", 2), "drw" => ("sheet.SLDDRW", 3), _ => ("target.SLDPRT", 1) };
                    var model = Open(leaf, type);
                    var vetoed = model;
                    if (kind == "child")
                    {
                        vetoed = Open("child.SLDPRT", 1);
                        Change(vetoed);
                        app.ActivateDoc3(model.GetTitle(), false, 0, ref errors);
                    }
                    Change(model);
                    var sink = SaveSink.Advise(vetoed, new Answer(value, hresult), Heard);
                    var path = vetoed.GetPathName();
                    var before = Stamp(path);
                    var call = Save(model, how, leaf);
                    var held = vetoed.GetSaveFlag();
                    var written = Stamp(path) != before;
                    sink.Unadvise();
                    (refused, refusedLeaf) = (vetoed, Path.GetFileName(path));
                    // Refused only when the sink was asked and the file then was not written: a save that never happened is not a refusal.
                    var asked = heard.Any(name => name is "FileSaveNotify" or "FileSaveAsNotify" or "FileSaveAsNotify2");
                    log.Event("refuse", new { step, refusedIt = asked && !written, stillUnsaved = held, call, heard });
                    break;
                }
                case "readonly":
                {
                    var model = Open("target.SLDPRT", 1);
                    Change(model);
                    var set = model.SetReadOnlyState(true);
                    var before = Stamp(In("target.SLDPRT"));
                    var sink = SaveSink.Advise(model, new Answer(0, 0), Heard);
                    var call = Save(model, parts.Length > 1 ? parts[1] : "save3", "target.SLDPRT");
                    sink.Unadvise();
                    var held = model.GetSaveFlag();
                    var written = Stamp(In("target.SLDPRT")) != before;
                    var back = model.SetReadOnlyState(false);
                    (refused, refusedLeaf) = (model, "target.SLDPRT");
                    log.Event("readonly", new { step, set, refusedIt = !written, stillUnsaved = held, back, call, heard });
                    break;
                }
                case "user":
                {
                    // A person's own Save, with nothing subscribed: the Save command on an existing part.
                    var model = Open(parts[1], 1);
                    Change(model);
                    var before = Stamp(In(parts[1]));
                    var call = Save(model, "command", parts[1]);
                    var unsaved = model.GetSaveFlag();
                    log.Event("probe", new { step, unsaved, written = Stamp(In(parts[1])) != before, call, heard });
                    app.CloseDoc(model.GetTitle());
                    break;
                }
                default:
                {
                    object? outcome = null;
                    var other = () => Open("spare.SLDPRT", 1);
                    switch (parts[0])
                    {
                        case "close-refused": app.CloseDoc(refused!.GetTitle()); break;
                        case "close-holder": app.CloseDoc(((ModelDoc2)app.GetOpenDocumentByName(In("holder.SLDASM"))).GetTitle()); break;
                        case "close-dirty":
                        {
                            var model = other();
                            Change(model);
                            app.CloseDoc(model.GetTitle());
                            break;
                        }
                        case "closeall": app.CloseAllDocuments(true); break;
                        case "allow-refused":
                        {
                            var model = refused ?? throw new InvalidOperationException("Nothing was refused.");
                            Change(model);
                            var sink = SaveSink.Advise(model, new Answer(0, 0), Heard);
                            outcome = new { call = Save(model, "save3", refusedLeaf), unsaved = model.GetSaveFlag() };
                            sink.Unadvise();
                            break;
                        }
                        case "save-refused-again":
                        {
                            var model = refused!;
                            outcome = new { call = Save(model, "save3", refusedLeaf), unsaved = model.GetSaveFlag() };
                            break;
                        }
                        case "saveas-copy" or "saveas":
                        {
                            var model = other();
                            Change(model);
                            outcome = new { call = Save(model, parts[0], "spare.SLDPRT"), unsaved = model.GetSaveFlag() };
                            app.CloseDoc(model.GetTitle());
                            break;
                        }
                        case "copy-clean":
                        {
                            var model = other();
                            outcome = new { call = Save(model, "saveas-copy", "spare.SLDPRT"), unsaved = model.GetSaveFlag() };
                            app.CloseDoc(model.GetTitle());
                            break;
                        }
                        case "saveas-own":
                        {
                            var model = other();
                            Change(model);
                            outcome = new { done = model.Extension.SaveAs3(model.GetPathName(), 0, 1, null, null, ref errors, ref warnings), errors, unsaved = model.GetSaveFlag() };
                            app.CloseDoc(model.GetTitle());
                            break;
                        }
                        case "export-step":
                        {
                            var model = other();
                            outcome = model.Extension.SaveAs3(In($"export-{changes++}.step"), 0, 3, null, null, ref errors, ref warnings);
                            app.CloseDoc(model.GetTitle());
                            break;
                        }
                        case "rebuild" or "rebuild-refused":
                        {
                            var model = parts[0] == "rebuild" ? other() : refused!;
                            outcome = model.ForceRebuild3(false);
                            break;
                        }
                        case "newdoc" or "newdoc-save":
                        {
                            var model = New(8);
                            if (parts[0] == "newdoc-save") SaveAs(model, In($"new-{changes++}.SLDPRT"));
                            app.CloseDoc(model.GetTitle());
                            break;
                        }
                        case "setsaveflag":
                        {
                            var model = refused!;
                            model.SetSaveFlag();
                            break;
                        }
                        case "reopen-refused":
                        {
                            app.CloseAllDocuments(true);
                            refused = Open(refusedLeaf, refusedLeaf.EndsWith("ASM", StringComparison.Ordinal) ? 2 : refusedLeaf.EndsWith("DRW", StringComparison.Ordinal) ? 3 : 1);
                            break;
                        }
                        case "cip": app.CommandInProgress = true; app.CommandInProgress = false; break;
                        default: throw new ArgumentException($"Unknown step {step}.");
                    }
                    log.Event("did", new { step, outcome, heard });
                    break;
                }
            }
        });
        if (process.HasExited) break;
    }
}
catch (Exception error)
{
    log.Event("failed", new { error = error.Message, type = error.GetType().Name });
    return 1;
}
await sta.Run(() => app.CloseAllDocuments(true));
log.Event("result", new { probes = probe });
return 0;
