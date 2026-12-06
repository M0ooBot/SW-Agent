using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The act of an unrestricted snippet (SPEC/11 §7.2 to §7.4). Before the snippet: a best-effort live copy of every document with
/// unsaved changes and a plain copy of the saved files (§7.3 items 1 and 2), named in <c>copies.json</c> before the act boundary.
/// During it: notifications from every open document, and the save veto for dirty documents that are not targets. After it: the
/// inventory and health compared with the baseline, <c>DocumentVisible</c> and the working directory restored, and a receipt that
/// names what the snippet saved, closed, opened or dirtied and which copy holds each earlier state. Nothing is restored
/// automatically.
/// </summary>
internal sealed class UnrestrictedSnippetAct(UnrestrictedSnippetActRequest request, AttachedInstance instance, DataRoot data,
    FrameInputHold hold, Action<ChangeBoundary> boundary, Func<ModelDoc2?, ScriptParams, JsonNode?> execute,
    Func<Exception, bool> lost, Action<JobFinding> report, CancellationToken cancel)
{
    private readonly ISldWorks _app = (ISldWorks)instance.App;

    /// <summary>What the result says about the floor rules raw COM can bypass (SPEC/11 §7.4).</summary>
    internal const string FloorScope = "The data-root, path-identity and foreign-instance rules were checked on the declared targets and " +
        "output folder only. Documents the snippet opened or wrote by path were not checked.";

    private UnrestrictedSnippetPlan Plan => request.Plan;

    internal JsonObject Run()
    {
        RequireHolding();
        RequireTargets();
        using var work = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        var before = Session.Capture(_app, report, cancel);
        var copies = TakeCopies(work.Path, before);
        AtomicFile.Write(Path.Combine(work.Path, UnrestrictedCopies.FileName), copies.ToUtf8(), flushToDisk: true);
        foreach (var failed in copies.Live.Where(copy => copy.Copy is null))
            report(new("liveCopyFailed", failed.Path.Length != 0 ? failed.Path : "doc:" + failed.Title, failed.Error ?? "The live copy failed."));
        foreach (var failed in copies.DiskFailures)
            report(new("diskCopyFailed", "(saved file)", failed));
        RequireHolding();

        var declared = Plan.OpenTargets.Select(target => target.DocumentRef).ToHashSet(StringComparer.Ordinal);
        var veto = before.Documents.Where(document => document.State.Dirty && !declared.Contains(document.State.DocumentRef))
            .Select(document => document.State.DocumentRef).ToHashSet(StringComparer.Ordinal);
        string? scriptError = null;
        var cancelled = false;
        JsonNode? result = null;
        Session after;
        UnrestrictedEvents.Notice[] notices;
        bool overflowed;
        var unobserved = new List<string>();
        using (var open = new OpenModels(AgentDocuments.OpenDocuments(_app)))
        {
            boundary(ChangeBoundary.Acting);
            using (var events = UnrestrictedEvents.Subscribe(_app, open.Documents, veto,
                (state, error) => unobserved.Add($"{Display(state)}: {error.Message}")))
            {
                using (var document = Document(open.Documents))
                {
                    try { result = execute(document?.Model, Parameters()); }
#pragma warning disable CA1031 // The snippet's own failure is its result; the act still reports what changed and which copies exist.
                    catch (Exception error) when (!lost(error))
#pragma warning restore CA1031
                    {
                        cancelled = error is OperationCanceledException && cancel.IsCancellationRequested;
                        scriptError = cancelled ? "The snippet was cancelled." : Diagnose(error);
                        if (ComErrors.IsServerFault(error))
                            report(new(JobFinding.ServerFault, "", JobErrors.ServerFaultMessage));
                    }
                }
                boundary(ChangeBoundary.Verifying);
                after = Session.Capture(_app, report, CancellationToken.None);
                notices = events.Notices;
                overflowed = events.Overflowed;
            }
        }
        foreach (var gap in unobserved)
            report(new("notificationsUnavailable", "(document)", gap));
        var restored = RestoreSession(before, after);
        return Receipt(work.Path, before, after, copies, notices, overflowed, veto, declared, result, scriptError, cancelled, restored, unobserved);
    }

    private void RequireTargets()
    {
        if (Plan.Request.Instance != new InstanceRef(instance.Pid, instance.Started))
            throw SafetyRules.Attach(new IOException("The SolidWorks instance changed after preflight."), SafetyRules.PlumbingAttachmentChanged);
        var open = AgentDocuments.Inventory(_app).Select(document => document.DocumentRef).ToHashSet(StringComparer.Ordinal);
        if (Plan.OpenTargets.Any(target => !open.Contains(target.DocumentRef)))
            throw SafetyRules.Attach(new IOException("A declared target closed after preflight. Submit a fresh request."), SafetyRules.PlumbingScopeDrift);
    }

    private void RequireHolding()
    {
        cancel.ThrowIfCancellationRequested();
        if (!hold.IsHolding)
            throw new IOException("SolidWorks input was released before the unrestricted snippet ran. Nothing was run.");
    }

    // ctx.Document: the first target when it is open, else the active document when no target was declared (SPEC/11 §7.2 item 3).
    private AgentDocument? Document(IReadOnlyList<AgentDocument> open)
    {
        string? wanted;
        if (Plan.Request.Targets.Length != 0)
            wanted = Plan.OpenTargets.FirstOrDefault(target => Matches(target, Plan.Request.Targets[0]))?.DocumentRef;
        else
        {
            var active = _app.ActiveDoc;
            try { wanted = active is ModelDoc2 model ? AgentDocuments.Observe(_app, model).DocumentRef : null; }
            finally { ComObjects.Release(active); }
        }
        if (wanted is null)
            return null;
        // A separate wrapper of the same model, so disposing ctx.Document leaves the subscriptions' wrappers alone.
        return AgentDocuments.Resolve(_app, wanted);
    }

    private static bool Matches(AgentDocumentState state, string target) =>
        target.StartsWith(AgentDocuments.ReferencePrefix, StringComparison.Ordinal) ? state.DocumentRef == target :
        target.StartsWith("doc:", StringComparison.OrdinalIgnoreCase) ? string.Equals(state.Title, target[4..], StringComparison.OrdinalIgnoreCase) :
        state.Path.Length != 0 && PathIdentity.Comparer.Equals(state.Path, WritePreflight.Resolve(target));

    private ScriptParams Parameters()
    {
        using var json = JsonDocument.Parse(Plan.Request.Params.ToJsonString());
        var parameters = new Dictionary<string, object?>(SnippetRequest.ParseParameters(json.RootElement), StringComparer.Ordinal)
        {
            ["targets"] = Array.AsReadOnly([.. Plan.Request.Targets.Select(Resolved)]),
        };
        if (Plan.Request.OutputFolder is { } output)
            parameters["output"] = output;
        return new ScriptParams(parameters);

        string Resolved(string target) =>
            Plan.OpenTargets.FirstOrDefault(state => Matches(state, target)) is { } open
                ? open.Path.Length != 0 ? open.Path : "doc:" + open.Title
                : WritePreflight.Resolve(target);
    }

    private static string Diagnose(Exception error) =>
        SnippetWireLimits.Clip($"{error.GetType().Name}: {error.Message}", SnippetWireLimits.DetailLength);

    private static string Display(AgentDocumentState state) => state.Path.Length != 0 ? state.Path : "doc:" + state.Title;

    private UnrestrictedCopies TakeCopies(string root, Session before)
    {
        var live = new List<UnrestrictedLiveCopy>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var open = new OpenModels(AgentDocuments.OpenDocuments(_app)))
        {
            foreach (var document in open.Documents.Where(document => document.State.Dirty))
            {
                RequireHolding();
                var folder = Path.Combine(root, UnrestrictedCopies.LiveFolder);
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, UniqueLeaf(used, LiveLeaf(document.State)));
                live.Add(SaveCopy(document, path));
            }
        }

        // Every open document's saved file and every declared closed target; above 2 GB only targets and dirty documents.
        var targets = Plan.OpenTargets.Where(target => target.Path.Length != 0).Select(target => target.Path)
            .Concat(Plan.ClosedTargets).ToHashSet(PathIdentity.Comparer);
        var dirty = before.Documents.Where(document => document.State.Dirty && document.State.Path.Length != 0)
            .Select(document => document.State.Path).ToHashSet(PathIdentity.Comparer);
        var files = before.Documents.Where(document => document.State.Path.Length != 0).Select(document => document.State.Path)
            .Concat(targets).Distinct(PathIdentity.Comparer).Where(File.Exists).ToArray();
        var limited = files.Sum(file => new FileInfo(file).Length) > UnrestrictedCopies.DiskLimitBytes;
        if (limited)
            files = [.. files.Where(file => targets.Contains(file) || dirty.Contains(file))];
        var disk = new List<UnrestrictedDiskCopy>();
        var failures = new List<string>();
        var diskFolder = Path.Combine(root, UnrestrictedCopies.DiskFolder);
        used.Clear();
        foreach (var file in files)
        {
            cancel.ThrowIfCancellationRequested();
            Directory.CreateDirectory(diskFolder);
            var copy = Path.Combine(diskFolder, UniqueLeaf(used, Path.GetFileName(file)));
            try { disk.Add(CopyFile(file, copy, targets.Contains(file))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{file}: {error.Message}");
            }
        }
        return new(request.ChangeId, [.. live], [.. disk], limited, [.. failures]);
    }

    // The checkpoint's copy step without its comparison (SPEC/11 §7.3 item 1): splines, configurations and assemblies included.
    private static UnrestrictedLiveCopy SaveCopy(AgentDocument document, string path)
    {
        var state = document.State;
        var extension = document.Model.Extension;
        try
        {
            int errors = 0, warnings = 0;
            const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
            var saved = extension.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings);
            if (saved && errors == 0 && File.Exists(path))
                return new(state.DocumentRef, state.Title, state.Path, path);
            return new(state.DocumentRef, state.Title, state.Path, null,
                string.Create(CultureInfo.InvariantCulture, $"SolidWorks did not save the copy (errors {errors}, warnings {warnings})."));
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            return new(state.DocumentRef, state.Title, state.Path, null, error.Message);
        }
        finally { ComObjects.Release(extension); }
    }

    private static UnrestrictedDiskCopy CopyFile(string source, string copy, bool target)
    {
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
        using var stream = File.OpenRead(copy);
        var length = stream.Length;
        return new(source, copy, length, Convert.ToHexStringLower(SHA256.HashData(stream)), target);
    }

    private static string LiveLeaf(AgentDocumentState state)
    {
        if (state.Path.Length != 0)
            return Path.GetFileName(state.Path);
        var title = string.Concat(state.Title.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)).Trim();
        return (title.Length == 0 ? "untitled" : title) + (state.Type switch
        {
            (int)swDocumentTypes_e.swDocASSEMBLY => ".SLDASM",
            (int)swDocumentTypes_e.swDocDRAWING => ".SLDDRW",
            _ => ".SLDPRT",
        });
    }

    private static string UniqueLeaf(HashSet<string> used, string leaf)
    {
        var candidate = leaf;
        for (var index = 2; !used.Add(candidate); index++)
            candidate = string.Create(CultureInfo.InvariantCulture, $"{index}-{leaf}");
        return candidate;
    }

    // Raw OpenDoc calls bypass the hidden-open journal, so the defaults they change are put back here (SPEC/11 §7.3 item 3).
    private (bool Visibility, bool WorkingDirectory) RestoreSession(Session before, Session after)
    {
        var visibility = false;
        for (var index = 0; index < Session.VisibilityTypes.Length; index++)
        {
            if (before.VisibleDefaults[index] == after.VisibleDefaults[index])
                continue;
            _app.DocumentVisible(before.VisibleDefaults[index], (int)Session.VisibilityTypes[index]);
            visibility = true;
        }
        var directory = false;
        if (!string.Equals(before.WorkingDirectory, after.WorkingDirectory, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(before.WorkingDirectory))
            directory = _app.SetCurrentWorkingDirectory(before.WorkingDirectory);
        return (visibility, directory);
    }

    private JsonObject Receipt(string backup, Session before, Session after, UnrestrictedCopies copies,
        UnrestrictedEvents.Notice[] notices, bool overflowed, HashSet<string> veto, HashSet<string> declared,
        JsonNode? result, string? scriptError, bool cancelled, (bool Visibility, bool WorkingDirectory) restored, List<string> unobserved)
    {
        var was = before.Documents.ToDictionary(document => document.State.DocumentRef, StringComparer.Ordinal);
        var now = after.Documents.ToDictionary(document => document.State.DocumentRef, StringComparer.Ordinal);
        var live = copies.Live.ToDictionary(copy => copy.DocumentRef, StringComparer.Ordinal);
        var disk = copies.Disk.ToDictionary(copy => copy.Source, PathIdentity.Comparer);
        var noticed = notices.ToLookup(notice => notice.DocumentRef, StringComparer.Ordinal);

        var saved = new JsonArray();
        var closed = new JsonArray();
        var dirtied = new JsonArray();
        var changed = new JsonArray();
        var breached = new JsonArray();
        var vetoed = new JsonArray();
        var healthChanges = new JsonArray();
        foreach (var (reference, document) in was)
        {
            var state = document.State;
            var current = now.GetValueOrDefault(reference);
            var savedNotices = noticed[reference].Where(notice => notice.Kind == UnrestrictedEvents.Saved).ToArray();
            var clearedFlag = current is not null && state.Dirty && !current.State.Dirty;
            if (savedNotices.Length != 0 || clearedFlag)
            {
                saved.Add(Row(state, EarlierState(state)));
                if (veto.Contains(reference))
                    breached.Add(Breach(state, SafetyRules.FloorSaveWritesBystanders,
                        "A save of this document's unsaved changes got past the veto. Its earlier saved file and unsaved state are in the copies named here."));
            }
            if (current is null)
            {
                closed.Add(Row(state, EarlierState(state)));
                if (state.Dirty && !declared.Contains(reference))
                    breached.Add(Breach(state, SafetyRules.FloorAskDiscardUnsaved,
                        "The snippet closed this document with unsaved changes, which SolidWorks discarded. Open the live copy to recover them."));
                continue;
            }
            if (!state.Dirty && current.State.Dirty)
                dirtied.Add(Row(current.State, null));
            if (current.State.Stamp != state.Stamp || noticed[reference].Any(notice => notice.Kind == UnrestrictedEvents.Modified) ||
                current.State.Configuration != state.Configuration || current.State.Visible != state.Visible)
                changed.Add(Changes(state, current.State));
            if (HealthChanges(document.Health, current.Health) is { Count: > 0 } health)
            {
                var row = Row(current.State, null);
                row["changes"] = health;
                healthChanges.Add(row);
                report(new("healthChanged", Display(current.State), string.Join("; ", health.Select(item => item!.GetValue<string>()))));
            }
        }
        foreach (var notice in notices.Where(notice => notice.Kind is UnrestrictedEvents.SaveVetoed or UnrestrictedEvents.SaveAsVetoed))
        {
            var state = was.GetValueOrDefault(notice.DocumentRef)?.State;
            var row = new JsonObject
            {
                ["documentRef"] = notice.DocumentRef,
                ["title"] = notice.Title,
                ["path"] = state?.Path,
                ["call"] = notice.Kind == UnrestrictedEvents.SaveVetoed ? "save" : "save-as",
                ["fileName"] = notice.FileName,
                ["at"] = notice.At.ToString("O", CultureInfo.InvariantCulture),
                ["ruleId"] = SafetyRules.FloorSaveWritesBystanders,
                ["stillUnsaved"] = now.GetValueOrDefault(notice.DocumentRef)?.State.Dirty,
                ["reason"] = "The document had unsaved changes before the job and is not a declared target. Declare it in targets to let the snippet save it.",
            };
            vetoed.Add(row);
        }
        var opened = new JsonArray([.. after.Documents.Where(document => !was.ContainsKey(document.State.DocumentRef))
            .Select(document => (JsonNode?)Row(document.State, null))]);

        var findings = SessionDifferences(before, after).ToArray();
        foreach (var finding in findings)
            report(new("sessionChanged", "(session)", finding));
        var receipt = new JsonObject
        {
            ["changeId"] = request.ChangeId,
            ["planHash"] = request.PlanHash,
            ["route"] = UnrestrictedSnippetRequest.Route,
            ["revision"] = Plan.Revision,
            ["stage"] = scriptError is null ? "verified" : "script-failed",
            ["result"] = result?.DeepClone(),
            ["recoveryLevel"] = copies.RecoveryLevel,
            ["verificationLevel"] = "reduced",
            ["skippedComparisons"] = new JsonArray("model content", "file content", "documents opened by path"),
            ["backupDir"] = backup,
            ["copies"] = copies.ToJson(),
            ["documents"] = new JsonObject
            {
                ["saved"] = saved,
                ["closed"] = closed,
                ["opened"] = opened,
                ["dirtied"] = dirtied,
                ["changed"] = changed,
            },
            ["vetoedSaves"] = vetoed,
            ["floorBreached"] = breached,
            ["healthChanges"] = healthChanges,
            ["sessionChanges"] = new JsonArray([.. findings.Select(finding => (JsonNode?)JsonValue.Create(finding))]),
            ["restored"] = new JsonObject { ["documentVisible"] = restored.Visibility, ["workingDirectory"] = restored.WorkingDirectory },
            ["observation"] = new JsonObject
            {
                ["notificationsOverflowed"] = overflowed,
                ["unobservedDocuments"] = new JsonArray([.. unobserved.Select(item => (JsonNode?)JsonValue.Create(item))]),
            },
            ["floorScope"] = FloorScope,
        };
        if (scriptError is not null)
            receipt["scriptError"] = new JsonObject { ["message"] = scriptError, ["cancelled"] = cancelled };
        return receipt;

        JsonObject? EarlierState(AgentDocumentState state)
        {
            var copy = new JsonObject();
            if (live.GetValueOrDefault(state.DocumentRef) is { Copy: { } livePath })
                copy["liveCopy"] = livePath;
            if (state.Path.Length != 0 && disk.GetValueOrDefault(state.Path) is { } file)
                copy["diskCopy"] = file.Copy;
            return copy.Count == 0 ? null : copy;
        }

        JsonObject Breach(AgentDocumentState state, string rule, string message)
        {
            var row = Row(state, EarlierState(state));
            row["ruleId"] = rule;
            row["message"] = message;
            report(new("floorBreached", Display(state), $"{rule}: {message}"));
            return row;
        }
    }

    private static JsonObject Row(AgentDocumentState state, JsonObject? earlier)
    {
        var row = new JsonObject
        {
            ["documentRef"] = state.DocumentRef,
            ["title"] = state.Title,
            ["path"] = state.Path.Length != 0 ? state.Path : null,
        };
        if (earlier is not null)
            row["earlierState"] = earlier;
        return row;
    }

    private static JsonObject Changes(AgentDocumentState before, AgentDocumentState after)
    {
        var row = Row(after, null);
        row["stamp"] = new JsonArray(before.Stamp, after.Stamp);
        if (before.Dirty != after.Dirty)
            row["dirty"] = new JsonArray(before.Dirty, after.Dirty);
        if (before.Configuration != after.Configuration)
            row["configuration"] = new JsonArray(before.Configuration, after.Configuration);
        if (before.Visible != after.Visible)
            row["visible"] = new JsonArray(before.Visible, after.Visible);
        return row;
    }

    // SPEC/11 §6.4 item 4: only a change fails the health check; a rollback bar or error the user already had is kept as it was.
    private static JsonArray? HealthChanges(DocHealthInfo? before, DocHealthInfo? after)
    {
        if (before is null || after is null)
            return null;
        var changes = new JsonArray();
        if (before.InSketchEdit != true && after.InSketchEdit == true)
            changes.Add("left in sketch edit");
        if (before.RolledBack != after.RolledBack && after.RolledBack is not null)
            changes.Add(after.RolledBack == true ? "rollback bar moved above the last feature" : "rollback bar moved to the end");
        var errorsBefore = before.RebuildIssues.Count(issue => !issue.Warning);
        var errorsAfter = after.RebuildIssues.Count(issue => !issue.Warning);
        if (errorsAfter > errorsBefore)
            changes.Add(string.Create(CultureInfo.InvariantCulture, $"rebuild errors {errorsBefore} to {errorsAfter}"));
        return changes;
    }

    private static IEnumerable<string> SessionDifferences(Session before, Session after)
    {
        if (before.Active != after.Active)
            yield return "The active document changed.";
        if (before.Selections != after.Selections)
            yield return string.Create(CultureInfo.InvariantCulture, $"The selection count changed from {before.Selections} to {after.Selections}.");
        if (!before.VisibleDefaults.SequenceEqual(after.VisibleDefaults))
            yield return "DocumentVisible defaults changed; SW-Agent put them back.";
        if (!string.Equals(before.WorkingDirectory, after.WorkingDirectory, StringComparison.OrdinalIgnoreCase))
            yield return "The working directory changed; SW-Agent put it back.";
    }

    /// <summary>Holds every open document's model for the length of the job, and releases them.</summary>
    private sealed class OpenModels(AgentDocument[] documents) : IDisposable
    {
        internal IReadOnlyList<AgentDocument> Documents => documents;

        public void Dispose()
        {
            foreach (var document in documents)
                document.Dispose();
        }
    }

    /// <summary>The session as SPEC/11 §6.1 item 4 and §7.3 item 3 observe it: every open document, the UI and two app defaults.</summary>
    internal sealed record Session(SessionDocument[] Documents, string? Active, int Selections, bool[] VisibleDefaults, string WorkingDirectory)
    {
        internal static readonly swDocumentTypes_e[] VisibilityTypes =
            [swDocumentTypes_e.swDocPART, swDocumentTypes_e.swDocASSEMBLY, swDocumentTypes_e.swDocDRAWING];

        internal static Session Capture(ISldWorks app, Action<JobFinding> report, CancellationToken cancel)
        {
            var documents = new List<SessionDocument>();
            foreach (var document in AgentDocuments.OpenDocuments(app))
            {
                using (document)
                {
                    DocHealthInfo? health = null;
                    try { health = KitReader.HealthOf(document.Model, cancel); }
                    catch (System.Runtime.InteropServices.COMException error)
                    {
                        report(new("healthUnavailable", Display(document.State), error.Message));
                    }
                    documents.Add(new(document.State, health));
                }
            }
            string? active = null;
            var selections = 0;
            var model = app.ActiveDoc as ModelDoc2;
            try
            {
                if (model is not null)
                {
                    active = AgentDocuments.Observe(app, model).DocumentRef;
                    var manager = model.SelectionManager as SelectionMgr;
                    try { selections = manager?.GetSelectedObjectCount2(-1) ?? 0; }
                    finally { ComObjects.Release(manager); }
                }
            }
            finally { ComObjects.Release(model); }
            return new([.. documents], active, selections, [.. VisibilityTypes.Select(type => app.GetDocumentVisible((int)type))],
                app.GetCurrentWorkingDirectory() ?? "");
        }
    }

    internal sealed record SessionDocument(AgentDocumentState State, DocHealthInfo? Health);
}
