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
using SwAgent.Core.Timing;
using SwAgent.Host.Journal;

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
    IWriteInputHold hold, Action<ChangeBoundary> boundary, Func<ModelDoc2?, ScriptParams, JsonNode?> execute,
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
        using (JobMeasurements.Phase("recheck"))
            RequireTargets();
        using (JobMeasurements.Phase("backup"))
            UnrestrictedCopyRetention.Prune(data, request.ChangeId, report);
        using var work = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        Session before;
        OutputListing.Snapshot? outputBefore;
        using (JobMeasurements.Phase("snapshot"))
        {
            before = Session.Capture(_app, report, cancel);
            outputBefore = OutputListing.Read(Plan.Request.OutputFolder, cancel);
        }
        UnrestrictedCopies copies;
        using (JobMeasurements.Phase("backup"))
        {
            copies = TakeCopies(work.Path, before, outputBefore);
            AtomicFile.Write(Path.Combine(work.Path, UnrestrictedCopies.FileName), copies.ToUtf8(), flushToDisk: true);
        }
        foreach (var failed in copies.Live.Where(copy => copy.Copy is null))
            report(new("liveCopyFailed", failed.Path.Length != 0 ? failed.Path : "doc:" + failed.Title, failed.Error ?? "The live copy failed."));
        foreach (var failed in copies.DiskFailures)
            report(new("diskCopyFailed", "(saved file)", failed));
        if (copies.DiskSkipped is { } skipped)
            report(new("diskCopySkipped", "(backup volume)", skipped));
        RequireHolding();

        var declared = Plan.OpenTargets.Select(target => target.DocumentRef).ToHashSet(StringComparer.Ordinal);
        var veto = before.Documents.Where(document => document.State.Dirty && !declared.Contains(document.State.DocumentRef))
            .Select(document => document.State.DocumentRef).ToHashSet(StringComparer.Ordinal);
        var targetPaths = DeclaredPaths();
        string? scriptError = null;
        var cancelled = false;
        JsonNode? result = null;
        Session? after = null;
        UnrestrictedEvents.Notice[] notices = [];
        var overflowed = false;
        var unobserved = new List<string>();
        var restored = (Visibility: false, WorkingDirectory: false);
        try
        {
            using var open = new OpenModels(AgentDocuments.OpenDocuments(_app));
            boundary(ChangeBoundary.Acting);
            var events = UnrestrictedEvents.Subscribe(_app, open.Documents, veto, file => RefusesOverwrite(file, targetPaths),
                (display, error) =>
                {
                    lock (unobserved)
                        unobserved.Add($"{display}: {error.Message}");
                });
            try
            {
                using (var document = Document(open.Documents))
                {
                    try
                    {
                        var parameters = Parameters();
                        result = JobCommandScope.Snippet(() => execute(document?.Model, parameters));
                    }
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
                using (JobMeasurements.Phase("snapshotDiff"))
                    after = CaptureAfter();
            }
            finally
            {
                notices = events.Notices;
                overflowed = events.Overflowed;
                // Never throws: a release refused off the STA, or by a closed document, is reported, not raised over the job's error.
                events.Dispose();
                foreach (var failure in events.ReleaseFailures)
                    report(new("notificationsReleaseFailed", "(document)", failure));
            }
        }
        finally
        {
            using (JobMeasurements.Phase("restoreSession"))
                restored = RestoreSession(before);
        }
        string[] gaps;
        lock (unobserved)
            gaps = [.. unobserved];
        foreach (var gap in gaps)
            report(new("notificationsUnavailable", "(document)", gap));
        using var reporting = JobMeasurements.Phase("report");
        var outputAfter = OutputListing.Read(Plan.Request.OutputFolder, CancellationToken.None);
        return Receipt(request, work.Path, before, after, copies, notices, overflowed, veto, declared, result, scriptError, cancelled,
            restored, gaps, OutputListing.Compare(copies, outputAfter), report);
    }

    // The declared targets' paths, the only existing files a save-as may replace (floor.overwrite-undeclared).
    private HashSet<string> DeclaredPaths() =>
        Plan.OpenTargets.Where(target => target.Path.Length != 0).Select(target => target.Path).Concat(Plan.ClosedTargets)
            .ToHashSet(PathIdentity.Comparer);

    // Runs on a COM RPC thread from the save-as notification: file system only, never SolidWorks.
    internal static bool RefusesOverwrite(string file, IReadOnlySet<string> declared)
    {
        try
        {
            var full = Path.GetFullPath(file);
            return File.Exists(full) && !declared.Contains(full);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The after-check (SPEC/11 §7.3 item 4): retried once, then without the health reads; a session that still cannot be read
    // leaves a receipt built from the notifications alone.
    private Session? CaptureAfter()
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try { return Session.Capture(_app, report, CancellationToken.None, health: attempt < 3); }
#pragma warning disable CA1031 // A failed after-check must still leave a receipt: the notices name saves, vetoes and closes.
            catch (Exception error) when (!lost(error))
#pragma warning restore CA1031
            {
                report(new(attempt < 3 ? "afterCheckRetried" : "afterCheckFailed", "(session)", $"{error.GetType().Name}: {error.Message}"));
            }
        }
        return null;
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

    private UnrestrictedCopies TakeCopies(string root, Session before, OutputListing.Snapshot? output)
    {
        // Live copies first (§7.3 item 1). Their size is unknown until SolidWorks writes them: the saved files stand in for it,
        // checked like every backup route's (twice the expected size free on the backup volume).
        var live = new List<UnrestrictedLiveCopy>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirtyDocuments = before.Documents.Where(document => document.State.Dirty).ToArray();
        var liveSkipped = NoRoom(root, dirtyDocuments.Sum(document => SizeOf(document.State.Path)), "live copies");
        using (var open = new OpenModels(AgentDocuments.OpenDocuments(_app)))
        {
            foreach (var document in open.Documents.Where(document => document.State.Dirty))
            {
                RequireHolding();
                if (liveSkipped is not null)
                {
                    live.Add(new(document.State.DocumentRef, document.State.Title, document.State.Path, null, liveSkipped, document.State.Type));
                    continue;
                }
                var folder = Path.Combine(root, UnrestrictedCopies.LiveFolder);
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, UniqueLeaf(used, LiveLeaf(document.State)));
                live.Add(SaveCopy(document, path));
            }
        }
        live = [.. live.Select(Repoint)];

        // Every open document's saved file, every declared closed target and every file already in the output folder; above
        // 2 GB only targets, dirty documents and output files; nothing when the backup volume lacks room.
        var targets = Plan.OpenTargets.Where(target => target.Path.Length != 0).Select(target => target.Path)
            .Concat(Plan.ClosedTargets).ToHashSet(PathIdentity.Comparer);
        var dirty = dirtyDocuments.Where(document => document.State.Path.Length != 0)
            .Select(document => document.State.Path).ToHashSet(PathIdentity.Comparer);
        var outputs = output?.Files.Select(file => Path.Combine(output.Folder, file.RelativePath)).ToHashSet(PathIdentity.Comparer) ?? [];
        var files = before.Documents.Where(document => document.State.Path.Length != 0).Select(document => document.State.Path)
            .Concat(targets).Concat(outputs).Distinct(PathIdentity.Comparer).Where(File.Exists).ToArray();
        var limited = files.Sum(SizeOf) > UnrestrictedCopies.DiskLimitBytes;
        if (limited)
            files = [.. files.Where(file => targets.Contains(file) || dirty.Contains(file) || outputs.Contains(file))];
        var diskSkipped = NoRoom(root, files.Sum(SizeOf), "disk copies");
        if (diskSkipped is not null)
            files = [];
        var disk = new List<UnrestrictedDiskCopy>();
        var failures = new List<string>();
        var diskFolder = Path.Combine(root, UnrestrictedCopies.DiskFolder);
        used.Clear();
        foreach (var file in files)
        {
            cancel.ThrowIfCancellationRequested();
            Directory.CreateDirectory(diskFolder);
            var copy = Path.Combine(diskFolder, UniqueLeaf(used, Path.GetFileName(file)));
            try { disk.Add(CopyFile(file, copy, targets.Contains(file), outputs.Contains(file))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{file}: {error.Message}");
            }
        }
        return new(request.ChangeId, [.. live], [.. disk], limited, [.. failures], liveSkipped, diskSkipped, output?.Files, output?.Truncated ?? false);

        // An assembly or drawing copy still names the original files; point it at the live copies of the documents it references
        // that had unsaved changes too, so opening the copy shows the unsaved state of the whole set (§7.3 item 1).
        UnrestrictedLiveCopy Repoint(UnrestrictedLiveCopy copy)
        {
            if (copy.Copy is not { } path || copy.Type is not ((int)swDocumentTypes_e.swDocASSEMBLY or (int)swDocumentTypes_e.swDocDRAWING))
                return copy;
            var copied = live.Where(other => other.Copy is not null && other.Path.Length != 0 && !ReferenceEquals(other, copy))
                .ToDictionary(other => other.Path, other => other.Copy!, PathIdentity.Comparer);
            var references = new List<UnrestrictedCopyReference>();
            foreach (var referenced in References(path))
            {
                if (!copied.TryGetValue(referenced, out var target))
                    continue;
                bool repointed;
                try { repointed = _app.ReplaceReferencedDocument(path, referenced, target); }
                catch (System.Runtime.InteropServices.COMException error)
                {
                    report(new("liveCopyReference", path, $"{referenced}: {error.Message}"));
                    repointed = false;
                }
                references.Add(new(referenced, target, repointed));
            }
            return references.Count == 0 ? copy : copy with { References = [.. references] };
        }
    }

    // The files a closed copy references, as SolidWorks reads them from the file (pairs of name and path).
    private string[] References(string copy)
    {
        object? found;
        try { found = _app.GetDocumentDependencies2(copy, false, false, false); }
        catch (System.Runtime.InteropServices.COMException error)
        {
            report(new("liveCopyReference", copy, error.Message));
            return [];
        }
        return found is object[] items
            ? [.. items.OfType<string>().Where(item => item.Contains('\\', StringComparison.Ordinal)).Select(WritePreflight.Resolve)]
            : [];
    }

    // Twice the expected size free on the backup volume, like the other backup routes (WritePreflight.RequireBackupCapability).
    internal static string? NoRoom(string root, long bytes, string what)
    {
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return $"The free space of the backup volume could not be read, so no {what} were taken: {error.Message}";
        }
        return bytes > free / 2
            ? string.Create(CultureInfo.InvariantCulture,
                $"The backup volume has {free / (1024 * 1024)} MB free, less than twice the {bytes / (1024 * 1024)} MB expected, so no {what} were taken.")
            : null;
    }

    // A file that vanished or cannot be read counts as empty; the copy itself reports it.
    internal static long SizeOf(string path)
    {
        if (path.Length == 0)
            return 0;
        try { return new FileInfo(path).Length; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return 0;
        }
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
                return new(state.DocumentRef, state.Title, state.Path, path, Type: state.Type);
            return new(state.DocumentRef, state.Title, state.Path, null,
                string.Create(CultureInfo.InvariantCulture, $"SolidWorks did not save the copy (errors {errors}, warnings {warnings})."), state.Type);
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            return new(state.DocumentRef, state.Title, state.Path, null, error.Message, state.Type);
        }
        finally { ComObjects.Release(extension); }
    }

    private static UnrestrictedDiskCopy CopyFile(string source, string copy, bool target, bool inOutput)
    {
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
        using var stream = File.OpenRead(copy);
        var length = stream.Length;
        return new(source, copy, length, Convert.ToHexStringLower(SHA256.HashData(stream)), target, inOutput);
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

    // Raw OpenDoc calls bypass the hidden-open journal, so the defaults they change are put back here (SPEC/11 §7.3 item 3). Runs
    // in a finally block: it reads the current values itself and never throws over the job's own exception.
    private (bool Visibility, bool WorkingDirectory) RestoreSession(Session before)
    {
        var visibility = false;
        var directory = false;
        try
        {
            for (var index = 0; index < Session.VisibilityTypes.Length; index++)
            {
                var type = (int)Session.VisibilityTypes[index];
                if (_app.GetDocumentVisible(type) == before.VisibleDefaults[index])
                    continue;
                _app.DocumentVisible(before.VisibleDefaults[index], type);
                visibility = true;
            }
            if (!string.IsNullOrEmpty(before.WorkingDirectory) &&
                !string.Equals(before.WorkingDirectory, _app.GetCurrentWorkingDirectory(), StringComparison.OrdinalIgnoreCase))
                directory = _app.SetCurrentWorkingDirectory(before.WorkingDirectory);
        }
#pragma warning disable CA1031 // Behind a lost connection or the snippet's exception, the restore is reported, never thrown.
        catch (Exception error)
#pragma warning restore CA1031
        {
            report(new("sessionRestoreFailed", "(session)", $"{error.GetType().Name}: {error.Message}"));
        }
        return (visibility, directory);
    }

    /// <summary>
    /// The receipt (SPEC/11 §7.3 item 4): what the snippet saved, closed, opened or dirtied, the vetoed saves and the floor
    /// breaches, each with the copy that holds the earlier state. Without an after-check (<paramref name="after"/> null) it is
    /// built from the notifications alone: saves, vetoes and closes are still reported, dirtied and changed documents are not.
    /// </summary>
    internal static JsonObject Receipt(UnrestrictedSnippetActRequest request, string backup, Session before, Session? after,
        UnrestrictedCopies copies, UnrestrictedEvents.Notice[] notices, bool overflowed, IReadOnlySet<string> veto, IReadOnlySet<string> declared,
        JsonNode? result, string? scriptError, bool cancelled, (bool Visibility, bool WorkingDirectory) restored, IReadOnlyList<string> unobserved,
        OutputListing.Changes output, Action<JobFinding> report)
    {
        var was = before.Documents.ToDictionary(document => document.State.DocumentRef, StringComparer.Ordinal);
        var now = after?.Documents.ToDictionary(document => document.State.DocumentRef, StringComparer.Ordinal);
        var live = copies.Live.ToDictionary(copy => copy.DocumentRef, StringComparer.Ordinal);
        var disk = copies.Disk.ToDictionary(copy => copy.Source, PathIdentity.Comparer);
        var noticed = notices.ToLookup(notice => notice.DocumentRef, StringComparer.Ordinal);

        var saved = new JsonArray();
        var savedOrDiscarded = new JsonArray();
        var wroteCopies = new JsonArray();
        var closed = new JsonArray();
        var dirtied = new JsonArray();
        var changed = new JsonArray();
        var breached = new JsonArray();
        var vetoed = new JsonArray();
        var healthChanges = new JsonArray();
        var warnings = new JsonArray();
        foreach (var (reference, document) in was)
        {
            var state = document.State;
            var own = noticed[reference].ToArray();
            var current = now?.GetValueOrDefault(reference);
            var isClosed = now is not null ? current is null : own.Any(notice => notice.Kind == UnrestrictedEvents.Closed);
            var saves = own.Where(notice => notice.Kind is UnrestrictedEvents.Saved or UnrestrictedEvents.SavedAs).ToArray();
            foreach (var copy in own.Where(notice => notice.Kind == UnrestrictedEvents.WroteCopy))
            {
                var row = Row(state, null);
                row["fileName"] = copy.FileName;
                wroteCopies.Add(row);
            }
            if (saves.Length != 0)
            {
                var row = Row(state, EarlierState(state));
                if (saves.LastOrDefault(notice => notice.Kind == UnrestrictedEvents.SavedAs) is { FileName: { } renamed })
                    row["savedAs"] = renamed;
                saved.Add(row);
                if (veto.Contains(reference))
                    breached.Add(Breach(state, SafetyRules.FloorSaveWritesBystanders,
                        "A save of this document's unsaved changes got past the veto. Its earlier saved file and unsaved state are in the copies named here."));
            }
            else if (current is not null && state.Dirty && !current.State.Dirty)
            {
                // The flag cleared with no save notice: a save SolidWorks did not report, or a reload that discarded the changes.
                savedOrDiscarded.Add(Row(state, EarlierState(state)));
                if (veto.Contains(reference))
                    breached.Add(Breach(state, SafetyRules.FloorAskDiscardUnsaved,
                        "This document's unsaved changes were saved or discarded without a save notice. Its earlier saved file and unsaved state are in the copies named here."));
            }
            if (isClosed)
            {
                closed.Add(Row(state, EarlierState(state)));
                if (state.Dirty && !declared.Contains(reference))
                    breached.Add(Breach(state, SafetyRules.FloorAskDiscardUnsaved,
                        "The snippet closed this document with unsaved changes, which SolidWorks discarded. Open the live copy to recover them."));
                continue;
            }
            if (current is null)
                continue;
            if (!state.Dirty && current.State.Dirty)
                dirtied.Add(Row(current.State, null));
            if (current.State.Stamp != state.Stamp || own.Any(notice => notice.Kind == UnrestrictedEvents.Modified) ||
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
        foreach (var notice in notices.Where(notice => notice.Kind is UnrestrictedEvents.SaveVetoed or UnrestrictedEvents.SaveAsVetoed or
            UnrestrictedEvents.OverwriteVetoed))
        {
            var state = was.GetValueOrDefault(notice.DocumentRef)?.State;
            var overwrite = notice.Kind == UnrestrictedEvents.OverwriteVetoed;
            vetoed.Add(new JsonObject
            {
                ["documentRef"] = notice.DocumentRef,
                ["title"] = notice.Title,
                ["path"] = state?.Path is { Length: > 0 } path ? path : null,
                ["call"] = notice.Kind == UnrestrictedEvents.SaveVetoed ? "save" : "save-as",
                ["fileName"] = notice.FileName,
                ["at"] = notice.At.ToString("O", CultureInfo.InvariantCulture),
                ["ruleId"] = overwrite ? SafetyRules.FloorOverwriteUndeclared : SafetyRules.FloorSaveWritesBystanders,
                ["stillUnsaved"] = overwrite ? null : now?.GetValueOrDefault(notice.DocumentRef)?.State.Dirty,
                ["reason"] = overwrite
                    ? "The destination is an existing file that is not a declared target. Declare it in targets to let the snippet replace it."
                    : "The document had unsaved changes before the job and is not a declared target. Declare it in targets to let the snippet save it.",
            });
        }
        foreach (var file in output.Replaced.Concat(output.Removed))
        {
            var row = new JsonObject
            {
                ["path"] = file.Path,
                ["change"] = output.Removed.Contains(file) ? "removed" : "replaced",
                ["ruleId"] = SafetyRules.FloorOverwriteUndeclared,
                ["message"] = "An existing file in the output folder was replaced or removed without being declared. Its earlier content is in the disk copy named here.",
            };
            if (file.DiskCopy is { } copy)
                row["earlierState"] = new JsonObject { ["diskCopy"] = copy };
            breached.Add(row);
            report(new("floorBreached", file.Path, $"{SafetyRules.FloorOverwriteUndeclared}: the output folder's file was {row["change"]}."));
        }
        var opened = new JsonArray();
        foreach (var document in after?.Documents.Where(document => !was.ContainsKey(document.State.DocumentRef)) ?? [])
        {
            var row = Row(document.State, null);
            row["visible"] = document.State.Visible;
            opened.Add(row);
            if (document.State.Visible)
                continue;
            var warning = $"{Display(document.State)} was opened hidden and is still open; hidden documents hold memory and file locks until closed.";
            warnings.Add(warning);
            report(new("hiddenDocumentLeftOpen", Display(document.State), warning));
        }

        var findings = after is null ? [] : SessionDifferences(before, after).ToArray();
        foreach (var finding in findings)
            report(new("sessionChanged", "(session)", finding));
        var receipt = new JsonObject
        {
            ["changeId"] = request.ChangeId,
            ["planHash"] = request.PlanHash,
            ["route"] = UnrestrictedSnippetRequest.Route,
            ["revision"] = request.Plan.Revision,
            ["stage"] = after is null ? "after-check-failed" : scriptError is null ? "verified" : "script-failed",
            ["result"] = result?.DeepClone(),
            ["recoveryLevel"] = copies.RecoveryLevel,
            ["verificationLevel"] = after is null ? "notices-only" : "reduced",
            ["skippedComparisons"] = new JsonArray([.. (after is null ? NoticesOnlySkipped : ReducedSkipped).Select(item => (JsonNode?)item)]),
            ["backupDir"] = backup,
            ["copies"] = copies.ToJson(),
            ["documents"] = new JsonObject
            {
                ["saved"] = saved,
                ["savedOrDiscarded"] = savedOrDiscarded,
                ["wroteCopies"] = wroteCopies,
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
        if (output.Folder is not null)
            receipt["outputFolder"] = output.ToJson();
        if (warnings.Count != 0)
            receipt["warnings"] = warnings;
        if (copies.Live.Any(copy => copy.References is { Length: > 0 }))
            receipt["openCopies"] = OpenCopiesText;
        if (scriptError is not null)
            receipt["scriptError"] = new JsonObject { ["message"] = scriptError, ["cancelled"] = cancelled };
        return receipt;

        JsonObject? EarlierState(AgentDocumentState state)
        {
            var copy = new JsonObject();
            if (live.GetValueOrDefault(state.DocumentRef) is { Copy: { } livePath } liveCopy)
            {
                copy["liveCopy"] = livePath;
                if (liveCopy.References is { Length: > 0 } references)
                    copy["references"] = new JsonArray([.. references.Select(item => (JsonNode?)new JsonObject
                    {
                        ["original"] = item.Original,
                        ["copy"] = item.Copy,
                        ["repointed"] = item.Repointed,
                    })]);
            }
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

    private static readonly string[] ReducedSkipped = ["model content", "file content", "documents opened by path"];
    private static readonly string[] NoticesOnlySkipped = [.. ReducedSkipped, "dirty and changed documents", "health"];

    /// <summary>How to open an assembly or drawing live copy so that it shows the unsaved state of its documents too.</summary>
    internal const string OpenCopiesText =
        "An assembly or drawing live copy points at the live copies of the documents it references that were unsaved too " +
        "(earlierState.references, repointed true). Close the originals of the same names first, then open the copy from the live " +
        "folder. A reference with repointed false still names the original file: SolidWorks finds the live copy of the same name in " +
        "the copy's folder only when no document of that name is open. The copies are unverified.";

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

        internal static Session Capture(ISldWorks app, Action<JobFinding> report, CancellationToken cancel, bool health = true)
        {
            using var reads = JobCommandScope.Reads();
            var documents = new List<SessionDocument>();
            foreach (var document in AgentDocuments.OpenDocuments(app))
            {
                using (document)
                {
                    DocHealthInfo? read = null;
                    try { read = health ? KitReader.HealthOf(document.Model, cancel) : null; }
                    catch (System.Runtime.InteropServices.COMException error)
                    {
                        report(new("healthUnavailable", Display(document.State), error.Message));
                    }
                    documents.Add(new(document.State, read));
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
