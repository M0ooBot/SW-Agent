using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike03;

/// <summary>A file as the disk has it: size, modified time and SHA-256 (null where it could not be read).</summary>
internal sealed record FileFacts(string Path, bool Exists, long? Length, DateTime? WriteTimeUtc, string? Sha256, string? Error);

/// <summary>One whole-file operation (copy over, delete, restore) on a fixture file, and what it did.</summary>
internal sealed record FileOp(string Op, string Path, bool Ok, string? Error, string? ErrorType, string? HResult, FileFacts Before, FileFacts After);

/// <summary>What the API says about one open document. <c>ProbeMm</c> is the part's probe dimension in millimetres.</summary>
internal sealed record DocFacts(
    string Name, bool Open, string? Title, string? PathName, int? Type, bool? Dirty, bool? ReadOnly, bool? Visible, bool? Active,
    string? Marker, double? ProbeMm, IReadOnlyList<string>? Dependencies)
{
    public static DocFacts Closed(string name) => new(name, false, null, null, null, null, null, null, null, null, null, null);
}

/// <summary>
/// Spike 3 (SPEC/00 spike 3), on the spike's own fixtures in the SolidWorks it started, without the user:
/// <list type="bullet">
/// <item>A: dirty the part, the assembly (and one of its components), the drawing and an untitled part through the API,
/// <c>SaveAs3</c> each with <c>swSaveAsOptions_Copy</c> into <c>&lt;fixtures&gt;\backup\</c>, and read path, title,
/// <c>GetSaveFlag</c>, references and every fixture file on disk before and after; then open each copy (hidden) to
/// see that it holds the in-memory state.</item>
/// <item>B: with the part open four ways (visible, read-only, hidden as HiddenDoc does, only as a component of the open
/// assembly), copy its earlier copy over its file and delete it (whole files, as a backup restore would), and record
/// each error.</item>
/// <item>C: save a change to the part, open the part, the assembly and the drawing, close all three, replace the part's
/// file with its earlier copy, reopen all three and read their rebuild errors.</item>
/// <item>D: with only the assembly open, <c>ReloadOrReplace</c> the part read-only, replace its file, reload it writable;
/// then the same with <c>SetReadOnlyState</c> as the toggle.</item>
/// </list>
/// Safety: every file written or deleted is under this run's fixtures folder (checked before each, <see cref="RequireOwn"/>);
/// every save, SaveAs, reload and close goes through <see cref="OwnOnly"/>, so nothing is acted on while a document the
/// spike did not make is open. Model files are only ever written by SolidWorks or copied whole.
/// </summary>
internal sealed class Runner(Options o, JsonLog log, Sta sta, string runId, string runDir, CancellationToken ct)
{
    public const string SummaryFile = "spike03-summary.json";

    /// <summary>The custom property the spike sets to dirty a document and to recognise its state in a copy.</summary>
    private const string Marker = "SwAgentSpike03";

    private readonly JsonObject _summary = new() { ["runId"] = runId, ["started"] = JsonLog.Now() };
    private SwSession? _sw;
    private FixtureSet? _fx;
    private string _probe = "";
    private double _probeOriginalMm;

    private SwSession Sw => _sw ?? throw new InvalidOperationException("SolidWorks is not running.");

    private FixtureSet Fx => _fx ?? throw new InvalidOperationException("No fixtures yet.");

    private TimeSpan CallTimeout => TimeSpan.FromMinutes(o.CallTimeoutMinutes);

    private string Earlier => Path.Combine(Fx.Folder, "earlier");

    private string Backup => Path.Combine(Fx.Folder, "backup");

    private string Replacement => Path.Combine(Fx.Folder, "replace");

    private string[] ModelFiles => [Fx.Part, Fx.PartB, Fx.ThirdPart, Fx.Assembly, Fx.Drawing];

    public async Task<int> Run()
    {
        _summary["options"] = JsonLog.ToNode(o);
        log.Event("run.begin", new { runId, runDir, options = o });
        try
        {
            _sw = await SwSession.Start(sta, log, o.Policy, runId, o.Version, ct: ct);
            _fx = await Fixtures.Create(Sw, SpikePaths.FixturesFolder(runId), log,
                new FixtureOptions { HeavyFirstPerSide = 20, HeavyAttempts = 1 }, ct);
            _summary["fixtures"] = JsonLog.ToNode(_fx);
            await Restart("a fresh instance, holding nothing from the fixture build");
            await Prepare();

            _ = await Step('A', StepA) && await Step('B', StepB) && await Step('C', StepC) && await Step('D', StepD);
            _summary["outcome"] ??= "completed";
            return 0;
        }
        catch (Exception ex)
        {
            _summary["outcome"] = $"failed: {ex.GetType().Name}: {ex.Message}";
            throw;
        }
        finally
        {
            if (_sw is not null)
            {
                try { await _sw.Stop(); }
                catch (Exception ex) { log.Event("sw.stopFailed", new { pid = _sw.Pid, error = ex.Message }); }
            }
            _summary["finished"] = JsonLog.Now();
            await File.WriteAllTextAsync(Path.Combine(runDir, SummaryFile), _summary.ToJsonString(new() { WriteIndented = true }), CancellationToken.None);
            log.Event("run.summary", new { file = Path.Combine(runDir, SummaryFile) });
        }
    }

    /// <summary>
    /// Runs one step, then closes every document the spike has open. A step that fails is recorded and the next one
    /// runs; one that times out (SolidWorks stopped answering) or leaves a document it cannot close ends the run, and
    /// the final Stop asks the user about that SolidWorks.
    /// </summary>
    private async Task<bool> Step(char id, Func<Task<JsonObject>> body)
    {
        if (!o.Steps.Contains(id)) return true;
        log.Event("step.begin", new { step = id });
        try
        {
            _summary[$"step{id}"] = await body();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or TimeoutException or SolidWorksUnavailableException))
        {
            log.Event("step.failed", new { step = id, error = ex.Message, type = ex.GetType().FullName, stack = ex.ToString() });
            _summary[$"step{id}"] = new JsonObject { ["failed"] = $"{ex.GetType().Name}: {ex.Message}" };
        }
        catch (TimeoutException ex)
        {
            log.Event("step.timedOut", new { step = id, error = ex.Message });
            _summary[$"step{id}"] = new JsonObject { ["failed"] = "a SolidWorks call did not return in time; the run stops here" };
            _summary["outcome"] = $"stopped in step {id}: SolidWorks stopped answering";
            return false;
        }
        var left = await CloseAll($"spike 3 closing its documents after step {id}");
        if (left.Count == 0) return true;
        _summary["outcome"] = $"stopped after step {id}: could not close {string.Join(", ", left)}";
        return false;
    }

    // ---- preparation --------------------------------------------------------------------------------

    /// <summary>
    /// Whole-file copies of the model files into <c>earlier\</c> (made while nothing is open: the "earlier copy" a
    /// restore puts back), the empty <c>backup\</c> folder for SaveAs copies, and the probe dimension: the first
    /// extrude's depth, read from the part opened hidden.
    /// </summary>
    private async Task Prepare()
    {
        Directory.CreateDirectory(Earlier);
        Directory.CreateDirectory(Backup);
        Directory.CreateDirectory(Replacement);
        foreach (var f in ModelFiles) Copy(f, Path.Combine(Earlier, Path.GetFileName(f)), overwrite: false);

        var (probe, mm) = await Call(app =>
        {
            HiddenOpen(app, Fx.Part);
            using var com = new ComScope();
            var doc = com.Add(app.GetOpenDocumentByName(Fx.Part)) as ModelDoc2 ?? throw new InvalidOperationException("The part did not open.");
            string extrude = ModelReads.FirstOfType(doc, "Extrusion") ?? throw new InvalidOperationException("The part has no extrude.");
            string name = $"D1@{extrude}";
            return (name, (ModelReads.Dimension(doc, name) ?? throw new InvalidOperationException($"No {name}.")) * 1000);
        });
        (_probe, _probeOriginalMm) = (probe, mm);
        var left = await CloseAll("spike 3 closing the part it read the probe dimension from");
        if (left.Count > 0) throw new InvalidOperationException($"Could not close {string.Join(", ", left)}.");
        var prepared = new { earlier = Earlier, backup = Backup, replace = Replacement, probe = _probe, probeOriginalMm = _probeOriginalMm };
        _summary["prepared"] = JsonLog.ToNode(prepared);
        log.Event("prepared", prepared);
    }

    // ---- A: SaveAs copies ---------------------------------------------------------------------------

    private async Task<JsonObject> StepA()
    {
        var a = new JsonObject
        {
            ["part"] = await SaveAsCopyCase("part", Path.Combine(Backup, "part-copy.SLDPRT"), app =>
            {
                Docs.Open(app, Fx.Part, swOpenDocOptions_e.swOpenDocOptions_Silent);
                using var com = new ComScope();
                var doc = Doc(app, Fx.Part, com);
                return (Fx.Part, new
                {
                    marker = ModelEdits.SetCustomProperty(doc, Marker, "A-part"),
                    dimension = ModelEdits.SetDimension(doc, _probe, (_probeOriginalMm + 5) / 1000, rebuild: true),
                });
            }),
            ["assembly"] = await SaveAsCopyCase("assembly", Path.Combine(Backup, "assembly-copy.SLDASM"), app =>
            {
                Docs.Open(app, Fx.Assembly, swOpenDocOptions_e.swOpenDocOptions_Silent);
                using var com = new ComScope();
                var asm = Doc(app, Fx.Assembly, com);
                // One component dirty too: does a SaveAs copy of the assembly write it, here or beside the copy?
                var component = com.Add(app.GetOpenDocumentByName(Fx.PartB)) as ModelDoc2;
                return (Fx.Assembly, new
                {
                    marker = ModelEdits.SetCustomProperty(asm, Marker, "A-assembly"),
                    componentMarker = component is null ? (int?)null : ModelEdits.SetCustomProperty(component, Marker, "A-assembly-component"),
                });
            }),
            ["drawing"] = await SaveAsCopyCase("drawing", Path.Combine(Backup, "assembly-copy.SLDDRW"), app =>
            {
                Docs.Open(app, Fx.Drawing, swOpenDocOptions_e.swOpenDocOptions_Silent);
                using var com = new ComScope();
                return (Fx.Drawing, new { marker = ModelEdits.SetCustomProperty(Doc(app, Fx.Drawing, com), Marker, "A-drawing") });
            }),
            ["untitled"] = await SaveAsCopyCase("untitled", Path.Combine(Backup, "untitled-copy.SLDPRT"), app =>
            {
                using var com = new ComScope();
                var doc = com.Add(app.NewDocument(Fx.PartTemplate, 0, 0, 0)) as ModelDoc2
                          ?? throw new InvalidOperationException($"NewDocument made nothing from {Fx.PartTemplate}.");
                string title = doc.GetTitle();
                OwnDocuments.ClaimUntitled(app.GetProcessID(), title);
                var (sketch, boss) = ModelEdits.AddSketchAndBoss(doc, 0, 0, 10, 10);
                return (title, new { sketch, boss, marker = ModelEdits.SetCustomProperty(doc, Marker, "A-untitled") });
            }),
        };

        // Does each copy hold the in-memory state? Opened hidden and read-only, one at a time, then closed.
        var copies = new JsonObject();
        foreach (var copy in Directory.GetFiles(Backup).Where(IsModelFile).Order(StringComparer.OrdinalIgnoreCase))
        {
            copies[Path.GetFileName(copy)] = JsonLog.ToNode(await Call(app =>
            {
                var opened = HiddenOpen(app, copy);
                return new
                {
                    opened,
                    facts = opened.Ok ? Facts(app, copy) : null,
                    components = Docs.TypeOf(copy) == (int)swDocumentTypes_e.swDocASSEMBLY ? Docs.Components(app, copy) : null,
                };
            }));
            var left = await CloseAll($"spike 3 closing the copy {Path.GetFileName(copy)}");
            if (left.Count > 0) throw new InvalidOperationException($"Could not close {string.Join(", ", left)}.");
        }
        a["copiesReopened"] = copies;
        a["backupFolder"] = JsonLog.ToNode(Directory.GetFiles(Backup).Select(Path.GetFileName).ToList());
        return a;
    }

    /// <summary>
    /// One SaveAs copy: <paramref name="setUp"/> opens (or makes) the document and dirties it, returning the name to
    /// find it by; then, in one STA work item, the document and every open document are read, <c>SaveAs3</c> with
    /// <c>Copy | Silent</c> is called, and everything is read again. The model files on disk are read before, after,
    /// and once more after the documents are closed without saving.
    /// </summary>
    private async Task<JsonObject> SaveAsCopyCase(string label, string copyPath, Func<ISldWorks, (string Name, object Dirtied)> setUp)
    {
        log.Event("A.case", new { label, copyPath });
        RequireOwn(copyPath);
        var filesBefore = ModelFiles.Select(Stamp).ToList();
        var (name, dirtied) = await Call(setUp);
        var result = await Own($"spike 3 SaveAs copy of the {label}", app =>
        {
            var before = new { doc = Facts(app, name), open = Snap.Of(app).Documents };
            var save = SaveAsCopy(app, name, copyPath);
            // After the copy, look the document up by its old name, and by the copy's path in case it moved there.
            var after = new { doc = Facts(app, name), docAtCopyPath = Facts(app, copyPath), open = Snap.Of(app).Documents };
            return new { before, save, after };
        });
        var filesAfterSave = ModelFiles.Select(Stamp).ToList();
        var left = await CloseAll($"spike 3 closing the {label} without saving");
        var case_ = new JsonObject
        {
            ["label"] = label,
            ["dirtied"] = JsonLog.ToNode(dirtied),
            ["result"] = JsonLog.ToNode(result),
            ["copy"] = JsonLog.ToNode(Stamp(copyPath)),
            ["modelFilesChangedBySaveAs"] = JsonLog.ToNode(Changed(filesBefore, filesAfterSave)),
            ["modelFilesChangedByClose"] = JsonLog.ToNode(Changed(filesAfterSave, ModelFiles.Select(Stamp).ToList())),
            ["leftOpen"] = JsonLog.ToNode(left),
        };
        log.Event("A.result", case_.DeepClone());
        if (left.Count > 0) throw new InvalidOperationException($"Could not close {string.Join(", ", left)}.");
        return case_;
    }

    private static object SaveAsCopy(ISldWorks app, string name, string copyPath)
    {
        if (File.Exists(copyPath)) throw new IOException($"{copyPath} exists; SaveAs3 would overwrite it silently (GOTCHAS §34).");
        using var com = new ComScope();
        var ext = com.Add(Doc(app, name, com).Extension);
        int errors = 0, warnings = 0;
        var clock = Stopwatch.StartNew();
        bool ok = ext.SaveAs3(copyPath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
            (int)(swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent), null, null, ref errors, ref warnings);
        return new { ok, errors, warnings, seconds = clock.Elapsed.TotalSeconds, copyExists = File.Exists(copyPath) };
    }

    // ---- B: overwrite and delete an open document's file ---------------------------------------------

    private async Task<JsonObject> StepB()
    {
        var b = new JsonObject();
        var ways = new (string Label, Func<ISldWorks, OpenResult> Open)[]
        {
            ("open", app => Docs.Open(app, Fx.Part, swOpenDocOptions_e.swOpenDocOptions_Silent)),
            ("openReadOnly", app => Docs.Open(app, Fx.Part, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly)),
            ("hidden", app => HiddenOpen(app, Fx.Part)),
            ("componentOnly", app => Docs.Open(app, Fx.Assembly, swOpenDocOptions_e.swOpenDocOptions_Silent)),
        };
        string earlierPart = Path.Combine(Earlier, Path.GetFileName(Fx.Part));
        foreach (var (label, open) in ways)
        {
            var opened = await Call(open);
            var result = await Own($"spike 3 overwriting and deleting the open part's file ({label})", app =>
            {
                var before = Facts(app, Fx.Part);
                // The earlier copy is byte for byte what is on disk now (nothing has saved the part yet).
                var overwrite = FileOperation("overwrite", Fx.Part, () => Copy(earlierPart, Fx.Part, overwrite: true));
                var delete = FileOperation("delete", Fx.Part, () => Delete(Fx.Part));
                var restore = delete.Ok ? FileOperation("restore", Fx.Part, () => Copy(earlierPart, Fx.Part, overwrite: false)) : null;
                var after = Facts(app, Fx.Part);
                var windows = Win32Windows.TopLevelOf(Sw.Pid, visibleOnly: true).Select(w => new { w.Title, w.ClassName, w.Owner }).ToList();
                return new { before, overwrite, delete, restore, after, windows };
            });
            var left = await CloseAll($"spike 3 closing after the file test ({label})");
            var node = new JsonObject
            {
                ["opened"] = JsonLog.ToNode(opened),
                ["result"] = JsonLog.ToNode(result),
                ["fileAfterClose"] = JsonLog.ToNode(Stamp(Fx.Part)),
                ["sameAsEarlierCopy"] = Stamp(Fx.Part).Sha256 == Stamp(earlierPart).Sha256,
                ["leftOpen"] = JsonLog.ToNode(left),
            };
            log.Event("B.result", new { label, result = node.DeepClone() });
            b[label] = node;
            if (left.Count > 0) throw new InvalidOperationException($"Could not close {string.Join(", ", left)}.");
        }
        return b;
    }

    // ---- C: close -> replace -> reopen ---------------------------------------------------------------

    private async Task<JsonObject> StepC()
    {
        var c = new JsonObject();
        string earlierPart = Path.Combine(Earlier, Path.GetFileName(Fx.Part));
        string replacementPart = Path.Combine(Replacement, Path.GetFileName(Fx.Part));
        double changedMm = _probeOriginalMm + 10;

        // A saved change, so the file on disk differs from its earlier copy.
        await Call(app => Docs.Open(app, Fx.Part, swOpenDocOptions_e.swOpenDocOptions_Silent));
        c["savedChange"] = JsonLog.ToNode(await Own("spike 3 saving a change to the part", app =>
        {
            using var com = new ComScope();
            var doc = Doc(app, Fx.Part, com);
            int set = ModelEdits.SetDimension(doc, _probe, changedMm / 1000, rebuild: true);
            int errors = 0, warnings = 0;
            bool ok = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
            return new { set, ok, errors, warnings, probeMm = ModelReads.Dimension(doc, _probe) * 1000 };
        }));
        await RequireClosed("after saving the change");
        // The changed file, kept for step D as the replacement a reload should pick up.
        Copy(Fx.Part, replacementPart, overwrite: false);
        c["files"] = JsonLog.ToNode(new { part = Stamp(Fx.Part), earlier = Stamp(earlierPart), replacement = Stamp(replacementPart) });

        string[] order = [Fx.Part, Fx.Assembly, Fx.Drawing];
        c["opened"] = JsonLog.ToNode(await Call(app => order.Select(p => Docs.Open(app, p, swOpenDocOptions_e.swOpenDocOptions_Silent)).ToList()));
        c["beforeReplace"] = JsonLog.ToNode(await Call(app => order.Select(p => Facts(app, p)).ToList()));

        // Close every top-level document that has the part loaded (DESIGN.md §12.8), replace the file, reopen them.
        await RequireClosed("closing the part, the assembly and the drawing before the replace");
        c["replace"] = JsonLog.ToNode(FileOperation("replace", Fx.Part, () => Copy(earlierPart, Fx.Part, overwrite: true)));
        c["reopened"] = JsonLog.ToNode(await Call(app => order.Select(p => Docs.Open(app, p, swOpenDocOptions_e.swOpenDocOptions_Silent)).ToList()));
        c["afterReopen"] = JsonLog.ToNode(await Call(app => order.Select(p => new
        {
            facts = Facts(app, p),
            rebuild = Rebuild(app, p),
            components = Docs.TypeOf(p) == (int)swDocumentTypes_e.swDocASSEMBLY ? Docs.Components(app, p) : null,
            dirtyAfterRebuild = Facts(app, p).Dirty,
        }).ToList()));
        c["probeExpectedMm"] = _probeOriginalMm;
        log.Event("C.result", c.DeepClone());
        return c;
    }

    // ---- D: ReloadOrReplace with a read-only toggle ----------------------------------------------------

    private async Task<JsonObject> StepD()
    {
        var d = new JsonObject();
        string earlierPart = Path.Combine(Earlier, Path.GetFileName(Fx.Part));
        string replacementPart = Path.Combine(Replacement, Path.GetFileName(Fx.Part));
        if (!File.Exists(replacementPart))
        {
            // Step C was not run: make the changed replacement here, the same way.
            await Call(app => Docs.Open(app, Fx.Part, swOpenDocOptions_e.swOpenDocOptions_Silent));
            await Own("spike 3 saving a change to the part for the replacement", app =>
            {
                using var com = new ComScope();
                var doc = Doc(app, Fx.Part, com);
                ModelEdits.SetDimension(doc, _probe, (_probeOriginalMm + 10) / 1000, rebuild: true);
                int errors = 0, warnings = 0;
                return doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
            });
            await RequireClosed("after saving the replacement");
            Copy(Fx.Part, replacementPart, overwrite: false);
            Copy(earlierPart, Fx.Part, overwrite: true);
        }

        // Only the assembly is open: the part is loaded as its component, as in the user's assembly.
        d["opened"] = JsonLog.ToNode(await Call(app => Docs.Open(app, Fx.Assembly, swOpenDocOptions_e.swOpenDocOptions_Silent)));
        d["before"] = JsonLog.ToNode(await Call(app => new { part = Facts(app, Fx.Part), assembly = Facts(app, Fx.Assembly) }));
        d["files"] = JsonLog.ToNode(new { part = Stamp(Fx.Part), replacement = Stamp(replacementPart), earlier = Stamp(earlierPart) });

        d["reloadReadOnly"] = await Toggle("ReloadOrReplace", replacementPart,
            (doc, com) => com.Add(doc.Extension).ReloadOrReplace(true, Fx.Part, true, true));
        d["setReadOnlyState"] = await Toggle("SetReadOnlyState", earlierPart,
            (doc, _) => doc.SetReadOnlyState(true) ? 0 : -1);
        log.Event("D.result", d.DeepClone());
        return d;
    }

    /// <summary>
    /// One route: <paramref name="releaseLock"/> on the part (a component of the open assembly); copy
    /// <paramref name="source"/> over its file; <c>ReloadOrReplace(false, same file, discard, force)</c>; then read the
    /// part (its probe dimension says which file it now holds) and the assembly (still open, dirty, rebuild errors).
    /// Each call is its own STA work item and finds the part afresh: a reload may give it a new object.
    /// </summary>
    private async Task<JsonObject> Toggle(string route, string source, Func<ModelDoc2, ComScope, int> releaseLock)
    {
        var t = new JsonObject { ["route"] = route, ["source"] = source };
        t["release"] = JsonLog.ToNode(await Own($"spike 3 {route}: releasing the part's file", app =>
        {
            using var com = new ComScope();
            var clock = Stopwatch.StartNew();
            int code = releaseLock(Doc(app, Fx.Part, com), com);
            return new { code, seconds = clock.Elapsed.TotalSeconds, part = Facts(app, Fx.Part) };
        }));
        t["copy"] = JsonLog.ToNode(await Own($"spike 3 {route}: replacing the part's file", _ =>
            FileOperation("replace", Fx.Part, () => Copy(source, Fx.Part, overwrite: true))));
        t["reload"] = JsonLog.ToNode(await Own($"spike 3 {route}: reloading the part", app =>
        {
            using var com = new ComScope();
            var ext = com.Add(Doc(app, Fx.Part, com).Extension);
            var clock = Stopwatch.StartNew();
            int code = ext.ReloadOrReplace(false, Fx.Part, true, true);
            return new { code, seconds = clock.Elapsed.TotalSeconds };
        }));
        t["after"] = JsonLog.ToNode(await Call(app => new
        {
            part = Facts(app, Fx.Part),
            assembly = Facts(app, Fx.Assembly),
            assemblyRebuild = Rebuild(app, Fx.Assembly),
            components = Docs.Components(app, Fx.Assembly),
            sourceProbeMm = source == Path.Combine(Replacement, Path.GetFileName(Fx.Part)) ? _probeOriginalMm + 10 : _probeOriginalMm,
            windows = Win32Windows.TopLevelOf(Sw.Pid, visibleOnly: true).Select(w => new { w.Title, w.ClassName }).ToList(),
        }));
        log.Event("D.route", t.DeepClone());
        return t;
    }

    // ---- SolidWorks work ------------------------------------------------------------------------------

    private Task<T> Call<T>(Func<ISldWorks, T> work) => Sw.Run(work).WaitAsync(CallTimeout, ct);

    private Task<T> Own<T>(string context, Func<ISldWorks, T> act) => OwnOnly.Run(Sw, context, act, CallTimeout, ct);

    private async Task Restart(string reason)
    {
        log.Event("sw.restart", new { reason });
        var old = _sw;
        _sw = null;
        if (old is not null) await old.Stop();
        ct.ThrowIfCancellationRequested();
        _sw = await SwSession.Start(sta, log, o.Policy, runId, o.Version, ct: ct);
    }

    /// <summary>Closes, without saving, every document of the spike's own (its fixtures, and untitled documents it
    /// made); returns what is still open of them.</summary>
    private Task<IReadOnlyList<string>> CloseAll(string context) => Own(context, app =>
    {
        var left = OwnOnly.CloseUnder(app, Fx.Folder);
        var now = Snap.Of(app);
        foreach (var d in now.Documents.Where(d => d.Path.Length == 0 && OwnDocuments.IsOwnIn(d, now.Pid)))
        {
            try { app.QuitDoc(d.Title); }
            catch (COMException) { /* reported below */ }
        }
        var after = Snap.Of(app);
        return (IReadOnlyList<string>)left.Concat(after.Documents.Where(d => d.Path.Length == 0).Select(d => d.Title)).Distinct().ToList();
    });

    private async Task RequireClosed(string context)
    {
        var left = await CloseAll($"spike 3 {context}");
        if (left.Count > 0) throw new InvalidOperationException($"Could not close {string.Join(", ", left)} ({context}).");
    }

    /// <summary>As HiddenDoc: every document type hidden, OpenDoc6 silent and read-only, visibility restored, in one
    /// STA work item.</summary>
    private static OpenResult HiddenOpen(ISldWorks app, string path)
    {
        var before = Snap.DocTypes.ToDictionary(t => t.Type, t => app.GetDocumentVisible(t.Type));
        try
        {
            foreach (var (_, type) in Snap.DocTypes) app.DocumentVisible(false, type);
            return Docs.Open(app, path, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
        }
        finally
        {
            foreach (var (type, visible) in before) app.DocumentVisible(visible, type);
        }
    }

    /// <summary>The open document called <paramref name="name"/> (path or title), added to <paramref name="com"/>.</summary>
    private static ModelDoc2 Doc(ISldWorks app, string name, ComScope com) =>
        com.Add(app.GetOpenDocumentByName(name)) as ModelDoc2 ?? throw new InvalidOperationException($"{name} is not open.");

    private DocFacts Facts(ISldWorks app, string name)
    {
        using var com = new ComScope();
        if (com.Add(app.GetOpenDocumentByName(name)) is not ModelDoc2 doc) return DocFacts.Closed(name);
        string? activeTitle = Try(() => (com.Add(app.ActiveDoc) as ModelDoc2)?.GetTitle());
        string title = doc.GetTitle();
        int type = doc.GetType();
        return new DocFacts(name, true, title, doc.GetPathName(), type,
            Try<bool?>(() => doc.GetSaveFlag()), Try<bool?>(() => doc.IsOpenedReadOnly()), Try<bool?>(() => doc.Visible),
            activeTitle == title,
            Try(() => ModelReads.CustomProperty(doc, Marker)),
            type == (int)swDocumentTypes_e.swDocPART ? Try(() => ModelReads.Dimension(doc, _probe) * 1000) : null,
            Try(() => ModelReads.Dependencies(doc)));
    }

    /// <summary><c>EditRebuild3</c> (GOTCHAS §93: not <c>ForceRebuild3(false)</c>, which dirties every component of an
    /// assembly), then the errors SolidWorks lists.</summary>
    private static object Rebuild(ISldWorks app, string name)
    {
        using var com = new ComScope();
        var doc = Doc(app, name, com);
        int needs = Try(() => com.Add(doc.Extension).NeedsRebuild2);
        bool returned = doc.EditRebuild3();
        return new { needsRebuildBefore = needs, editRebuild3 = returned, whatsWrong = ModelReads.WhatsWrong(doc) };
    }

    private static T? Try<T>(Func<T> read)
    {
        try { return read(); }
        catch (COMException) { return default; }
    }

    // ---- files ------------------------------------------------------------------------------------------

    private static bool IsModelFile(string path) =>
        Path.GetExtension(path).ToUpperInvariant() is ".SLDPRT" or ".SLDASM" or ".SLDDRW";

    /// <summary>Refuses any file outside the spike's own fixtures: the spike writes and deletes nothing else.</summary>
    private static void RequireOwn(string path)
    {
        if (!OwnDocuments.IsOwnPath(path)) throw new InvalidOperationException($"{path} is not under the spike's fixtures; refusing to write it.");
    }

    private static void Copy(string from, string to, bool overwrite)
    {
        RequireOwn(to);
        File.Copy(from, to, overwrite);
    }

    private static void Delete(string path)
    {
        RequireOwn(path);
        File.Delete(path);
    }

    private static FileOp FileOperation(string op, string path, Action act)
    {
        var before = Stamp(path);
        try
        {
            act();
            return new FileOp(op, path, true, null, null, null, before, Stamp(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileOp(op, path, false, ex.Message, ex.GetType().Name, ComErrors.Hex(ex.HResult), before, Stamp(path));
        }
    }

    private static FileFacts Stamp(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return new FileFacts(path, false, null, null, null, null);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new FileFacts(path, true, info.Length, info.LastWriteTimeUtc, Convert.ToHexString(SHA256.HashData(stream)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileFacts(path, true, info.Length, info.LastWriteTimeUtc, null, ex.Message);
        }
    }

    private static List<string> Changed(List<FileFacts> before, List<FileFacts> after) =>
        before.Zip(after).Where(p => p.First.Sha256 != p.Second.Sha256 || p.First.WriteTimeUtc != p.Second.WriteTimeUtc || p.First.Exists != p.Second.Exists)
            .Select(p => Path.GetFileName(p.First.Path)).ToList();
}
