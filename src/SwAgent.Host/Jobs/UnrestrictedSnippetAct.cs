using System.Globalization;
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

    /// <summary>The free bytes on a path's volume; tests replace it.</summary>
    internal Func<string, long> FreeSpace { get; init; } = DriveFree;

    internal JsonObject Run()
    {
        RequireHolding();
        // The one inventory before the snippet: the target check, the baseline, the copies and the subscriptions share its wrappers.
        OpenModels listed;
        using (JobMeasurements.Phase("recheck"))
        {
            RequireInstance();
            listed = new OpenModels(AgentDocuments.OpenDocuments(_app));
        }
        using var open = listed;
        using (JobMeasurements.Phase("recheck"))
            RequireTargets(open.Documents);
        using (JobMeasurements.Phase("backup"))
            UnrestrictedCopyRetention.Prune(data, request.ChangeId, report);
        using var work = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        OutputListing.Snapshot? outputBefore;
        using (JobMeasurements.Phase("snapshot"))
            outputBefore = OutputListing.Read(Plan.Request.OutputFolder, cancel);
        // Phases are opened on the STA only, never by the copy workers. This one covers every copy, the wait for them and the
        // manifest; the session read and the last looks take their own time out of it.
        Session before;
        UnrestrictedCopies copies;
        using (JobMeasurements.Phase("backup"))
            (before, copies) = TakeCopies(open, work.Path, outputBefore);
        // What was found too late is one finding each for live and disk copies, however many: the manifest lists every one.
        foreach (var failed in copies.Live.Where(copy => copy.Copy is null && copy.Error != FoundTooLateForLive))
            report(new("liveCopyFailed", failed.Path.Length != 0 ? failed.Path : "doc:" + failed.Title, failed.Error ?? "The live copy failed."));
        ReportLate("liveCopyFailed", "(unsaved documents)", [.. copies.Live.Where(copy => copy.Error == FoundTooLateForLive)
            .Select(copy => copy.Path.Length != 0 ? Path.GetFileName(copy.Path) : copy.Title)], FoundTooLateForLive);
        var lateSuffix = ": " + FoundTooLateForDisk;
        foreach (var failed in copies.DiskFailures.Where(failed => !failed.EndsWith(lateSuffix, StringComparison.Ordinal)))
            report(new("diskCopyFailed", "(saved file)", failed));
        ReportLate("diskCopyFailed", "(saved file)", [.. copies.DiskFailures
            .Where(failed => failed.EndsWith(lateSuffix, StringComparison.Ordinal))
            .Select(failed => Path.GetFileName(failed[..^lateSuffix.Length]))], FoundTooLateForDisk);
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
            boundary(ChangeBoundary.Acting);
            var events = UnrestrictedEvents.Subscribe(open.Documents, veto, file => RefusesOverwrite(file, targetPaths),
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
                        scriptError = cancelled ? "The snippet was cancelled."
                            // lost() found SolidWorks still there: what the snippet met was a closed document.
                            : ComErrors.IsDocumentClosed(error)
                                ? SnippetWireLimits.Clip($"{JobErrors.DocumentClosedMessage} {Diagnose(error)}", SnippetWireLimits.DetailLength)
                            : Diagnose(error);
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

    /// <summary>The most files a finding about late copies names.</summary>
    private const int LateNames = 3;

    private void ReportLate(string kind, string identity, string[] names, string reason)
    {
        if (names.Length == 0)
            return;
        var more = names.Length > LateNames
            ? string.Create(CultureInfo.InvariantCulture, $" and {names.Length - LateNames} more")
            : "";
        report(new(kind, identity, SnippetWireLimits.Clip(string.Create(CultureInfo.InvariantCulture,
            $"{names.Length} not copied ({string.Join(", ", names.Take(LateNames))}{more}), listed in {UnrestrictedCopies.FileName}. {reason}"),
            SnippetWireLimits.DetailLength)));
    }

    // Everything written before the snippet: the live and disk copies and their manifest, with the baseline they were taken
    // against, including what the last looks added to it.
    private (Session Before, UnrestrictedCopies Copies) TakeCopies(OpenModels open, string root, OutputListing.Snapshot? outputBefore)
    {
        // The live copies' space is checked before anything is written. Their size is unknown until SolidWorks writes them: the
        // saved files stand in for it, and an untitled document has none.
        var dirtySizes = open.Documents.Where(document => document.State.Dirty).Select(document => SizeOf(document.State.Path)).ToArray();
        var liveSkipped = NoRoom(root, dirtySizes.Sum(), "live copies", FreeSpace);
        var diskFiles = SelectDiskFiles([.. open.Documents.Select(document => document.State)], outputBefore);
        // Disk copies may go first, off the STA while it reads the session, only when they cannot take the space a live copy
        // needs. Otherwise the live copies are written first and the disk copies' room is measured after them.
        var ample = AmpleRoom(root, dirtySizes, diskFiles.Files.Sum(SizeOf), FreeSpace);
        var live = new List<UnrestrictedLiveCopy>();
        var liveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        UnrestrictedDiskCopy[] disk;
        string[] diskFailures;
        string? diskSkipped = null;
        Session before;
        var late = new HashSet<string>(StringComparer.Ordinal); // documents a look found new or newly unsaved
        using (var copier = ample ? StartDiskCopies(root, diskFiles) : null)
        {
            using (JobMeasurements.Phase("snapshot"))
                before = Session.Capture(_app, open.Documents, report, cancel);
            // Done before the live copies are saved, so SolidWorks never writes a copy while a saved file is being read.
            (disk, diskFailures) = copier?.Wait() ?? ([], []);
        }
        TakeLiveCopies(root, [.. open.Documents.Where(document => document.State.Dirty)], liveSkipped, live, liveNames);
        before = CatchUp(open, before, root, live, liveNames, late);
        if (!ample)
        {
            diskFiles = SelectDiskFiles([.. before.Documents.Select(document => document.State)], outputBefore);
            diskSkipped = NoRoom(root, diskFiles.Files.Sum(SizeOf), "disk copies", FreeSpace);
            if (diskSkipped is null)
            {
                using var copier = StartDiskCopies(root, diskFiles);
                (disk, diskFailures) = copier.Wait();
                // The copies took a while: look once more, so that this stays the last look before the act boundary.
                before = CatchUp(open, before, root, live, liveNames, late);
            }
        }
        // Saved files the looks turned up after the disk copies were chosen are not copied, and are named.
        if (diskSkipped is null)
            diskFailures = [.. diskFailures, .. before.Documents
                .Where(document => late.Contains(document.State.DocumentRef) && File.Exists(document.State.Path) &&
                    !diskFiles.Files.Contains(document.State.Path, PathIdentity.Comparer))
                .Select(document => $"{document.State.Path}: {FoundTooLateForDisk}")];
        var copies = new UnrestrictedCopies(request.ChangeId, [.. live], disk, diskFiles.Limited, diskFailures, liveSkipped, diskSkipped,
            outputBefore?.Files, outputBefore?.Truncated ?? false);
        AtomicFile.Write(Path.Combine(root, UnrestrictedCopies.FileName), copies.ToUtf8(), flushToDisk: true);
        return (before, copies);
    }

    // The declared targets' paths, the only existing files a save-as may replace (floor.overwrite-undeclared).
    private HashSet<string> DeclaredPaths() =>
        Plan.OpenTargets.Where(target => target.Path.Length != 0).Select(target => target.Path).Concat(Plan.ClosedTargets)
            .ToHashSet(PathIdentity.Comparer);

    // Which names a document's notices mean the same file: the same text, or another spelling of it (a short name, a mapped
    // drive). A local file named through its own network share is not recognised. An empty path, as an untitled document's, or
    // one that cannot be resolved, matches nothing but the same text. Each name is resolved once.
    internal sealed class FileNames
    {
        private readonly Dictionary<string, string?> _resolved = new(PathIdentity.Comparer);

        internal bool Same(string path, string? file) => path.Length != 0 && !string.IsNullOrEmpty(file) &&
            (PathIdentity.Comparer.Equals(path, file) || Resolve(path) is { } one && Resolve(file) is { } other &&
                PathIdentity.Comparer.Equals(one, other));

        private string? Resolve(string name)
        {
            if (_resolved.TryGetValue(name, out var known))
                return known;
            string? resolved = null;
            try
            {
                var canonical = PathCanonicalizer.Windows.ResolveForGate(Path.GetFullPath(name));
                if (canonical.Complete)
                    resolved = Path.TrimEndingDirectorySeparator(canonical.Path);
            }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException or PathFormatException)
            {
            }
            return _resolved[name] = resolved;
        }
    }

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

    private void RequireInstance()
    {
        if (Plan.Request.Instance != new InstanceRef(instance.Pid, instance.Started))
            throw SafetyRules.Attach(new IOException("The SolidWorks instance changed after preflight."), SafetyRules.PlumbingAttachmentChanged);
    }

    private void RequireTargets(IReadOnlyList<AgentDocument> documents)
    {
        var open = documents.Select(document => document.State.DocumentRef).ToHashSet(StringComparer.Ordinal);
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

    private void TakeLiveCopies(string root, AgentDocument[] dirty, string? skipped, List<UnrestrictedLiveCopy> live,
        HashSet<string> used)
    {
        // Live copies (§7.3 item 1), checked like every backup route's (twice the expected size free on the backup volume).
        foreach (var document in dirty)
        {
            RequireHolding();
            if (skipped is not null)
            {
                live.Add(new(document.State.DocumentRef, document.State.Title, document.State.Path, null, skipped, document.State.Type));
                continue;
            }
            var folder = Path.Combine(root, UnrestrictedCopies.LiveFolder);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, UniqueLeaf(used, LiveLeaf(document.State)));
            live.Add(SaveCopy(document, path));
        }
        for (var index = 0; index < live.Count; index++)
            live[index] = Repoint(live[index], live);
    }

    // An assembly or drawing copy still names the original files; point it at the live copies of the documents it references
    // that had unsaved changes too, so opening the copy shows the unsaved state of the whole set (§7.3 item 1). Run again after
    // later copies, it adds only the references not yet listed.
    private UnrestrictedLiveCopy Repoint(UnrestrictedLiveCopy copy, IReadOnlyList<UnrestrictedLiveCopy> live)
    {
        if (copy.Copy is not { } path || copy.Type is not ((int)swDocumentTypes_e.swDocASSEMBLY or (int)swDocumentTypes_e.swDocDRAWING))
            return copy;
        var references = new List<UnrestrictedCopyReference>(copy.References ?? []);
        var copied = live.Where(other => other.Copy is not null && other.Path.Length != 0 && !ReferenceEquals(other, copy) &&
                !references.Any(done => PathIdentity.Comparer.Equals(done.Original, other.Path)))
            .ToDictionary(other => other.Path, other => other.Copy!, PathIdentity.Comparer);
        if (copied.Count == 0)
            return copy;
        var found = references.Count;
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
        return references.Count == found ? copy : copy with { References = [.. references] };
    }

    /// <summary>The most rounds of live copies the looks make; what turns unsaved after them is listed instead.</summary>
    private const int CopyRounds = 3;

    internal const string FoundTooLateForDisk = "Not copied: the document appeared or changed after the disk copies were chosen.";

    internal const string FoundTooLateForLive =
        "Not copied: it became unsaved too late, after three rounds of copies of documents that appeared or changed.";

    // The last look before the act boundary: a document that appeared since the inventory, or that became dirty (the health
    // reads and our own copies can do that), joins the baseline, so it is subscribed and, when dirty and not a target, vetoed.
    // A dirty one gets its live copy, and since copying can change the list again, another look follows. After three rounds of
    // copies the newly dirty ones are listed as failed live copies; the job is never refused for this (a live copy is best
    // effort). A look costs one GetDocuments call and one GetSaveFlag call per document that was clean; only a found document
    // is read in full.
    private Session CatchUp(OpenModels open, Session before, string root, List<UnrestrictedLiveCopy> live, HashSet<string> used,
        HashSet<string> late)
    {
        for (var round = 1; ; round++)
        {
            var dirtyByRef = before.Documents.ToDictionary(document => document.State.DocumentRef, document => document.State.Dirty,
                StringComparer.Ordinal);
            AgentDocument[] found;
            using (JobMeasurements.Phase("lastLook")) // apart, so its cost in a large session can be read from the timing log
                found = AgentDocuments.OpenDocuments(_app,
                    (reference, model) => !dirtyByRef.TryGetValue(reference, out var dirty) || (!dirty && model.GetSaveFlag()));
            if (found.Length == 0)
                return before;
            var unsaved = found.Where(document => document.State.Dirty).ToArray();
            open.Take(found);
            var documents = before.Documents.ToList();
            foreach (var document in found)
            {
                late.Add(document.State.DocumentRef);
                var index = documents.FindIndex(known => known.State.DocumentRef == document.State.DocumentRef);
                if (index < 0)
                    documents.Add(new(document.State, null));
                else
                    documents[index] = documents[index] with { State = document.State };
            }
            before = before with { Documents = [.. documents] };
            if (unsaved.Length == 0)
                return before;
            if (round > CopyRounds)
            {
                live.AddRange(unsaved.Select(document => new UnrestrictedLiveCopy(document.State.DocumentRef, document.State.Title,
                    document.State.Path, null, FoundTooLateForLive, document.State.Type)));
                return before;
            }
            TakeLiveCopies(root, unsaved, NoRoom(root, unsaved.Sum(document => SizeOf(document.State.Path)), "live copies", FreeSpace),
                live, used);
        }
    }

    // Every open document's saved file, every declared closed target and every file already in the output folder; above
    // 2 GB only targets, dirty documents and output files.
    private DiskSelection SelectDiskFiles(AgentDocumentState[] open, OutputListing.Snapshot? output)
    {
        var targets = Plan.OpenTargets.Where(target => target.Path.Length != 0).Select(target => target.Path)
            .Concat(Plan.ClosedTargets).ToHashSet(PathIdentity.Comparer);
        var dirty = open.Where(document => document.Dirty && document.Path.Length != 0)
            .Select(document => document.Path).ToHashSet(PathIdentity.Comparer);
        var outputs = output?.Files.Select(file => Path.Combine(output.Folder, file.RelativePath)).ToHashSet(PathIdentity.Comparer) ?? [];
        var files = open.Where(document => document.Path.Length != 0).Select(document => document.Path)
            .Concat(targets).Concat(outputs).Distinct(PathIdentity.Comparer).Where(File.Exists).ToArray();
        var limited = files.Sum(SizeOf) > UnrestrictedCopies.DiskLimitBytes;
        if (limited)
            files = [.. files.Where(file => targets.Contains(file) || dirty.Contains(file) || outputs.Contains(file))];
        return new(files, targets, outputs, limited);
    }

    private sealed record DiskSelection(string[] Files, IReadOnlySet<string> Targets, IReadOnlySet<string> Outputs, bool Limited);

    private UnrestrictedDiskCopier StartDiskCopies(string root, DiskSelection selection)
    {
        var folder = Path.Combine(root, UnrestrictedCopies.DiskFolder);
        if (selection.Files.Length != 0)
            Directory.CreateDirectory(folder);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new([.. selection.Files.Select(file => new UnrestrictedDiskCopier.Item(file,
            Path.Combine(folder, UniqueLeaf(used, Path.GetFileName(file))), selection.Targets.Contains(file),
            selection.Outputs.Contains(file)))], cancel);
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
    internal static string? NoRoom(string root, long bytes, string what, Func<string, long>? freeSpace = null)
    {
        long free;
        try { free = (freeSpace ?? DriveFree)(root); }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return $"The free space of the backup volume could not be read, so no {what} were taken: {error.Message}";
        }
        return bytes > free / 2
            ? string.Create(CultureInfo.InvariantCulture,
                $"The backup volume has {free / (1024 * 1024)} MB free, less than twice the {bytes / (1024 * 1024)} MB expected, so no {what} were taken.")
            : null;
    }

    /// <summary>The room the disk copies must leave before they may be written ahead of the live copies.</summary>
    internal const long AmpleSpareBytes = 5L * 1024 * 1024 * 1024;

    // Clearly ample: every dirty document has a saved size to estimate its live copy from (an untitled one has none), and after
    // the disk copies there is still 5 GB, and ten times that estimate, to spare.
    internal static bool AmpleRoom(string root, IReadOnlyList<long> dirtySizes, long diskBytes, Func<string, long>? freeSpace = null)
    {
        if (dirtySizes.Contains(0))
            return false;
        long free;
        try { free = (freeSpace ?? DriveFree)(root); }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
        var live = dirtySizes.Sum();
        return free - diskBytes >= Math.Max(AmpleSpareBytes, 10 * live) && diskBytes <= (free - live) / 2;
    }

    private static long DriveFree(string root) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace;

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
            // After a refused save SolidWorks writes later saves to the document's own file but reports them as copies
            // (docs/spikes/write-real-gap.md, branch write-speed-bench). So a "copy" is a save when it wrote the file the
            // document was at the start, the one its save-as notices had given it by then, or the one it has after the job,
            // which also covers a path that changed with no notice, as an untitled document's first save can.
            var names = new FileNames();
            var pathAfter = current?.State.Path ?? "";
            var given = state.Path;
            List<UnrestrictedEvents.Notice> ownSaves = [];
            foreach (var notice in own)
            {
                if (notice.Kind == UnrestrictedEvents.SavedAs)
                    given = notice.FileName ?? given;
                else if (notice.Kind == UnrestrictedEvents.WroteCopy && (names.Same(state.Path, notice.FileName) ||
                    names.Same(given, notice.FileName) || names.Same(pathAfter, notice.FileName)))
                    ownSaves.Add(notice);
            }
            var saves = own.Where(notice => notice.Kind is UnrestrictedEvents.Saved or UnrestrictedEvents.SavedAs ||
                ownSaves.Contains(notice)).ToArray();
            if (current?.State.Dirty == true && ownSaves.Any(notice => names.Same(pathAfter, notice.FileName)))
            {
                var display = Display(current.State);
                report(new("savedStillShownUnsaved", display, "Written to its own path, but SolidWorks still marks it as unsaved."));
                warnings.Add($"{display}: the file was written, but SolidWorks still marks the document as unsaved. This can happen after a refused save, but changes made after this save are not in the file. Check, or save again, before closing without saving. The mark goes away when SolidWorks is restarted, which is for the user to decide, after saving other open work; anything changed after this save is lost.");
            }
            foreach (var copy in own.Where(notice => notice.Kind == UnrestrictedEvents.WroteCopy && !ownSaves.Contains(notice)))
            {
                var row = Row(state, null);
                row["fileName"] = copy.FileName;
                wroteCopies.Add(row);
            }
            if (saves.Length != 0)
            {
                var row = Row(state, EarlierState(state));
                // The new name of a save-as, or of a write SolidWorks called a copy to a path the document did not have before.
                if ((saves.LastOrDefault(notice => notice.Kind == UnrestrictedEvents.SavedAs) ??
                    ownSaves.LastOrDefault(notice => !names.Same(state.Path, notice.FileName)))?.FileName is { } renamed)
                    row["savedAs"] = renamed;
                saved.Add(row);
                if (veto.Contains(reference))
                    breached.Add(Breach(state, SafetyRules.FloorSaveWritesBystanders,
                        "A save of this document's unsaved changes got past the veto. " + (isClosed ? SavedThenClosed + " " : "") + Recovery(state)));
                // Without a breach to say it in, a warning, where a change was noticed after the last save, and always where
                // SolidWorks reported that save as a copy: the document then stays marked unsaved, and only the change that
                // first marks it raises a notice (docs/spikes/12-change-notices.md).
                else if (isClosed && (saves[^1].Kind == UnrestrictedEvents.WroteCopy ||
                    own.Skip(Array.FindLastIndex(own, saves.Contains) + 1).Any(notice => notice.Kind == UnrestrictedEvents.Modified)))
                    warnings.Add($"{Display(state)}: {char.ToLowerInvariant(SavedThenClosed[0])}{SavedThenClosed[1..]}");
            }
            else if (current is not null && state.Dirty && !current.State.Dirty)
            {
                // The flag cleared with no save notice: a save SolidWorks did not report, or a reload that discarded the changes.
                savedOrDiscarded.Add(Row(state, EarlierState(state)));
                if (veto.Contains(reference))
                    breached.Add(Breach(state, SafetyRules.FloorAskDiscardUnsaved,
                        "This document's unsaved changes were saved or discarded without a save notice. " + Recovery(state)));
            }
            if (isClosed)
            {
                closed.Add(Row(state, EarlierState(state)));
                // Not after a save: the changes were written, and a protected document's save is already a breach.
                if (saves.Length == 0 && !veto.Contains(reference) &&
                    (state.Dirty || own.Any(notice => notice.Kind == UnrestrictedEvents.Modified)))
                    // "Noticed": a save whose notice was missed would not be seen here.
                    warnings.Add($"{Display(state)}: closed, and no save of it was noticed, so what was not saved is gone. " +
                        (live.GetValueOrDefault(state.DocumentRef)?.Copy is null ? Recovery(state)
                            : "The live copy listed for it under closed holds its unsaved changes as they were before the snippet."));
                if (state.Dirty && !declared.Contains(reference) && saves.Length == 0)
                    breached.Add(Breach(state, SafetyRules.FloorAskDiscardUnsaved,
                        "The snippet closed this document with unsaved changes, which SolidWorks discarded. " + Recovery(state)));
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

        // What the copies that really exist can give back.
        string Recovery(AgentDocumentState state)
        {
            var unsaved = live.GetValueOrDefault(state.DocumentRef)?.Copy is not null;
            var saved = state.Path.Length != 0 && disk.ContainsKey(state.Path);
            return (unsaved, saved) switch
            {
                (true, true) => "The live copy named here holds the unsaved changes, and the disk copy the earlier saved file.",
                (true, false) => "The live copy named here holds the unsaved changes. There is no copy of the saved file.",
                (false, true) => "There is no live copy, so SW-Agent cannot recover the unsaved changes. The disk copy named here holds only the earlier saved file.",
                _ => "There is no copy of it, live or of a saved file, so SW-Agent cannot recover the unsaved changes.",
            };
        }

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

    // Said without claiming there was a change: what was changed after the save went with the close.
    private const string SavedThenClosed = "It was saved and then closed by the snippet. Any change made to it after that save is lost.";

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
        private readonly List<AgentDocument> _documents = [.. documents];

        internal IReadOnlyList<AgentDocument> Documents => _documents;

        /// <summary>Takes over newer wrappers: each replaces the one of the same document, or is added.</summary>
        internal void Take(IEnumerable<AgentDocument> newer)
        {
            foreach (var document in newer)
            {
                var index = _documents.FindIndex(held => held.State.DocumentRef == document.State.DocumentRef);
                if (index < 0)
                    _documents.Add(document);
                else
                {
                    _documents[index].Dispose();
                    _documents[index] = document;
                }
            }
        }

        public void Dispose()
        {
            foreach (var document in _documents)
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
            using var open = new OpenModels(AgentDocuments.OpenDocuments(app));
            return Capture(app, open.Documents, report, cancel, health);
        }

        /// <summary>The session over an inventory the caller holds and releases.</summary>
        internal static Session Capture(ISldWorks app, IReadOnlyList<AgentDocument> open, Action<JobFinding> report,
            CancellationToken cancel, bool health = true)
        {
            using var reads = JobCommandScope.Reads();
            var documents = new List<SessionDocument>();
            foreach (var document in open)
            {
                DocHealthInfo? read = null;
                try { read = health ? KitReader.HealthOf(document.Model, cancel) : null; }
                catch (System.Runtime.InteropServices.COMException error)
                {
                    report(new("healthUnavailable", Display(document.State), error.Message));
                }
                documents.Add(new(document.State, read));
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
