using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike02;

/// <summary>What one read of the test document holds: tree, stamp, the probe dimension and the marker property.</summary>
internal sealed record DocRead(string Title, IReadOnlyList<FeatureRow> Tree, DocStamp Stamp, double? ProbeMm, string? Marker);

/// <summary>How a recorded edit runs: recorded or not, with updates off (graphics and feature tree), with
/// CommandInProgress (DESIGN.md §12.3: one undo recording around one Kit.Batch).</summary>
internal sealed record Mode(string Name, bool Recorded, bool UpdatesOff, bool CommandInProgress);

/// <summary>An edit made through the API; returns what it did, for the log.</summary>
internal sealed record EditCase(string Name, Func<ModelDoc2, object?> Apply);

/// <summary>The settings a mode changed, as they were before (null: not changed).</summary>
internal sealed record Settings(bool? GraphicsUpdate, bool? FeatureTree, bool? CommandInProgress);

/// <summary>One recorded (or deliberately unrecorded) edit: the document before and after, what the recording calls
/// answered, the settings read back while changed, and any setting whose restore failed (retried afterwards).</summary>
internal sealed record Recording(
    string Name, DocRead Before, DocRead After, object? Applied, string? EditError, bool? Finished, bool Rebuilt,
    Settings Previous, Settings WhileChanged, IReadOnlyList<string> RestoreFailures);

/// <summary>
/// Spike 2 (SPEC/00 spike 2) on the ten-feature fixture part, in the SolidWorks the spike started:
/// <list type="bullet">
/// <item>Before anything: every API member that could read the undo list, from the interop and from the running
/// SolidWorks' type information (<see cref="UndoApi"/>).</item>
/// <item>R: <c>StartRecordingUndoObject</c> / <c>FinishRecordingUndoObject2</c> around five edits (a rename, a dimension
/// change, a sketch and boss, a custom property, all of them at once) in five modes (plain, updates off,
/// CommandInProgress, both, unrecorded as the control); then <c>EditUndo2(1)</c> until the part reads as before (at
/// most five), each on a freshly opened part. With the user, they also read SolidWorks' own undo list once.</item>
/// <item>U: update stamp, feature count and save flag before and after each of a list of edits, made by the API as a
/// stand-in and/or by the user (each result says which), each on a part freshly opened from disk, so the save flag is
/// seen for every edit (the first run made them in a row on one part, which stayed dirty after the first).</item>
/// <item>T: recordings open on the part and on part-b at once around a rebuilt dimension change on each (and the same
/// unrecorded, as the control); each document undone, without and then with activating it.</item>
/// <item>S: a recorded (and, as the control, an unrecorded) rebuilt dimension change followed by nothing, a rebuild, a
/// forced rebuild, a configuration switch, or a save; then undo. (The first run's rename is never undone, so it could
/// not show whether the step survived.)</item>
/// </list>
/// Every reopen and save goes through <see cref="OwnOnly"/>. Settings a mode changes are given back in the same STA work
/// item; a restore that fails is retried and, if it never succeeds, the user is warned loudly (<see cref="Restore"/>).
/// </summary>
internal sealed class Runner(Options o, JsonLog log, Sta sta, string runId, string runDir, CancellationToken ct)
{
    public const string SummaryFile = "spike02-summary.json";
    private const string Marker = "SwAgentSpike02";
    private const string SecondConfiguration = "SwAgentSpike02";
    private const string SettingsWhat = "graphics updates, the feature tree and CommandInProgress";
    private const string SettingsConsequence = "its views may stop redrawing, its feature tree may stop updating, and it may skip rebuilds.";

    private static readonly Mode[] Modes =
    [
        new("plain", true, false, false),
        new("updatesOff", true, true, false),
        new("commandInProgress", true, false, true),
        new("updatesOffAndCommandInProgress", true, true, true),
        new("unrecorded", false, false, false),
    ];

    private readonly JsonObject _summary = new() { ["runId"] = runId, ["started"] = JsonLog.Now() };
    private SwSession? _sw;
    private FixtureSet? _fx;
    private string _probe = "";
    private string _probeFeature = "";
    private double _probeMm;
    private string _renameTarget = "";
    private string _suppressTarget = "";
    private bool _userInvolved;
    private bool _handsOff = true;

    private SwSession Sw => _sw ?? throw new InvalidOperationException("SolidWorks is not running.");

    private FixtureSet Fx => _fx ?? throw new InvalidOperationException("No fixtures yet.");

    private TimeSpan CallTimeout => TimeSpan.FromMinutes(o.CallTimeoutMinutes);

    private bool UserEdits => o.Edits is EditsBy.User or EditsBy.Both;

    private bool ApiEdits => o.Edits is EditsBy.Api or EditsBy.Both;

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
            _summary["undoApi"] = await Discover();

            if (o.UserInvolved) await Introduce();
            if (o.Parts.Contains('R')) _summary["R"] = await PartR();
            if (o.Parts.Contains('U')) _summary["U"] = await PartU();
            if (o.Parts.Contains('T')) _summary["T"] = await PartT();
            if (o.Parts.Contains('S')) _summary["S"] = await PartS(); // last: its save case writes the part
            _summary["outcome"] = "completed";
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
                await AnnounceStop();
                try { await _sw.Stop(); }
                catch (Exception ex) { log.Event("sw.stopFailed", new { pid = _sw.Pid, error = ex.Message }); }
            }
            _summary["finished"] = JsonLog.Now();
            await File.WriteAllTextAsync(Path.Combine(runDir, SummaryFile), _summary.ToJsonString(new() { WriteIndented = true }), CancellationToken.None);
            log.Event("run.summary", new { file = Path.Combine(runDir, SummaryFile) });
        }
    }

    // ---- discovery ------------------------------------------------------------------------------------

    /// <summary>Opens the part, picks the features the edits use, and lists every undo-related API member.</summary>
    private async Task<JsonObject> Discover()
    {
        var opened = await Fresh(Fx.Part);
        var found = await Call(app =>
        {
            using var com = new ComScope();
            var doc = Doc(app, opened[0], com);
            var tree = ModelReads.Tree(doc);
            // By the kind the fixture made each feature as: GetTypeName2 reads "ICE" for the later extrudes and the cuts alike.
            var extrudes = Fx.PartFeatures.Where(f => f.Kind == "extrude").Select(f => f.Name).ToList();
            var cuts = Fx.PartFeatures.Where(f => f.Kind == "cut").Select(f => f.Name).ToList();
            string InTree(string? name, string what) => name is not null && tree.Any(f => f.Name == name)
                ? name
                : throw new InvalidOperationException($"The part has no {what} ({name ?? "none in the fixture"}).");
            string probeFeature = InTree(extrudes.FirstOrDefault(), "extrude");
            string probe = $"D1@{probeFeature}";
            return new
            {
                tree,
                probeFeature,
                probe,
                probeMm = (ModelReads.Dimension(doc, probe) ?? throw new InvalidOperationException($"No {probe}.")) * 1000,
                // Not the probe's feature: renaming that one would rename the probe dimension.
                renameTarget = InTree(extrudes.LastOrDefault(n => n != probeFeature), "second extrude"),
                suppressTarget = InTree(cuts.LastOrDefault(), "cut"),
                runtime = new[]
                {
                    UndoApi.Runtime(app, "ISldWorks"),
                    UndoApi.Runtime(doc, "ModelDoc2 (a part)"),
                    UndoApi.Runtime(com.Add(doc.Extension), "ModelDocExtension"),
                },
            };
        });
        (_probeFeature, _probe, _probeMm, _renameTarget, _suppressTarget) =
            (found.probeFeature, found.probe, found.probeMm, found.renameTarget, found.suppressTarget);
        var result = new JsonObject
        {
            ["interop"] = JsonLog.ToNode(UndoApi.Interop()),
            ["interop2026"] = JsonLog.ToNode(UndoApi.InteropAt(UndoApi.Redist2026)),
            ["runtime"] = JsonLog.ToNode(found.runtime),
            ["part"] = JsonLog.ToNode(new { found.tree, found.probe, found.probeMm, found.renameTarget, found.suppressTarget }),
        };
        log.Event("undoApi", result.DeepClone());
        return result;
    }

    // ---- R: recordings and EditUndo2 ----------------------------------------------------------------

    private EditCase[] Edits =>
    [
        new("rename", doc => ModelEdits.Rename(doc, _renameTarget, "SwAgentRenamed")),
        new("dimension", doc => ModelEdits.SetDimension(doc, _probe, (_probeMm + 5) / 1000, rebuild: false)),
        new("sketchAndBoss", doc => ModelEdits.AddSketchAndBoss(doc, 0, 60, 5, 10)),
        new("customProperty", doc => ModelEdits.SetCustomProperty(doc, Marker, "R")),
        new("all", doc => new
        {
            rename = ModelEdits.Rename(doc, _renameTarget, "SwAgentRenamed"),
            dimension = ModelEdits.SetDimension(doc, _probe, (_probeMm + 5) / 1000, rebuild: false),
            sketchAndBoss = ModelEdits.AddSketchAndBoss(doc, 0, 60, 5, 10),
            customProperty = ModelEdits.SetCustomProperty(doc, Marker, "R"),
        }),
    ];

    /// <summary>
    /// The recorded step of parts S and T: the probe dimension 5 mm deeper than it reads now, rebuilt. Relative, so it is
    /// still a change on a part an earlier case saved; R showed one EditUndo2 reverts it, recorded or not.
    /// </summary>
    private EditCase DimensionRebuilt => new("dimensionRebuilt", doc => ProbeDeeper(doc));

    /// <summary>The probe dimension 5 mm deeper than it reads now, rebuilt; returns SetSystemValue3's status.</summary>
    private int ProbeDeeper(ModelDoc2 doc) =>
        ModelEdits.SetDimension(doc, _probe, (ModelReads.Dimension(doc, _probe) ?? throw new InvalidOperationException($"No {_probe}.")) + 0.005, rebuild: true);

    private static Mode Plain => Modes.Single(m => m.Name == "plain");

    private static Mode Unrecorded => Modes.Single(m => m.Name == "unrecorded");

    private async Task<JsonObject> PartR()
    {
        var r = new JsonObject();
        var all = Edits.Single(e => e.Name == "all");
        if (o.UserInvolved && UserEdits)
        {
            // Once, with the user: what SolidWorks' own undo list shows for a named recording.
            await HandsOff("R-look", "The spike now opens its test part afresh and makes one recorded change through the API.");
            var opened = await Fresh(Fx.Part);
            var rec = await Record(opened[0], all, Modes[0], "SW-Agent: spike 2 look");
            _handsOff = false;
            string undoList = await UserPrompt.Answer(log, "R-undo-list",
                $"""
                In the spike's SolidWorks (PID {Sw.Pid}), the test part has one change the spike recorded as one named step.
                Click the small arrow next to the Undo button (top toolbar) to open SolidWorks' undo list. Type its entries,
                top first, separated by ";" (or "none"). Then press Esc in SolidWorks to close the list; change nothing.
                """, ct);
            var undo = await Call(app => UndoUntilBack(app, opened[0], rec.Before));
            r["look"] = JsonLog.ToNode(new { recording = rec, undoListSeenByUser = undoList, undo });
        }

        await HandsOff("R-matrix",
            $"The spike now opens, changes, undoes and closes its test part {Edits.Length * Modes.Length} times, through the API (a few minutes).");
        var scenarios = new JsonArray();
        foreach (var edit in Edits)
        {
            foreach (var mode in Modes)
            {
                var opened = await Fresh(Fx.Part);
                var rec = await Record(opened[0], edit, mode, $"SW-Agent: spike 2 {edit.Name} {mode.Name}");
                var undo = await Call(app => UndoUntilBack(app, opened[0], rec.Before));
                var node = new JsonObject
                {
                    ["edit"] = edit.Name,
                    ["mode"] = mode.Name,
                    ["changed"] = !Same(rec.Before, rec.After),
                    ["recording"] = JsonLog.ToNode(rec),
                    ["undo"] = JsonLog.ToNode(undo),
                };
                log.Event("R.scenario", node.DeepClone());
                scenarios.Add(node);
            }
        }
        r["scenarios"] = scenarios;
        return r;
    }

    /// <summary>
    /// One edit in one mode, all in one STA work item: read, start the recording, change the mode's settings, edit,
    /// give each setting back on its own, rebuild once (as Kit.Batch ends), finish the recording, read. A setting whose
    /// restore failed is retried afterwards and warned about loudly if it never comes back.
    /// </summary>
    private async Task<Recording> Record(string title, EditCase edit, Mode mode, string stepName)
    {
        try
        {
            var rec = await Call(app => RecordOnSta(app, title, edit, mode, stepName));
            if (rec.RestoreFailures.Count > 0)
            {
                log.Event("R.restoreFailed", new { title, mode = mode.Name, rec.RestoreFailures });
                // Throws RestoreFailedException (after the loud warning) if they do not come back: the run stops here.
                await Restore.Require(Sw, log, SettingsWhat, SettingsConsequence, app => RestoreSettings(app, title, rec.Previous));
            }
            return rec;
        }
        finally
        {
            PendingRestore.End(SettingsWhat);
        }
    }

    private Recording RecordOnSta(ISldWorks app, string title, EditCase edit, Mode mode, string stepName)
    {
        using var com = new ComScope();
        var doc = Doc(app, title, com);
        var ext = com.Add(doc.Extension);
        var before = Read(doc);
        if (mode.Recorded) ext.StartRecordingUndoObject();

        ModelView? view = null;
        FeatureManager? features = null;
        bool? graphics = null, tree = null, command = null;
        Settings whileChanged = new(null, null, null);
        object? applied = null;
        string? editError = null;
        var failures = new List<string>();
        PendingRestore.Begin(Sw.Pid, SettingsWhat, SettingsConsequence);
        try
        {
            if (mode.UpdatesOff)
            {
                view = com.Add(doc.ActiveView) as ModelView ?? throw new InvalidOperationException($"{title} has no active view.");
                features = com.Add(doc.FeatureManager);
                graphics = view.EnableGraphicsUpdate;
                view.EnableGraphicsUpdate = false;
                tree = features.EnableFeatureTree;
                features.EnableFeatureTree = false;
            }
            if (mode.CommandInProgress)
            {
                command = app.CommandInProgress;
                app.CommandInProgress = true;
            }
            whileChanged = new Settings(view?.EnableGraphicsUpdate, features?.EnableFeatureTree, mode.CommandInProgress ? app.CommandInProgress : null);
            try { applied = edit.Apply(doc); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { editError = $"{ex.GetType().Name}: {ex.Message}"; }
        }
        finally
        {
            // Each on its own, so one failure does not keep the others changed; a failure is retried by the caller.
            if (command is { } c) TryRestore(failures, "CommandInProgress", () => app.CommandInProgress = c, () => app.CommandInProgress == c);
            if (tree is { } t) TryRestore(failures, "EnableFeatureTree", () => features!.EnableFeatureTree = t, () => features!.EnableFeatureTree == t);
            if (graphics is { } g) TryRestore(failures, "EnableGraphicsUpdate", () => view!.EnableGraphicsUpdate = g, () => view!.EnableGraphicsUpdate == g);
        }
        // Past this point the settings are back (or their failure is in the list): an error is recorded, not thrown, so
        // the caller always sees the list and retries what failed.
        bool rebuilt = false;
        bool? finished = null;
        try
        {
            rebuilt = doc.EditRebuild3();
            finished = mode.Recorded ? ext.FinishRecordingUndoObject2(stepName, false) : null;
        }
        catch (COMException ex)
        {
            editError = (editError is null ? "" : editError + "; ") + $"rebuild or finish: 0x{ex.HResult:X8} {ex.Message}";
        }
        var after = Read(doc);
        return new Recording(stepName, before, after, applied, editError, finished, rebuilt, new Settings(graphics, tree, command), whileChanged, failures);
    }

    /// <summary>Sets a value back and reads it back; a throw or a value that did not take goes in
    /// <paramref name="failures"/>, which the caller retries.</summary>
    private static void TryRestore(List<string> failures, string what, Action restore, Func<bool> tookEffect)
    {
        try
        {
            restore();
            if (!tookEffect()) failures.Add($"{what}: set back, but reads a different value");
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException) { failures.Add($"{what}: 0x{ex.HResult:X8} {ex.Message}"); }
    }

    /// <summary>Gives back every changed setting and reads each back; throws if one did not take (retried by
    /// <see cref="Restore.WithRetry"/>).</summary>
    private static void RestoreSettings(ISldWorks app, string title, Settings previous)
    {
        if (previous.CommandInProgress is { } c)
        {
            app.CommandInProgress = c;
            if (app.CommandInProgress != c) throw new InvalidOperationException("CommandInProgress did not take.");
        }
        if (previous.GraphicsUpdate is null && previous.FeatureTree is null) return;
        using var com = new ComScope();
        var doc = Doc(app, title, com);
        if (previous.FeatureTree is { } t)
        {
            var features = com.Add(doc.FeatureManager);
            features.EnableFeatureTree = t;
            if (features.EnableFeatureTree != t) throw new InvalidOperationException("EnableFeatureTree did not take.");
        }
        if (previous.GraphicsUpdate is { } g && com.Add(doc.ActiveView) is ModelView view)
        {
            view.EnableGraphicsUpdate = g;
            if (view.EnableGraphicsUpdate != g) throw new InvalidOperationException("EnableGraphicsUpdate did not take.");
        }
    }

    /// <summary><c>EditUndo2(1)</c> until the document reads as <paramref name="before"/> (tree, probe dimension, marker),
    /// at most five times; each undo's read is kept. The active document is logged: EditUndo2 may act on it.</summary>
    private object UndoUntilBack(ISldWorks app, string title, DocRead before, int max = 5)
    {
        using var com = new ComScope();
        var doc = Doc(app, title, com);
        var steps = new List<object>();
        for (int k = 1; k <= max; k++)
        {
            string? active = (com.Add(app.ActiveDoc) as ModelDoc2)?.GetTitle();
            doc.EditUndo2(1);
            var now = Read(doc);
            bool back = Same(before, now);
            steps.Add(new { undo = k, activeDocument = active, back, diff = TreeDiff.Of(before.Tree, now.Tree), now.ProbeMm, now.Marker, now.Stamp });
            if (back) return new { undosToGetBack = (int?)k, steps };
        }
        return new { undosToGetBack = (int?)null, steps };
    }

    // ---- U: which edits move stamp, count and save flag ------------------------------------------------

    private async Task<JsonObject> PartU()
    {
        var u = new JsonObject();
        if (ApiEdits)
        {
            await HandsOff("U-api", "The spike now opens its test part afresh for each of a series of edits through the API.");
            string suppressed = await SuppressedVariant();
            u["suppressedVariant"] = suppressed;
            var results = new JsonArray();
            foreach (var (edit, fromSuppressed) in ApiStandIns())
            {
                // A fresh, clean part per edit: the save flag of each edit is seen on its own.
                var opened = await Fresh(fromSuppressed ? suppressed : Fx.Part);
                var result = await Call(app =>
                {
                    using var com = new ComScope();
                    var doc = Doc(app, opened[0], com);
                    var before = Read(doc);
                    object? applied;
                    string? error = null;
                    try { applied = edit.Apply(doc); }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException) { applied = null; error = ex.Message; }
                    return Moved(edit.Name, "api", before, Read(doc), new { file = Path.GetFileName(fromSuppressed ? suppressed : Fx.Part), applied, error });
                });
                log.Event("U.edit", result);
                results.Add(JsonLog.ToNode(result));
            }
            u["api"] = results;
        }
        if (UserEdits)
        {
            await HandsOff("U-user", "The spike now opens its test part afresh for each of your edits.");
            // The suppressed copy only when "unsuppress" is among the edits asked for.
            string? suppressed = UserEditSteps().Any(s => s.FromSuppressed && o.UserEdits?.Contains(s.Name) != false) ? await SuppressedVariant() : null;
            _handsOff = false;
            var results = new JsonArray();
            foreach (var (name, instructions, fromSuppressed) in UserEditSteps().Where(s => o.UserEdits?.Contains(s.Name) != false))
            {
                var opened = await Fresh(fromSuppressed ? suppressed! : Fx.Part);
                var before = await Call(app => ReadByTitle(app, opened[0]));
                string report = await UserPrompt.Step(log, $"U-{name}",
                    $"""
                    In the spike's SolidWorks (PID {Sw.Pid}), on {opened[0]} (just opened afresh): {instructions}
                    Do not save. After your answer the spike closes this part without saving and opens it afresh for the
                    next edit; keep your hands off SolidWorks until the next prompt.
                    """, askWhatYouSaw: true, ct);
                // After a dimension change without a rebuild: did the model update by itself (the user's eyes; the API
                // reads the dimension value, not the geometry)?
                string? updatedByItself = name == "dimensionWithoutRebuild"
                    ? await UserPrompt.Answer(log, $"U-{name}-updated",
                        "After you clicked the green check in the Modify box (and before anything else), did the model change shape by itself: did the block get deeper? Type yes, no or not sure (and anything else you noticed, such as a rebuild symbol).", ct)
                    : null;
                var after = await Call(app => ReadByTitle(app, opened[0]));
                var result = Moved(name, "user", before, after, new { file = Path.GetFileName(fromSuppressed ? suppressed! : Fx.Part), report, updatedByItself });
                log.Event("U.edit", result);
                results.Add(JsonLog.ToNode(result));
            }
            if (o.UserEdits?.Contains(Options.UndoAfterSave) == true) results.Add(await UndoAfterSave());
            u["user"] = results;
            if (o.UserEdits is null) u["undoListSeenByUser"] = await UserPrompt.Answer(log, "U-undo-list",
                """
                Click the small arrow next to the Undo button to open SolidWorks' undo list. Type its entries, top first,
                separated by ";" (or "none"). Then press Esc in SolidWorks; change nothing.
                """, ct);
        }
        return u;
    }

    /// <summary>
    /// A copy of the test part with the cut <see cref="_suppressTarget"/> suppressed, saved once as
    /// <c>part-suppressed.SLDPRT</c> in the fixtures folder (SaveAs copy, so the test part itself stays untouched): the
    /// clean starting point for "unsuppress", which on the test part itself would need a suppress first and so start
    /// dirty.
    /// </summary>
    private async Task<string> SuppressedVariant()
    {
        string path = Path.Combine(Fx.Folder, "part-suppressed.SLDPRT");
        if (File.Exists(path)) return path;
        var opened = await Fresh(Fx.Part);
        var made = await Own("spike 2 saving a copy of its test part with a cut suppressed", app =>
        {
            using var com = new ComScope();
            var doc = Doc(app, opened[0], com);
            bool suppressed = ModelEdits.Suppress(doc, _suppressTarget, suppress: true);
            int errors = 0, warnings = 0;
            bool ok = com.Add(doc.Extension).SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)(swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent), null, null, ref errors, ref warnings);
            return new { path, suppressed, ok, errors, warnings, exists = File.Exists(path) };
        });
        log.Event("U.suppressedVariant", made);
        return File.Exists(path) ? path : throw new InvalidOperationException($"The suppressed copy {path} was not written.");
    }

    /// <summary>One read for the save-then-undo step: the document, its file on disk, and SolidWorks' running command.</summary>
    private sealed record SaveUndoRead(string Label, DocRead Doc, bool RenamedByUser, DateTime? FileWriteUtc, long? FileBytes, object? RunningCommand);

    /// <summary>The name the user types in the save-then-undo step.</summary>
    private const string UserRename = "UserRenamed";

    /// <summary>
    /// P2-4, by hand: on a copy of the test part (so the test part itself is never saved), the user renames a feature
    /// (F2), saves (Ctrl+S), then presses Ctrl+Z once. Stamp, feature count, save flag, the feature names, the file's
    /// write time and size, and GetRunningCommandInfo are read before, after the rename, after the save and after the
    /// undo (one prompt each, so the spike reads between them); then two questions: did the name go back, and did
    /// SolidWorks show any message.
    /// </summary>
    private async Task<JsonObject> UndoAfterSave()
    {
        string path = await UndoAfterSaveCopy();
        var opened = await Fresh(path);
        string title = opened[0];
        var reads = new List<SaveUndoRead>();
        async Task<SaveUndoRead> ReadNow(string label)
        {
            var read = await Call(app =>
            {
                using var com = new ComScope();
                var doc = Read(Doc(app, title, com));
                object running;
                try
                {
                    app.GetRunningCommandInfo(out int commandId, out string pmTitle, out bool isUiActive);
                    running = new { commandId, pmTitle, isUiActive };
                }
                catch (COMException ex) { running = $"0x{ex.HResult:X8} {ex.Message}"; }
                var file = new FileInfo(path);
                return new SaveUndoRead(label, doc, doc.Tree.Any(f => f.Name == UserRename),
                    file.Exists ? file.LastWriteTimeUtc : null, file.Exists ? file.Length : null, running);
            });
            log.Event("U.undoAfterSave.read", read);
            reads.Add(read);
            return read;
        }

        var before = await ReadNow("before");
        await UserPrompt.Step(log, "U-undoAfterSave-rename",
            $"""
            In the spike's SolidWorks (PID {Sw.Pid}), on {title} (just opened afresh; it is a copy of the test part, made
            for this step, and you will save it):
              1. In the feature tree on the left, click the name {_renameTarget} once, so it is highlighted.
              2. Press F2. The name turns into a small text box.
              3. Type {UserRename} and press Enter.
            Then come back here and press Enter (nothing else in SolidWorks yet).
            """, askWhatYouSaw: false, ct);
        var renamed = await ReadNow("afterRename");
        await UserPrompt.Step(log, "U-undoAfterSave-save",
            """
            Now save:
              1. Click once on an empty spot of the background in the big graphics area (not on the model). This only puts
                 SolidWorks in front.
              2. Press Ctrl+S.
            If SolidWorks shows a box, remember what it says (you will be asked), then click the button that goes on with
            saving (Save, Yes or OK). Then come back here and press Enter.
            """, askWhatYouSaw: false, ct);
        var saved = await ReadNow("afterSave");
        await UserPrompt.Step(log, "U-undoAfterSave-undo",
            """
            Now undo, once:
              1. Click once on an empty spot of the background in the graphics area again (not on the model).
              2. Press Ctrl+Z one time only.
            Then come back here and press Enter.
            """, askWhatYouSaw: false, ct);
        var undone = await ReadNow("afterUndo");
        string nameBack = await UserPrompt.Answer(log, "U-undoAfterSave-name",
            $"Look at the feature tree in SolidWorks: after your Ctrl+Z, is the feature called {_renameTarget} again, or still {UserRename}? Type back, still, or what you see.", ct);
        string message = await UserPrompt.Answer(log, "U-undoAfterSave-message",
            "Did SolidWorks show any message or box at any point (at the rename, the save, or the Ctrl+Z)? Type what it said, or none.", ct);
        var result = Moved(Options.UndoAfterSave, "user", saved.Doc, undone.Doc, new
        {
            file = Path.GetFileName(path),
            renameTarget = _renameTarget,
            userName = UserRename,
            renameSeen = renamed.RenamedByUser,
            fileWrittenBySave = saved.FileWriteUtc != renamed.FileWriteUtc || saved.FileBytes != renamed.FileBytes,
            nameBackAfterUndo = !undone.RenamedByUser && undone.Doc.Tree.Any(f => f.Name == _renameTarget),
            fileWrittenByUndo = undone.FileWriteUtc != saved.FileWriteUtc || undone.FileBytes != saved.FileBytes,
            undoDiff = TreeDiff.Of(saved.Doc.Tree, undone.Doc.Tree),
            steps = reads.Select(r => new { r.Label, r.Doc.Stamp, r.RenamedByUser, r.FileWriteUtc, r.FileBytes, r.RunningCommand }),
            reads,
            nameBackSeenByUser = nameBack,
            messagesSeenByUser = message,
            beforeStamp = before.Doc.Stamp,
        });
        log.Event("U.edit", result);
        return JsonLog.ToNode(result) as JsonObject ?? throw new InvalidOperationException("The undoAfterSave result is not an object.");
    }

    /// <summary>A plain SaveAs copy of the test part, <c>part-undo-after-save.SLDPRT</c>, made once: the user saves this
    /// one in the save-then-undo step, so the test part the other steps reopen is never written.</summary>
    private async Task<string> UndoAfterSaveCopy()
    {
        string path = Path.Combine(Fx.Folder, "part-undo-after-save.SLDPRT");
        if (File.Exists(path)) return path;
        var opened = await Fresh(Fx.Part);
        var made = await Own("spike 2 saving a copy of its test part for the save-then-undo step", app =>
        {
            using var com = new ComScope();
            var doc = Doc(app, opened[0], com);
            int errors = 0, warnings = 0;
            bool ok = com.Add(doc.Extension).SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)(swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent), null, null, ref errors, ref warnings);
            return new { path, ok, errors, warnings, exists = File.Exists(path) };
        });
        log.Event("U.undoAfterSaveCopy", made);
        return File.Exists(path) ? path : throw new InvalidOperationException($"The copy {path} was not written.");
    }

    /// <summary>The API's stand-ins for the user's edits; each runs on a freshly opened part (the suppressed copy for
    /// "unsuppress").</summary>
    private IEnumerable<(EditCase Edit, bool FromSuppressed)> ApiStandIns() =>
    [
        (new("nothing", _ => null), false),
        (new("rename", doc => ModelEdits.Rename(doc, _renameTarget, "SwAgentRenamedU")), false),
        (new("customProperty", doc => ModelEdits.SetCustomProperty(doc, Marker, "U")), false),
        (new("suppress", doc => ModelEdits.Suppress(doc, _suppressTarget, suppress: true)), false),
        (new("unsuppress", doc => ModelEdits.Suppress(doc, _suppressTarget, suppress: false)), true),
        (new("dimensionWithoutRebuild", doc => ModelEdits.SetDimension(doc, _probe, (_probeMm + 5) / 1000, rebuild: false)), false),
        (new("dimensionWithRebuild", doc => ModelEdits.SetDimension(doc, _probe, (_probeMm + 5) / 1000, rebuild: true)), false),
        (new("editRebuild3", doc => doc.EditRebuild3()), false),
        (new("forceRebuild3", doc => doc.ForceRebuild3(false)), false),
        (new("addSketch", doc => ModelEdits.AddSketch(doc, 0, -60, 5)), false),
        (new("selectPlane", doc =>
        {
            using var com = new ComScope();
            var plane = com.Add(doc.FirstFeature() as Feature);
            while (plane is not null && plane.GetTypeName2() != "RefPlane") plane = com.Add(plane.GetNextFeature() as Feature);
            return plane?.Select2(false, 0);
        }), false),
        (new("clearSelection", doc =>
        {
            doc.ClearSelection2(true);
            return true;
        }), false),
        (new("rotateView", doc =>
        {
            using var com = new ComScope();
            if (com.Add(doc.ActiveView) is not ModelView view) return "no active view";
            view.RotateAboutCenter(0.3, 0.2);
            return true;
        }), false),
    ];

    private (string Name, string Instructions, bool FromSuppressed)[] UserEditSteps() =>
    [
        ("nothing", "Look at the model for a moment; change nothing.", false),
        ("rotateView", "Rotate the view: drag with the middle mouse button (or press the arrow keys with the model selected).", false),
        ("select", "Click one face of the model to select it, then press Esc to clear the selection.", false),
        ("rename", "In the FeatureManager tree, select a feature (not the first extrude), press F2, type a new name, press Enter.", false),
        ("customProperty", "File > Properties..., Custom tab: add a property named UserTest with the value 1; OK.", false),
        ("suppress", $"Right-click {_suppressTarget} in the tree and choose Suppress (the down-arrow icon).", false),
        ("unsuppress", $"{_suppressTarget} is suppressed in this copy (greyed in the tree): right-click it and choose Unsuppress (the up-arrow icon).", true),
        ("dimensionWithoutRebuild", DimensionSteps(rebuild: false), false),
        ("dimensionWithRebuild", DimensionSteps(rebuild: true), false),
        ("addSketch", "Select Front Plane in the tree, click Sketch, draw a circle anywhere, then exit the sketch (the icon at the top right of the view).", false),
        ("rebuild", "Press Ctrl+Q (forced rebuild).", false),
    ];

    /// <summary>
    /// The user's dimension edit through SolidWorks' small Modify box, not the PropertyManager: the probe (the first
    /// extrude's depth) to 30 mm, then (with <paramref name="rebuild"/>) Ctrl+B. Written for SolidWorks 2026, for someone
    /// who earlier ended up in Edit Feature because the dimensions did not show: double-click the feature's name in the
    /// tree (or the block in the view) shows them; the Annotations folder's Show Feature Dimensions is the fallback;
    /// how to leave the PropertyManager if they land there anyway.
    /// </summary>
    private string DimensionSteps(bool rebuild) =>
        $"""
        change the depth of {_probeFeature} (the rectangular block, now {_probeMm:0.##} mm deep) to 30 mm, using the small
        Modify box:
          1. In the feature tree on the left, double-click the name {_probeFeature} (two quick clicks on the name).
             Its dimensions appear as numbers on the model in the big graphics area: 50 and 30 (the block's width and
             height) and {_probeMm:0.##} (its depth). If the name turns into a text box instead (that is rename), press Esc and
             double-click it again, faster. If no numbers appear: double-click right on the block's front face in the
             graphics area. If still none: right-click the Annotations folder near the top of the tree and click
             Show Feature Dimensions.
          2. In the graphics area, double-click the number {_probeMm:0.##}. A small box called Modify opens next to it, with
             the number already highlighted.
          3. Type 30 (it replaces the highlighted number).
          4. Click the green check mark in that small Modify box.
        {(rebuild
            ? "  5. Then press Ctrl+B (rebuild)."
            : "  Do NOT press Ctrl+B, do NOT click the Rebuild (traffic light) button, and do NOT use Edit Feature: just the\n  green check, then stop.")}
        If instead a panel opened on the left, titled {_probeFeature} or Boss-Extrude, with a green check and a red X at
        its top, you are in Edit Feature by mistake: click the red X at the top of that panel (it leaves without
        changes), then start again at step 1.
        """;

    private static object Moved(string edit, string by, DocRead before, DocRead after, object detail) => new
    {
        edit,
        by,
        stampMoved = before.Stamp.UpdateStamp != after.Stamp.UpdateStamp,
        featureCountMoved = before.Stamp.FeatureCount != after.Stamp.FeatureCount,
        saveFlagMoved = before.Stamp.Dirty != after.Stamp.Dirty,
        probeMmBefore = before.ProbeMm,
        probeMmAfter = after.ProbeMm,
        treeDiff = TreeDiff.Of(before.Tree, after.Tree),
        before = before.Stamp,
        after = after.Stamp,
        detail,
    };

    // ---- T: two documents at once ------------------------------------------------------------------------

    /// <summary>
    /// Per mode (recorded, and unrecorded as the control), two cases, each on a freshly opened pair (part, then part-b,
    /// so part-b is the active one) with a rebuilt dimension change made on both, inside recordings open on both at once
    /// in the recorded mode: undo the part (not active) first, then part-b; or part-b (active) first, then the part.
    /// Every undo reads both documents before and after, so a result says which document the undo actually changed
    /// (EditUndo2 may act on the active document, whatever it is called on).
    /// </summary>
    private async Task<JsonObject> PartT()
    {
        await HandsOff("T", "The spike now opens its test part and part-b afresh, four times, and changes both at once.");
        var t = new JsonObject();
        foreach (var mode in new[] { Plain, Unrecorded })
        {
            foreach (var (label, targetIndex) in new[] { ("undoNotActiveFirst", 0), ("undoActiveFirst", 1) })
            {
                var opened = await Fresh(Fx.Part, Fx.PartB);
                var recorded = await Call(app => RecordBoth(app, opened[0], opened[1], mode.Recorded));
                string first = opened[targetIndex], second = opened[1 - targetIndex];
                var (firstBefore, secondBefore) = targetIndex == 0 ? (recorded.BeforeA, recorded.BeforeB) : (recorded.BeforeB, recorded.BeforeA);
                var node = new JsonObject
                {
                    ["mode"] = mode.Name,
                    ["first"] = first,
                    ["second"] = second,
                    ["recorded"] = JsonLog.ToNode(recorded),
                    ["undoFirst"] = JsonLog.ToNode(await Call(app => UndoOne(app, first, second, firstBefore, secondBefore))),
                    ["undoSecond"] = JsonLog.ToNode(await Call(app => UndoOne(app, second, first, secondBefore, firstBefore))),
                };
                log.Event("T.result", new { mode = mode.Name, label, result = node.DeepClone() });
                t[$"{mode.Name}.{label}"] = node;
            }
        }
        return t;
    }

    private sealed record TwoRecorded(
        bool Recorded, DocRead BeforeA, DocRead BeforeB, int SetA, int SetB, bool? FinishedA, bool? FinishedB, DocRead AfterA, DocRead AfterB, string? Active);

    /// <summary>Interleaved: both recordings open before either edit, both edits before either finish (no recording
    /// at all when <paramref name="recorded"/> is false).</summary>
    private TwoRecorded RecordBoth(ISldWorks app, string a, string b, bool recorded)
    {
        using var com = new ComScope();
        var docA = Doc(app, a, com);
        var docB = Doc(app, b, com);
        var extA = com.Add(docA.Extension);
        var extB = com.Add(docB.Extension);
        var beforeA = Read(docA);
        var beforeB = Read(docB);
        if (recorded)
        {
            extA.StartRecordingUndoObject();
            extB.StartRecordingUndoObject();
        }
        int setA = ProbeDeeper(docA);
        int setB = ProbeDeeper(docB);
        bool? finishedA = recorded ? extA.FinishRecordingUndoObject2("SW-Agent: spike 2 two documents A", false) : null;
        bool? finishedB = recorded ? extB.FinishRecordingUndoObject2("SW-Agent: spike 2 two documents B", false) : null;
        return new TwoRecorded(recorded, beforeA, beforeB, setA, setB, finishedA, finishedB, Read(docA), Read(docB),
            (com.Add(app.ActiveDoc) as ModelDoc2)?.GetTitle());
    }

    /// <summary>
    /// EditUndo2(1) on <paramref name="target"/> without activating it; if that did not change the target, activate it
    /// (ActivateDoc3) and undo once more. Every undo records, for both documents, whether it changed them and whether
    /// they are back to their state before the recordings, and which document was active.
    /// </summary>
    private object UndoOne(ISldWorks app, string target, string other, DocRead targetBefore, DocRead otherBefore)
    {
        using var com = new ComScope();
        var doc = Doc(app, target, com);
        object Once(string how)
        {
            string? active = (com.Add(app.ActiveDoc) as ModelDoc2)?.GetTitle();
            var t0 = ReadByTitle(app, target);
            var o0 = ReadByTitle(app, other);
            doc.EditUndo2(1);
            var t1 = ReadByTitle(app, target);
            var o1 = ReadByTitle(app, other);
            return new
            {
                how,
                activeDocument = active,
                targetChanged = !Same(t0, t1),
                targetBack = Same(targetBefore, t1),
                otherChanged = !Same(o0, o1),
                otherBack = Same(otherBefore, o1),
                targetDiff = TreeDiff.Of(t0.Tree, t1.Tree),
                otherDiff = TreeDiff.Of(o0.Tree, o1.Tree),
            };
        }

        var withoutActivating = Once("without activating");
        if (Same(targetBefore, ReadByTitle(app, target))) return new { withoutActivating };
        int errors = 0;
        com.Add(app.ActivateDoc3(target, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors));
        return new { withoutActivating, activateErrors = errors, afterActivating = Once("after ActivateDoc3") };
    }

    // ---- S: save, rebuild, configuration switch after a recorded step ---------------------------------------

    private static readonly string[] SOperations = ["none", "editRebuild3", "forceRebuild3", "configurationSwitch", "save"];

    /// <summary>
    /// Per operation (nothing, the control; EditRebuild3; ForceRebuild3; a switch to a second configuration and back; a
    /// save, last since it writes the part) and per mode (recorded, and unrecorded as the control): a freshly opened part,
    /// the rebuilt dimension change, the operation, then EditUndo2(1) until the part reads as before. "Does the operation
    /// clear the undo stack" reads as: the control gets back in one undo, the operation's case does not.
    /// </summary>
    private async Task<JsonObject> PartS()
    {
        await HandsOff("S", "The spike now opens its test part afresh ten times, changes it, then rebuilds, switches configuration, or saves the part.");
        var s = new JsonObject();
        foreach (var (op, mode) in SOperations.SelectMany(op => new[] { (op, Plain), (op, Unrecorded) }))
        {
            var opened = await Fresh(Fx.Part);
            string title = opened[0];
            object? prepared = null;
            if (op == "configurationSwitch")
            {
                prepared = await Call(app =>
                {
                    using var com = new ComScope();
                    var doc = Doc(app, title, com);
                    string original = ModelReads.Stamp(doc).Configuration ?? "";
                    com.Add(doc.AddConfiguration3(SecondConfiguration, "", "", 0));
                    bool back = doc.ShowConfiguration2(original);
                    return new { original, added = SecondConfiguration, backToOriginal = back, active = ModelReads.Stamp(doc).Configuration };
                });
            }
            var rec = await Record(title, DimensionRebuilt, mode, $"SW-Agent: spike 2 before {op}");
            object? did = op switch
            {
                "none" => null,
                "editRebuild3" => await Call(app =>
                {
                    using var com = new ComScope();
                    return Doc(app, title, com).EditRebuild3();
                }),
                "forceRebuild3" => await Call(app =>
                {
                    using var com = new ComScope();
                    return Doc(app, title, com).ForceRebuild3(false);
                }),
                "configurationSwitch" => await Call(app =>
                {
                    using var com = new ComScope();
                    var doc = Doc(app, title, com);
                    string original = ModelReads.Stamp(doc).Configuration ?? "";
                    bool away = doc.ShowConfiguration2(SecondConfiguration);
                    string? there = ModelReads.Stamp(doc).Configuration;
                    // GOTCHAS §23: the return is False when the configuration is already active; the name read back counts.
                    bool back = doc.ShowConfiguration2(original);
                    return new { away, there, back, active = ModelReads.Stamp(doc).Configuration };
                }),
                _ => await Own("spike 2 saving its test part after a recorded step", app =>
                {
                    using var com = new ComScope();
                    var doc = Doc(app, title, com);
                    int errors = 0, warnings = 0;
                    bool ok = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
                    return new { ok, errors, warnings, dirty = doc.GetSaveFlag() };
                }),
            };
            var afterOp = await Call(app => ReadByTitle(app, title));
            var undo = await Call(app => UndoUntilBack(app, title, rec.Before));
            var node = new JsonObject
            {
                ["mode"] = mode.Name,
                ["prepared"] = JsonLog.ToNode(prepared),
                ["recording"] = JsonLog.ToNode(rec),
                ["operation"] = JsonLog.ToNode(did),
                ["afterOperation"] = JsonLog.ToNode(afterOp),
                ["undo"] = JsonLog.ToNode(undo),
            };
            log.Event("S.result", new { op, mode = mode.Name, result = node.DeepClone() });
            s[$"{op}.{mode.Name}"] = node;
        }
        return s;
    }

    // ---- the user ------------------------------------------------------------------------------------------

    private async Task Introduce()
    {
        _userInvolved = true;
        _handsOff = false;
        await UserPrompt.Step(log, "intro",
            $"""
            The spike's SolidWorks {(int)o.Version} is running, minimised: PID {Sw.Pid}. Bring it up yourself from the
            taskbar (the spike never moves the mouse or the focus). If more than one SolidWorks button is in the taskbar,
            this one is the SolidWorks {(int)o.Version} started last. Open nothing in it yourself; the spike opens its
            own test part:
              {Fx.Part}
            """, askWhatYouSaw: false, ct);
    }

    /// <summary>Before the spike works in its SolidWorks after the user has: says what it will do, waits for Enter,
    /// and asks for hands off until it asks again. Nothing when the user is not involved or already asked.</summary>
    private async Task HandsOff(string what, string text)
    {
        if (!_userInvolved || _handsOff) return;
        await UserPrompt.Step(log, what,
            text + "\nIt closes the open test documents without saving first. Please keep your hands off SolidWorks until the spike asks for you again.",
            askWhatYouSaw: false, ct);
        _handsOff = true;
    }

    private async Task AnnounceStop()
    {
        if (!_userInvolved || _sw is null || _sw.HasExited) return;
        if (ct.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync($"Stopping: the spike now closes its SolidWorks (PID {_sw.Pid}) without saving its test files.");
            return;
        }
        try
        {
            await UserPrompt.Step(log, "stop",
                $"The spike is done with its SolidWorks (PID {_sw.Pid}) and will close it now, discarding any change to its " +
                "test files. If you opened a file of your own in it, save and close it first.", askWhatYouSaw: false, ct);
        }
        catch (OperationCanceledException) { /* Ctrl+C at the prompt: close anyway, as asked */ }
        catch (EndOfStreamException)
        {
            // Nobody can answer. Stop closes only the spike's own documents and asks about anything else.
            await Console.Error.WriteLineAsync($"The terminal's input ended: the spike closes its SolidWorks (PID {_sw.Pid}) without the announcement.");
        }
    }

    // ---- SolidWorks work --------------------------------------------------------------------------------------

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

    /// <summary>Closes every test document without saving, then opens <paramref name="paths"/> visibly (silent), so each
    /// scenario starts from the files on disk with an empty undo list. Returns the titles, in order.</summary>
    private async Task<IReadOnlyList<string>> Fresh(params string[] paths) =>
        await Own("spike 2 reopening its test documents", app =>
        {
            var left = OwnOnly.CloseUnder(app, Fx.Folder);
            if (left.Count > 0) throw new InvalidOperationException($"Could not close {string.Join(", ", left)}.");
            var titles = new List<string>();
            foreach (var path in paths)
            {
                var opened = Docs.Open(app, path, swOpenDocOptions_e.swOpenDocOptions_Silent);
                if (!opened.Ok || opened.Title is null) throw new InvalidOperationException($"Could not open {path} (errors {opened.Errors}, warnings {opened.Warnings}).");
                titles.Add(opened.Title);
            }
            return (IReadOnlyList<string>)titles;
        });

    private static ModelDoc2 Doc(ISldWorks app, string title, ComScope com) =>
        com.Add(Docs.Find(app, title)) ?? throw new InvalidOperationException($"{title} is not open.");

    private DocRead Read(ModelDoc2 doc)
    {
        double? probe = ModelReads.Dimension(doc, _probe);
        return new DocRead(doc.GetTitle(), ModelReads.Tree(doc), ModelReads.Stamp(doc), probe * 1000, ModelReads.CustomProperty(doc, Marker));
    }

    private DocRead ReadByTitle(ISldWorks app, string title)
    {
        using var com = new ComScope();
        return Read(Doc(app, title, com));
    }

    private static bool Same(DocRead a, DocRead b) =>
        TreeDiff.Of(a.Tree, b.Tree).Same
        && (a.ProbeMm, b.ProbeMm) switch
        {
            (null, null) => true,
            ({ } x, { } y) => Math.Abs(x - y) < 1e-6,
            _ => false,
        }
        && a.Marker == b.Marker;
}
