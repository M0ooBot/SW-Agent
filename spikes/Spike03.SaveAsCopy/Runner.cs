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
/// <item>E (follow-up re-run, P3-3): which API edit sets a drawing's save flag (each on the drawing freshly opened); then
/// step A's SaveAs copy on the drawing dirtied by the first real edit that did, and the copy reopened.</item>
/// <item>F (follow-up, the §12.8 qualification): the assembly's own unsaved edits, one of them a mate on a face of the
/// part, through a reload of the part (release, replace, reload): do they survive, and does the mate follow the new
/// geometry?</item>
/// <item>G (follow-up, P3-3): the part open in its own window and dirty, under the open assembly, then a pre-restore SaveAs
/// copy and the release three ways (ReloadOrReplace discarding, ReloadOrReplace keeping, SetReadOnlyState); the file is
/// replaced and reloaded only when the release made the part read-only.</item>
/// </list>
/// Safety: every file written or deleted is under this run's own fixtures folder, <c>fixtures\&lt;run&gt;\</c> (checked
/// before each, <see cref="RequireOwn"/>);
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

            _ = await Step('A', StepA) && await Step('B', StepB) && await Step('C', StepC) && await Step('D', StepD)
                && await Step('E', StepE) && await Step('F', StepF) && await Step('G', StepG);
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
        catch (Exception ex) when (ex is not (OperationCanceledException or TimeoutException or SolidWorksUnavailableException or RestoreFailedException))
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

        await HiddenOpen.Run(Sw, log, Fx.Part, CallTimeout, ct);
        var (probe, mm) = await Call(app =>
        {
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
            var opened = await HiddenOpen.Run(Sw, log, copy, CallTimeout, ct);
            copies[Path.GetFileName(copy)] = JsonLog.ToNode(await Call(app =>
            {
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
        var ways = new (string Label, Func<Task<OpenResult>> Open)[]
        {
            ("open", () => Call(app => Docs.Open(app, Fx.Part, swOpenDocOptions_e.swOpenDocOptions_Silent))),
            ("openReadOnly", () => Call(app => Docs.Open(app, Fx.Part, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly))),
            ("hidden", () => HiddenOpen.Run(Sw, log, Fx.Part, CallTimeout, ct)),
            ("componentOnly", () => Call(app => Docs.Open(app, Fx.Assembly, swOpenDocOptions_e.swOpenDocOptions_Silent))),
        };
        string earlierPart = Path.Combine(Earlier, Path.GetFileName(Fx.Part));
        foreach (var (label, open) in ways)
        {
            var opened = await open();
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
        string earlierPart = EarlierPart;
        string replacementPart = ReplacementPart;
        await EnsureReplacement();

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
        var t = await ReleaseReplaceReload(route, source, releaseLock);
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

    // ---- E: a dirty drawing ------------------------------------------------------------------------------

    private const string NoteText = "SW-Agent spike 3 note";

    /// <summary>A candidate edit of the drawing, made through the API; returns what it did, for the log.</summary>
    private sealed record DrawingEdit(string Name, Func<ModelDoc2, ComScope, object?> Apply);

    /// <summary>The candidates, in the order tried: the custom property (the control; it did not dirty the drawing in
    /// the first run), three real edits (a note, the sheet's scale, a view moved), and <c>SetSaveFlag</c> (no edit at
    /// all; used for the copy only if no real edit sets the flag).</summary>
    private static DrawingEdit[] DrawingEdits =>
    [
        new("customProperty", (doc, _) => ModelEdits.SetCustomProperty(doc, Marker, "E-probe")),
        new("insertNote", (doc, com) =>
        {
            doc.ClearSelection2(true);
            var note = com.Add(doc.InsertNote(NoteText) as Note);
            return note is null ? null : new { text = note.GetText() };
        }),
        new("sheetScale", (doc, com) =>
        {
            var sheet = com.Add(((DrawingDoc)doc).GetCurrentSheet() as Sheet) ?? throw new InvalidOperationException("The drawing has no current sheet.");
            var before = sheet.GetProperties2() as double[];
            bool ok = sheet.SetScale(1, 7, false, false);
            return new { before, ok, after = sheet.GetProperties2() as double[] };
        }),
        new("moveView", (doc, com) =>
        {
            var view = FirstDrawingView(doc, com) ?? throw new InvalidOperationException("The drawing has no view.");
            var before = view.Position as double[] ?? throw new InvalidOperationException("The view has no position.");
            view.Position = new[] { before[0] + 0.01, before[1] };
            return new { view = view.GetName2(), before, after = view.Position as double[] };
        }),
        new("setSaveFlag", (doc, _) =>
        {
            doc.SetSaveFlag();
            return true;
        }),
    ];

    /// <summary>
    /// Each candidate edit on the drawing freshly opened from disk (so each save flag is seen on its own); then step A's
    /// SaveAs copy case on the drawing dirtied by the first real edit that set the flag (the marker property set too, as
    /// in A), and the copy reopened hidden to see that it holds the edit.
    /// </summary>
    private async Task<JsonObject> StepE()
    {
        var e = new JsonObject();
        var probes = new JsonArray();
        var dirtying = new List<DrawingEdit>();
        foreach (var edit in DrawingEdits)
        {
            var opened = await Call(app => Docs.Open(app, Fx.Drawing, swOpenDocOptions_e.swOpenDocOptions_Silent));
            var probe = await Call(app =>
            {
                using var com = new ComScope();
                var doc = Doc(app, Fx.Drawing, com);
                var before = ModelReads.Stamp(doc);
                object? applied = null;
                string? error = null;
                try { applied = edit.Apply(doc, com); }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or InvalidCastException) { error = $"{ex.GetType().Name}: {ex.Message}"; }
                var after = ModelReads.Stamp(doc);
                return new { edit = edit.Name, opened, before, after, dirtied = before.Dirty == false && after.Dirty == true, applied, error, trace = DrawingTrace(doc, com) };
            });
            log.Event("E.probe", probe);
            probes.Add(JsonLog.ToNode(probe));
            if (probe.dirtied) dirtying.Add(edit);
            await RequireClosed($"after the drawing probe {edit.Name}");
        }
        e["probes"] = probes;

        var chosen = dirtying.FirstOrDefault(d => d.Name is not ("customProperty" or "setSaveFlag"))
                     ?? dirtying.FirstOrDefault(d => d.Name == "setSaveFlag");
        e["chosen"] = chosen?.Name;
        if (chosen is null)
        {
            e["copy"] = "no candidate set the drawing's save flag, so a dirty drawing could not be copied";
            return e;
        }

        string copyPath = Path.Combine(Backup, "drawing-dirty-copy.SLDDRW");
        e["copy"] = await SaveAsCopyCase("drawingDirty", copyPath, app =>
        {
            Docs.Open(app, Fx.Drawing, swOpenDocOptions_e.swOpenDocOptions_Silent);
            using var com = new ComScope();
            var doc = Doc(app, Fx.Drawing, com);
            int marker = ModelEdits.SetCustomProperty(doc, Marker, "E-drawing");
            object? applied = chosen.Apply(doc, com);
            return (Fx.Drawing, new { chosen = chosen.Name, marker, applied, stamp = ModelReads.Stamp(doc), trace = DrawingTrace(doc, com) });
        });
        var reopened = await HiddenOpen.Run(Sw, log, copyPath, CallTimeout, ct);
        e["copyReopened"] = JsonLog.ToNode(await Call(app =>
        {
            using var com = new ComScope();
            return new { reopened, facts = reopened.Ok ? Facts(app, copyPath) : null, trace = reopened.Ok ? DrawingTrace(Doc(app, copyPath, com), com) : null };
        }));
        await RequireClosed("after reading the drawing's copy");
        log.Event("E.result", e.DeepClone());
        return e;
    }

    /// <summary>What the candidate edits leave in a drawing: every note's text (sheet and views), the current sheet's
    /// scale, and the first view's name and position (metres).</summary>
    private static object DrawingTrace(ModelDoc2 doc, ComScope com)
    {
        var drawing = (DrawingDoc)doc;
        var notes = new List<string>();
        for (var view = com.Add(drawing.GetFirstView() as View); view is not null; view = com.Add(view.GetNextView() as View))
        {
            for (var note = com.Add(view.GetFirstNote() as Note); note is not null; note = com.Add(note.GetNext() as Note))
                notes.Add($"{view.GetName2()}: {note.GetText()}");
        }
        var sheet = com.Add(drawing.GetCurrentSheet() as Sheet);
        var properties = sheet?.GetProperties2() as double[];
        var first = FirstDrawingView(doc, com);
        return new
        {
            notes,
            sheetScale = properties is { Length: > 3 } ? $"{properties[2]}:{properties[3]}" : null,
            firstView = first?.GetName2(),
            firstViewPosition = first?.Position as double[],
        };
    }

    /// <summary>The first drawing view after the sheet's own view (GetFirstView returns the sheet).</summary>
    private static View? FirstDrawingView(ModelDoc2 doc, ComScope com) =>
        com.Add(com.Add(((DrawingDoc)doc).GetFirstView() as View)?.GetNextView() as View);

    // ---- F: a parent's unsaved edits that depend on the reloaded component -------------------------------

    /// <summary>
    /// The assembly open alone, then edits of its own, unsaved (<see cref="AddDepthMate"/>). Then the reload route on
    /// the part with the other version of its file (a different depth): do the property and the mate survive, does
    /// part-b follow the new face, and what do the rebuilds say? Then the control: the same mate saved, the same reload,
    /// and a close and reopen. (DESIGN.md §12.8 "Parents": untested in the first run.)
    /// </summary>
    private async Task<JsonObject> StepF()
    {
        await EnsureReplacement();
        var f = new JsonObject
        {
            ["opened"] = JsonLog.ToNode(await Call(app => Docs.Open(app, Fx.Assembly, swOpenDocOptions_e.swOpenDocOptions_Silent))),
            ["edits"] = JsonLog.ToNode(await Call(app => AddDepthMate(app, Fx.Assembly, "F-assembly"))),
        };
        var (source, expectedMm) = OtherVersion();
        f["expectedProbeMm"] = expectedMm;
        f["route"] = await ReleaseReplaceReload("ReloadOrReplace", source,
            (doc, com) => com.Add(doc.Extension).ReloadOrReplace(true, Fx.Part, true, true));
        await ReadThroughRebuilds(f, Fx.Assembly);
        await RequireClosed("after the unsaved mate's reload");

        // The control: the same mate saved in an assembly of its own (a SaveAs of the fixture assembly, so the fixture
        // stays as it was), reopened, then the same reload; and then closed and reopened, as the close -> replace ->
        // reopen route would. Does a saved mate follow the reloaded face, where the unsaved one did not (20261118-185530)?
        string mated = Path.Combine(Fx.Folder, "assembly-mated.SLDASM");
        RequireOwn(mated);
        var control = new JsonObject
        {
            ["opened"] = JsonLog.ToNode(await Call(app => Docs.Open(app, Fx.Assembly, swOpenDocOptions_e.swOpenDocOptions_Silent))),
            ["edits"] = JsonLog.ToNode(await Call(app => AddDepthMate(app, Fx.Assembly, "F-saved"))),
            ["saveAs"] = JsonLog.ToNode(await Own("spike 3 saving the mated assembly under its own name", app =>
            {
                if (File.Exists(mated)) throw new IOException($"{mated} exists; SaveAs3 would overwrite it silently (GOTCHAS §34).");
                using var com = new ComScope();
                int errors = 0, warnings = 0;
                bool ok = com.Add(Doc(app, Fx.Assembly, com).Extension).SaveAs3(mated, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
                return new { ok, errors, warnings, exists = File.Exists(mated) };
            })),
        };
        await RequireClosed("after saving the mated assembly");
        control["reopened"] = JsonLog.ToNode(await Call(app => Docs.Open(app, mated, swOpenDocOptions_e.swOpenDocOptions_Silent)));
        control["beforeReload"] = JsonLog.ToNode(await Call(app => AssemblyState(app, mated)));
        var (controlSource, controlExpectedMm) = OtherVersion();
        control["expectedProbeMm"] = controlExpectedMm;
        control["route"] = await ReleaseReplaceReload("ReloadOrReplace", controlSource,
            (doc, com) => com.Add(doc.Extension).ReloadOrReplace(true, Fx.Part, true, true));
        await ReadThroughRebuilds(control, mated);
        await RequireClosed("after the saved mate's reload");
        control["reopenedAfterReplace"] = JsonLog.ToNode(await Call(app => Docs.Open(app, mated, swOpenDocOptions_e.swOpenDocOptions_Silent)));
        control["afterReopen"] = JsonLog.ToNode(await Call(app => AssemblyState(app, mated)));
        control["reopenRebuild"] = JsonLog.ToNode(await Call(app => Rebuild(app, mated)));
        control["afterReopenRebuild"] = JsonLog.ToNode(await Call(app => AssemblyState(app, mated)));
        f["savedMateControl"] = control;
        log.Event("F.result", f.DeepClone());
        return f;
    }

    /// <summary>After a reload: the assembly read as it is, then after EditRebuild3, ForceRebuild3(true) (top level
    /// only) and ForceRebuild3(false) (everything), each read again.</summary>
    private async Task ReadThroughRebuilds(JsonObject node, string assembly)
    {
        node["afterReload"] = JsonLog.ToNode(await Call(app => AssemblyState(app, assembly)));
        node["rebuild"] = JsonLog.ToNode(await Call(app => Rebuild(app, assembly)));
        node["afterRebuild"] = JsonLog.ToNode(await Call(app => AssemblyState(app, assembly)));
        foreach (var (label, topOnly) in new[] { ("forceRebuildTopOnly", true), ("forceRebuildAll", false) })
        {
            node[label] = JsonLog.ToNode(await Call(app =>
            {
                using var com = new ComScope();
                var doc = Doc(app, assembly, com);
                return new { forceRebuild3 = doc.ForceRebuild3(topOnly), whatsWrong = ModelReads.WhatsWrong(doc) };
            }));
            node["after" + char.ToUpperInvariant(label[0]) + label[1..]] = JsonLog.ToNode(await Call(app => AssemblyState(app, assembly)));
        }
    }

    /// <summary>
    /// Edits of the open assembly's own, unsaved: the marker property, and a coincident mate between the far face of
    /// the part's probe extrude (whose position is the probe depth) and part-b's first reference plane, which moves
    /// part-b (floating) to that depth.
    /// </summary>
    private object AddDepthMate(ISldWorks app, string assembly, string marker)
    {
        using var com = new ComScope();
        var doc = Doc(app, assembly, com);
        var asm = (AssemblyDoc)doc;
        var part = Component(asm, Fx.Part, com);
        var partB = Component(asm, Fx.PartB, com);
        double depthMm = (com.Add(part.GetModelDoc2() as ModelDoc2) is { } partDoc ? ModelReads.Dimension(partDoc, _probe) : null) * 1000
                         ?? throw new InvalidOperationException($"No {_probe} on the part's component.");
        var partBBefore = TranslationMm(partB, com);
        int markerStatus = ModelEdits.SetCustomProperty(doc, Marker, marker);

        // The probe extrude is the base block, sketched on the Front plane at the origin: its far face holds the
        // point (0, 0, ±depth), clear of every cut. Which side it went is not known, so both are tried.
        doc.ClearSelection2(true);
        double? faceZ = null;
        foreach (double z in new[] { depthMm / 1000, -depthMm / 1000 })
        {
            if (SelectPartFace(doc, part, (0, 0, z), mark: 1, com)) { faceZ = z * 1000; break; }
        }
        if (faceZ is null) throw new InvalidOperationException($"No planar face of the part passes through (0, 0, ±{depthMm} mm).");
        var partBDoc = com.Add(partB.GetModelDoc2() as ModelDoc2) ?? throw new InvalidOperationException("part-b has no document loaded.");
        string plane = ModelReads.Tree(partBDoc).FirstOrDefault(r => r.Type == "RefPlane")?.Name
                       ?? throw new InvalidOperationException("part-b has no reference plane.");
        var planeInAssembly = com.Add(partB.FeatureByName(plane)) ?? throw new InvalidOperationException($"part-b's {plane} not found in the assembly.");
        bool planeSelected = planeInAssembly.Select2(true, 1);
        var mate = com.Add(asm.AddMate5((int)swMateType_e.swMateCOINCIDENT, (int)swMateAlign_e.swMateAlignCLOSEST, false,
            0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out int mateError));
        doc.ClearSelection2(true);
        bool rebuilt = doc.EditRebuild3();
        return new
        {
            depthMm,
            faceZMm = faceZ,
            plane,
            planeSelected,
            mateMade = mate is not null,
            mateError,
            mateErrorName = ((swAddMateError_e)mateError).ToString(),
            marker = markerStatus,
            rebuilt,
            partBBefore,
            partBAfter = TranslationMm(partB, com),
            probeFaceAtMm = FaceDepthsMm(part, ProbeFaceCandidatesMm, com),
            mates = Mates(doc, com),
            whatsWrong = ModelReads.WhatsWrong(doc),
            assembly = Facts(app, assembly),
        };
    }

    /// <summary>The assembly's facts (dirty, marker), its mates with their error codes, part-b's position, and the part.</summary>
    private object AssemblyState(ISldWorks app, string assembly)
    {
        using var com = new ComScope();
        var doc = Doc(app, assembly, com);
        var asm = (AssemblyDoc)doc;
        return new
        {
            assembly = Facts(app, assembly),
            part = Facts(app, Fx.Part),
            partBMm = TranslationMm(Component(asm, Fx.PartB, com), com),
            probeFaceAtMm = FaceDepthsMm(Component(asm, Fx.Part, com), ProbeFaceCandidatesMm, com),
            mates = Mates(doc, com),
            whatsWrong = ModelReads.WhatsWrong(doc),
        };
    }

    /// <summary>The top-level component of <paramref name="asm"/> loaded from <paramref name="path"/>.</summary>
    private static Component2 Component(AssemblyDoc asm, string path, ComScope com)
    {
        Component2? found = null;
        if (com.Add(asm.GetComponents(true)) is object[] all)
        {
            foreach (var item in all)
            {
                var c = com.Add(item as Component2);
                if (found is null && c is not null && string.Equals(c.GetPathName(), path, StringComparison.OrdinalIgnoreCase)) found = c;
            }
        }
        return found ?? throw new InvalidOperationException($"No component of the assembly is loaded from {path}.");
    }

    /// <summary>Where the probe extrude's far face may be (mm, either side of the Front plane): the earlier file's depth
    /// and the replacement's.</summary>
    private double[] ProbeFaceCandidatesMm => [_probeOriginalMm, _probeOriginalMm + 10, -_probeOriginalMm, -(_probeOriginalMm + 10)];

    /// <summary>A component's origin in the assembly, millimetres.</summary>
    private static double[]? TranslationMm(Component2 component, ComScope com) =>
        com.Add(component.Transform2)?.ArrayData is double[] { Length: >= 12 } a
            ? [Math.Round(a[9] * 1000, 4), Math.Round(a[10] * 1000, 4), Math.Round(a[11] * 1000, 4)]
            : null;

    /// <summary>The mates under the assembly's MateGroup: name, type, error code (0 none) and whether it is a warning.</summary>
    private static List<string> Mates(ModelDoc2 doc, ComScope com)
    {
        var list = new List<string>();
        for (var f = com.Add(doc.FirstFeature() as Feature); f is not null; f = com.Add(f.GetNextFeature() as Feature))
        {
            if (f.GetTypeName2() != "MateGroup") continue;
            for (var m = com.Add(f.GetFirstSubFeature() as Feature); m is not null; m = com.Add(m.GetNextSubFeature() as Feature))
            {
                int code = m.GetErrorCode2(out bool warning);
                list.Add($"{m.Name} ({m.GetTypeName2()}): error {code}{(warning ? " (warning)" : "")}{MateEntities(m, com)}");
            }
        }
        return list;
    }

    /// <summary>A mate's entities as the mate holds them: component and <c>EntityParams</c> (for a plane or a planar face,
    /// a point and the normal, assembly space, metres), so a reading shows where the mate thinks its face is.</summary>
    private static string MateEntities(Feature feature, ComScope com)
    {
        if (com.Add(feature.GetSpecificFeature2()) is not Mate2 mate) return "";
        var parts = new List<string>();
        for (int i = 0; i < mate.GetMateEntityCount(); i++)
        {
            var entity = com.Add(mate.MateEntity(i));
            string? component = com.Add(entity?.ReferenceComponent)?.Name2;
            string values = entity?.EntityParams is double[] p ? string.Join(", ", p.Select(v => Math.Round(v, 6).ToString(System.Globalization.CultureInfo.InvariantCulture))) : "?";
            parts.Add($"{component}: [{values}]");
        }
        return parts.Count == 0 ? "" : $"; entities {string.Join("; ", parts)}";
    }

    /// <summary>Of the depths given (mm), those at which a planar face of the part component passes through (0, 0, z):
    /// where the probe extrude's far face is now.</summary>
    private static List<double> FaceDepthsMm(Component2 component, IEnumerable<double> depthsMm, ComScope com) =>
        depthsMm.Where(z => FindPartFace(component, (0, 0, z / 1000), com) is not null).ToList();

    /// <summary>The planar face of <paramref name="component"/>'s part that passes through <paramref name="at"/> (part
    /// coordinates, metres), or null.</summary>
    private static Face2? FindPartFace(Component2 component, (double X, double Y, double Z) at, ComScope com)
    {
        var part = com.Add(component.GetModelDoc2() as PartDoc) ?? throw new InvalidOperationException($"{component.Name2} has no part document loaded.");
        if (com.Add(part.GetBodies2((int)swBodyType_e.swSolidBody, true)) is not object[] bodies) return null;
        foreach (var body in bodies.Select(b => com.Add(b as Body2)).OfType<Body2>())
        {
            if (com.Add(body.GetFaces()) is not object[] faces) continue;
            foreach (var face in faces.Select(x => com.Add(x as Face2)).OfType<Face2>())
            {
                if (com.Add(face.GetSurface() as Surface) is not { } surface || !surface.IsPlane()) continue;
                if (face.GetClosestPointOn(at.X, at.Y, at.Z) is not double[] { Length: >= 3 } c) continue;
                double gap = Math.Sqrt(Math.Pow(c[0] - at.X, 2) + Math.Pow(c[1] - at.Y, 2) + Math.Pow(c[2] - at.Z, 2));
                if (gap <= 1e-7) return face;
            }
        }
        return null;
    }

    /// <summary>Selects (appending, with <paramref name="mark"/>) the planar face of <paramref name="component"/>'s part
    /// that passes through <paramref name="at"/> (part coordinates, metres), as the assembly sees it
    /// (<c>GetCorresponding</c>, then <c>Select4</c>; the fixtures' recipe). Returns whether one was found and selected.</summary>
    private static bool SelectPartFace(ModelDoc2 assembly, Component2 component, (double X, double Y, double Z) at, int mark, ComScope com)
    {
        if (FindPartFace(component, at, com) is not { } face || com.Add(component.GetCorresponding(face)) is not Entity inAssembly) return false;
        var selection = com.Add((SelectionMgr)assembly.SelectionManager);
        var data = com.Add((SelectData)selection.CreateSelectData());
        data.Mark = mark;
        return inAssembly.Select4(true, data);
    }

    // ---- G: a component whose own window is open and dirty, under ReloadOrReplace --------------------------

    private sealed record Release(string Name, Func<ModelDoc2, ComScope, int> Apply);

    /// <summary>The releases tried, each on a fresh set-up: the route §12.8 takes (discard), then the two whose effect
    /// on a dirty document is unknown (keep the changes; SetReadOnlyState), last in case one raises a box.</summary>
    private static Release[] Releases =>
    [
        new("reloadReadOnlyDiscard", (doc, com) => com.Add(doc.Extension).ReloadOrReplace(true, doc.GetPathName(), true, true)),
        new("reloadReadOnlyKeep", (doc, com) => com.Add(doc.Extension).ReloadOrReplace(true, doc.GetPathName(), false, true)),
        new("setReadOnlyState", (doc, _) => doc.SetReadOnlyState(true) ? 0 : -1),
    ];

    /// <summary>
    /// Per release, from a fresh set-up: the assembly open, the part opened in its own window and dirtied there (the probe
    /// at a depth neither file has, and the marker), a pre-restore SaveAs copy of it (as §12.8 takes), the release, and,
    /// if it made the part read-only, the file replaced by its other version and reloaded. Read after each call: the
    /// part (dirty, read-only, probe, marker), its windows, the assembly. Then the pre-restore copy is reopened to see
    /// that it holds the unsaved state the release discarded.
    /// </summary>
    private async Task<JsonObject> StepG()
    {
        await EnsureReplacement();
        var g = new JsonObject();
        double unsavedMm = _probeOriginalMm + 3; // neither the earlier (+0) nor the replacement (+10) file has it
        foreach (var release in Releases)
        {
            var node = new JsonObject();
            g[release.Name] = node;
            // The part first, so it has a window of its own (an OpenDoc6 of a part the assembly has already loaded only
            // answers AlreadyOpen and opens no window: the first re-run, 20261118-182523); then the assembly, which uses
            // the part already in memory as its component.
            node["opened"] = JsonLog.ToNode(await Call(app => new
            {
                part = Docs.Open(app, Fx.Part, swOpenDocOptions_e.swOpenDocOptions_Silent),
                assembly = Docs.Open(app, Fx.Assembly, swOpenDocOptions_e.swOpenDocOptions_Silent),
                windows = ModelWindows(app),
            }));
            node["dirtied"] = JsonLog.ToNode(await Call(app =>
            {
                using var com = new ComScope();
                var doc = Doc(app, Fx.Part, com);
                int dimension = ModelEdits.SetDimension(doc, _probe, unsavedMm / 1000, rebuild: true);
                int marker = ModelEdits.SetCustomProperty(doc, Marker, $"G-{release.Name}");
                return new { dimension, marker, part = Facts(app, Fx.Part), assembly = Facts(app, Fx.Assembly), windows = ModelWindows(app) };
            }));
            string copyPath = Path.Combine(Backup, $"part-own-window-{release.Name}.SLDPRT");
            RequireOwn(copyPath);
            node["preRestoreCopy"] = JsonLog.ToNode(await Own("spike 3 SaveAs copy of the dirty part before the release", app => SaveAsCopy(app, Fx.Part, copyPath)));
            var (source, expectedMm) = OtherVersion();
            node["expectedProbeMm"] = expectedMm;
            node["route"] = await ReleaseReplaceReload(release.Name, source, release.Apply);
            node["after"] = JsonLog.ToNode(await Call(app => new
            {
                part = Facts(app, Fx.Part),
                assembly = Facts(app, Fx.Assembly),
                windows = ModelWindows(app),
                assemblyRebuild = Rebuild(app, Fx.Assembly),
            }));
            await RequireClosed($"after {release.Name}");
            var reopened = await HiddenOpen.Run(Sw, log, copyPath, CallTimeout, ct);
            node["copyReopened"] = JsonLog.ToNode(await Call(app => new { reopened, facts = reopened.Ok ? Facts(app, copyPath) : null, unsavedMm }));
            await RequireClosed($"after reading the copy of {release.Name}");
            log.Event("G.result", new { release = release.Name, result = node.DeepClone() });
        }
        return g;
    }

    /// <summary>The titles of SolidWorks' document windows (<c>IFrame.ModelWindows</c>).</summary>
    private static List<string> ModelWindows(ISldWorks app)
    {
        using var com = new ComScope();
        var list = new List<string>();
        if (com.Add(app.Frame() as Frame)?.ModelWindows is not object[] windows) return list;
        foreach (var w in windows)
        {
            if (w is ModelWindow window) list.Add(window.Title);
            Snap.Release(w);
        }
        return list;
    }

    /// <summary>
    /// The reload route of DESIGN.md §12.8 on the part, a component of the open assembly: <paramref name="releaseLock"/>;
    /// then, only if that left the part read-only (P3-2: never write over a file SolidWorks has loaded writable), copy
    /// <paramref name="source"/> over its file and <c>ReloadOrReplace(false, same file, discard, force)</c>. Each call is
    /// its own STA work item and finds the part afresh: a reload may give it a new object. The part's own windows are
    /// listed after each call.
    /// </summary>
    private async Task<JsonObject> ReleaseReplaceReload(string route, string source, Func<ModelDoc2, ComScope, int> releaseLock)
    {
        var t = new JsonObject { ["route"] = route, ["source"] = source };
        var release = await Own($"spike 3 {route}: releasing the part's file", app =>
        {
            using var com = new ComScope();
            var clock = Stopwatch.StartNew();
            int code = releaseLock(Doc(app, Fx.Part, com), com);
            return new { code, codeName = ReloadCode(code), seconds = clock.Elapsed.TotalSeconds, part = Facts(app, Fx.Part), windows = ModelWindows(app) };
        });
        t["release"] = JsonLog.ToNode(release);
        if (release.part.ReadOnly != true)
        {
            t["notReplaced"] = "the release left the part writable, so its file is not written (P3-2)";
            log.Event("route.notReleased", new { route, release });
            return t;
        }
        t["copy"] = JsonLog.ToNode(await Own($"spike 3 {route}: replacing the part's file", _ =>
            FileOperation("replace", Fx.Part, () => Copy(source, Fx.Part, overwrite: true))));
        t["reload"] = JsonLog.ToNode(await Own($"spike 3 {route}: reloading the part", app =>
        {
            using var com = new ComScope();
            var ext = com.Add(Doc(app, Fx.Part, com).Extension);
            var clock = Stopwatch.StartNew();
            int code = ext.ReloadOrReplace(false, Fx.Part, true, true);
            return new { code, codeName = ReloadCode(code), seconds = clock.Elapsed.TotalSeconds, windows = ModelWindows(app) };
        }));
        return t;
    }

    private static string ReloadCode(int code) =>
        Enum.IsDefined(typeof(swComponentReloadError_e), code) ? ((swComponentReloadError_e)code).ToString() : code.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // ---- the part's file versions (steps D, F, G) ------------------------------------------------------

    private string EarlierPart => Path.Combine(Earlier, Path.GetFileName(Fx.Part));

    private string ReplacementPart => Path.Combine(Replacement, Path.GetFileName(Fx.Part));

    /// <summary>The changed part file a replace puts in (step C keeps it); made the same way when C did not run.</summary>
    private async Task EnsureReplacement()
    {
        if (File.Exists(ReplacementPart)) return;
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
        Copy(Fx.Part, ReplacementPart, overwrite: false);
        Copy(EarlierPart, Fx.Part, overwrite: true);
    }

    /// <summary>The version of the part's file to put in next: whichever of the earlier copy and the replacement the
    /// file on disk is not, with the probe depth it carries.</summary>
    private (string Source, double ProbeMm) OtherVersion() =>
        Stamp(Fx.Part).Sha256 == Stamp(EarlierPart).Sha256
            ? (ReplacementPart, _probeOriginalMm + 10)
            : (EarlierPart, _probeOriginalMm);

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

    /// <summary>The open document called <paramref name="name"/> (path or title), added to <paramref name="com"/>.</summary>
    private static ModelDoc2 Doc(ISldWorks app, string name, ComScope com) =>
        com.Add(Docs.Find(app, name))
        ?? throw new InvalidOperationException($"{name} is not open (open: {string.Join(", ", Snap.Of(app).Documents.Select(d => d.Title))}).");

    private DocFacts Facts(ISldWorks app, string name)
    {
        using var com = new ComScope();
        if (com.Add(Docs.Find(app, name)) is not { } doc) return DocFacts.Closed(name);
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

    /// <summary>Refuses any file outside this run's own fixtures folder (<c>fixtures\&lt;run&gt;\</c>, made fresh by this run),
    /// not merely under the fixtures root: the spike writes and deletes nothing else.</summary>
    private void RequireOwn(string path)
    {
        string full = Path.GetFullPath(path);
        string run = Path.GetFullPath(Fx.Folder).TrimEnd('\\') + "\\";
        if (!full.StartsWith(run, StringComparison.OrdinalIgnoreCase) || !OwnDocuments.IsOwnPath(full))
            throw new InvalidOperationException($"{path} is not under this run's fixtures folder {run}; refusing to write it.");
    }

    private void Copy(string from, string to, bool overwrite)
    {
        RequireOwn(to);
        File.Copy(from, to, overwrite);
    }

    private void Delete(string path)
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
