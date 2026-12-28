using System.Globalization;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Verification;
using SwAgent.Host.Journal;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>How an observed read ended: the value or the error, and the waiver it ran under.</summary>
/// <param name="Value">The script's value; null on an error.</param>
/// <param name="Error">The error, with the waiver in <see cref="JobError.Waivers"/>; null on success.</param>
/// <param name="Waiver">The <c>mode.observed-read</c> waiver.</param>
internal sealed record ObservedReadOutcome(JsonNode? Value, JobError? Error, SafetyWaiver Waiver)
{
    /// <summary>Where the time went, in milliseconds: the first snapshot, holding the targets and the script, the second snapshot.</summary>
    public (long Before, long Run, long After) Stages { get; init; }
}

/// <summary>
/// The observed read (SPEC/11 §6.1): a read-only snippet run without <see cref="VerifiedReadExecutor"/>. It walks no dependencies
/// and subscribes to no document events (issue #51: several handlers on an assembly crash SolidWorks the first time in a session).
/// It records the session before and after (<see cref="ObservedSession"/>) and reports the differences as findings; it restores the
/// <c>DocumentVisible</c> defaults and the working directory when they changed; and it withholds the value when SolidWorks saved a
/// document meanwhile (<c>floor.read-saved</c>). Open targets are read in place, invisible ones under the shared hidden-open claim;
/// closed targets are opened hidden for the script and closed afterwards; a lightweight component's file is never opened. STA only.
/// </summary>
/// <param name="runtime">The job's ordinary runtime, whose hidden opens are journaled and whose read stamp checks the cleanup.</param>
/// <param name="referencedByVisible">What visible documents hold loaded, for <see cref="ShouldObserve"/>.</param>
/// <param name="report">Receives each finding.</param>
internal sealed class ObservedReadExecutor(JobKitRuntime runtime, Func<IReadOnlyList<(string Held, string Holder)>> referencedByVisible,
    Action<JobFinding> report)
{
    private enum Hold
    {
        InPlace,
        Claimed,
        HiddenOpen,
    }

    private sealed record Target(string Name, string Key, string? Path, Hold Hold);

    private static readonly int[] DocumentTypes =
        [(int)swDocumentTypes_e.swDocPART, (int)swDocumentTypes_e.swDocASSEMBLY, (int)swDocumentTypes_e.swDocDRAWING];

    /// <summary>
    /// Whether <c>verification: "auto"</c> runs observed (SPEC/11 §6.1 item 1): any target is an assembly or a drawing, is loaded by
    /// an open assembly (invisible, lightweight, or a component of a visible assembly), or is closed.
    /// </summary>
    /// <param name="targets">The declared targets, as the caller wrote them.</param>
    /// <returns>True for observed, false for verified.</returns>
    internal bool ShouldObserve(IReadOnlyList<string> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var app = runtime.App;
        using var reads = JobCommandScope.Reads();
        IReadOnlyList<(string Held, string Holder)>? held = null;
        foreach (var name in targets)
        {
            runtime.Cancel.ThrowIfCancellationRequested();
            JobCommandScope.Between();
            ModelDoc2? open;
            string? file = null;
            if (name.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
                open = FindByTitle(app, name[4..]);
            else
            {
                var path = SwPath.From(name, runtime.Caller);
                file = path.WindowsPath;
                if (DocTypes.FromPath(file) is DocType.Assembly or DocType.Drawing)
                    return true;
                open = FindOpen(app, path, runtime.Caller);
            }
            if (open is null)
                return true; // closed, or held only by a lightweight occurrence
            try
            {
                if (DocTypes.FromSolidWorks(open.GetType()) is DocType.Assembly or DocType.Drawing || !open.Visible)
                    return true;
                file = open.GetPathName() is { Length: > 0 } saved ? saved : file;
            }
            finally { ComObjects.Release(open); }
            held ??= referencedByVisible();
            if (file is not null && held.Any(reference => PathIdentity.Comparer.Equals(reference.Held, file)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// How long before its compute deadline an observed read's script is stopped: room for the after snapshot, the comparison and
    /// the restore, which take seconds on a large session, before the bridge's deadline kill (SPEC/11 §6.1 item 4).
    /// </summary>
    internal static readonly TimeSpan SettleReserve = TimeSpan.FromSeconds(30);

    /// <summary>When the script of a read with <paramref name="budget"/> is stopped: <see cref="SettleReserve"/> before it, or halfway for a short budget.</summary>
    /// <param name="budget">The read's compute budget.</param>
    /// <returns>The delay from the start of the read.</returns>
    internal static TimeSpan StopAfter(TimeSpan budget) => budget / 2 < SettleReserve ? budget / 2 : budget - SettleReserve;

    /// <summary>Runs <paramref name="work"/> as an observed read of <paramref name="targets"/>.</summary>
    /// <param name="targets">The declared targets, as the caller wrote them.</param>
    /// <param name="work">The script, given the observed read's Kit runtime; its value is plain JSON.</param>
    /// <param name="onExecuting">Called just before the script runs.</param>
    /// <param name="onVerifying">Called after the script, with what it threw.</param>
    /// <returns>The outcome.</returns>
    internal ObservedReadOutcome Execute(IReadOnlyList<string> targets, Func<ObservedScriptRuntime, JsonNode?> work, Action onExecuting,
        Action<Exception?> onVerifying)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(work);
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("An observed read runs on the worker STA.");
        var cancel = runtime.Cancel;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long beforeMs = 0, runMs = 0;
        var app = runtime.App; // starts the read stamp before anything is touched
        var waiver = Waiver(targets);
        List<Target> plan;
        ObservedSession before;
        try
        {
            using var reads = JobCommandScope.Reads();
            plan = Plan(app, targets);
            before = ObservedSession.Capture(app, plan.Where(target => target.Path is not null).Select(target => target.Path!), cancel);
        }
        catch (Exception error) when (error is not OperationCanceledException && !ComErrors.IsDisconnect(error))
        {
            return Failed(JobErrors.ClassifyKnown(error, cancel.IsCancellationRequested, false) ?? JobError.From(ErrorCode.PreflightFailed, error));
        }

        beforeMs = clock.ElapsedMilliseconds;
        var keys = plan.Select(target => target.Key).ToHashSet(PathIdentity.Comparer);
        JsonNode? value = null;
        Exception? scriptError = null;
        Exception? holdError = null;
        var ran = false;
        var settled = false;
        List<JobFinding> findings = [];
        JobError? cleanup = null;
        try
        {
            try { HoldFrom(0); }
            catch (Exception error) when (error is not OperationCanceledException && !ComErrors.IsDisconnect(error))
            {
                // Before the script: a target could not be held or opened. After it: its hidden opens could not be cleaned up.
                holdError = error;
            }
            settled = true;
        }
        finally
        {
            // Once the script ran, the session is compared and its preferences restored whatever ended the job: a cancellation, the
            // deadline's stop or a failed cleanup (SPEC/11 §6.1 item 4). The second snapshot ignores the job's cancellation.
            if (ran)
                Settle(quiet: !settled);
        }

        if (!ran)
            return Failed(JobErrors.ClassifyKnown(holdError!, cancel.IsCancellationRequested, false) ?? JobError.From(ErrorCode.PreflightFailed, holdError!));

        if (scriptError is not null)
            return Failed(JobErrors.ClassifyKnown(scriptError, cancel.IsCancellationRequested, false) ??
                new JobError(ErrorCode.QueryFailed, VerifiedReadFindings.Diagnosis(scriptError)));
        if (holdError is not null)
            return Failed(JobErrors.Classify(holdError, cancel.IsCancellationRequested, false));
        if (cleanup is not null)
            return Failed(cleanup);
        if (findings.Any(finding => finding.Kind == ObservedSession.SaveKind))
        {
            return Failed(new JobError(ErrorCode.VerifyFailed,
                "SolidWorks saved a document during the observed read, so its value is withheld. See the solidWorksSave findings for what was saved.")
            {
                RuleId = SafetyRules.FloorReadSaved,
            });
        }
        return new(value, null, waiver) { Stages = Stages() };

        (long, long, long) Stages() => (beforeMs, runMs, clock.ElapsedMilliseconds - beforeMs - runMs);

        // The second snapshot, the comparison, the restore and the read stamp's cleanup check. Quiet while another exception is on its
        // way out: a failure here must not replace it.
        void Settle(bool quiet)
        {
            onVerifying(scriptError);
            runMs = clock.ElapsedMilliseconds - beforeMs;
            try
            {
                ObservedSession after;
                using (JobCommandScope.Reads())
                    after = ObservedSession.Capture(app, before.TargetFiles.Keys, CancellationToken.None);
                findings = [.. ObservedSession.Compare(before, after, keys), .. RestorePreferences(app, before, after)];
                foreach (var finding in findings)
                    report(finding);
                try { runtime.VerifyRead(workSucceeded: !quiet && scriptError is null && holdError is null); }
                catch (ReadCleanupVerificationException error)
                {
                    cleanup = JobErrors.Classify(error, cancel.IsCancellationRequested, false);
                }
            }
            catch (Exception error) when (quiet && error is not OutOfMemoryException)
            {
                report(new("comparisonUnavailable", "(session)", VerifiedReadFindings.Diagnosis(error)));
            }
        }

        int HoldFrom(int index)
        {
            if (index == plan.Count)
                return Run();
            var target = plan[index];
            return target.Hold switch
            {
                Hold.InPlace => HoldFrom(index + 1),
                Hold.Claimed => runtime.WithClaim(target.Path!, () => HoldFrom(index + 1)),
                _ => HoldClosed(target, index),
            };
        }

        int HoldClosed(Target target, int index)
        {
            var path = SwPath.From(target.Path!, CallerContext.Windows);
            // A lightweight occurrence refuses here, before any open (S0d); a loaded resolved component is read in place.
            if (DocTypes.FromPath(target.Path!) != DocType.Drawing && runtime.TryWithLoadedComponent(path, _ => HoldFrom(index + 1), out var held))
                return held;
            return runtime.WithHiddenRetainingLoaded(path, _ => HoldFrom(index + 1));
        }

        int Run()
        {
            // What the hidden opens loaded is the read's own for the script: read in place, never claimed again.
            var held = new HashSet<string>(plan.Where(target => target.Path is not null).Select(target => target.Path!), PathIdentity.Comparer);
            var earlier = before.Documents.Select(document => document.Key).ToHashSet(PathIdentity.Comparer);
            foreach (var item in plan.Any(target => target.Hold == Hold.HiddenOpen) ? ComObjects.AsArray(app.GetDocuments()) : [])
            {
                try
                {
                    if (item is ModelDoc2 model && model.GetPathName() is { Length: > 0 } path && !earlier.Contains(path))
                        held.Add(path);
                }
                finally { ComObjects.Release(item); }
            }
            using var scoped = new ObservedScriptRuntime(runtime, held);
            cancel.ThrowIfCancellationRequested();
            ReadStageTrace.Mark("observed.script");
            onExecuting();
            ran = true;
            try
            {
                using var script = JobCommandScope.Script();
                value = work(scoped)?.DeepClone();
            }
            catch (Exception error) when (!ComErrors.IsDisconnect(error))
            {
                scriptError = error;
            }
            return 0;
        }

        ObservedReadOutcome Failed(JobError error) => new(null, error with { Waivers = [waiver] }, waiver) { Stages = Stages() };
    }

    /// <summary>
    /// The read's <c>ctx.Document</c>: the declared target when there is exactly one and it is open, else null. Never the active
    /// document. The caller releases it.
    /// </summary>
    internal static ModelDoc2? DeclaredDocument(ISldWorks app, IReadOnlyList<string> targets, CallerContext caller)
    {
        if (targets.Count != 1)
            return null;
        using var reads = JobCommandScope.Reads();
        var name = targets[0];
        return name.StartsWith("doc:", StringComparison.OrdinalIgnoreCase)
            ? FindOnlyByTitle(app, name[4..], caller)
            : FindOpen(app, SwPath.From(name, caller), caller);
    }

    // The exact title, as Kit.Docs.FindOpenDocument matches it, and never the first of several: an untitled "Part1" beside a saved
    // Part1.SLDPRT whose title hides the extension would otherwise be picked by the order SolidWorks lists them in.
    private static ModelDoc2? FindOnlyByTitle(ISldWorks app, string title, CallerContext caller)
    {
        var found = new List<(ModelDoc2 Model, string Name)>();
        foreach (var item in ComObjects.AsArray(app.GetDocuments()))
        {
            if (item is ModelDoc2 model)
            {
                var shown = model.GetTitle() ?? string.Empty;
                var path = model.GetPathName() ?? string.Empty;
                if (VerifiedScriptRuntime.IsExactTitle(shown, path, title))
                {
                    found.Add((model, path.Length == 0 ? shown + " (not saved)" : KitPaths.FromSolidWorks(path)?.ToString(caller) ?? path));
                    continue;
                }
            }
            ComObjects.Release(item);
        }
        if (found.Count <= 1)
            return found.Count == 0 ? null : found[0].Model;
        foreach (var (model, _) in found)
            ComObjects.Release(model);
        throw new KitArgumentException($"'doc:{title}' is the title of several open documents: " +
            $"{string.Join(", ", found.Select(match => match.Name).Order(StringComparer.OrdinalIgnoreCase))}. " +
            "Declare the saved one by its path, or ask the user to close the other.", nameof(title));
    }

    /// <summary>The open document with this title, or null. The caller releases it.</summary>
    /// <param name="app">The attached SolidWorks.</param>
    /// <param name="title">The title, with or without its extension.</param>
    /// <returns>The document, or null.</returns>
    internal static ModelDoc2? FindByTitle(ISldWorks app, string title)
    {
        ModelDoc2? found = null;
        foreach (var item in ComObjects.AsArray(app.GetDocuments()))
        {
            if (found is null && item is ModelDoc2 model && (model.GetTitle() ?? string.Empty) is var candidate &&
                (candidate.Equals(title, StringComparison.OrdinalIgnoreCase) ||
                 Path.GetFileNameWithoutExtension(candidate).Equals(title, StringComparison.OrdinalIgnoreCase)))
            {
                found = model;
                continue;
            }
            ComObjects.Release(item);
        }
        return found;
    }

    /// <summary>
    /// The open document that is <paramref name="path"/>, visible or not, or null when none with its file name is open. Another
    /// file of the same name refuses: SolidWorks holds one document per file name (<c>floor.same-name-document</c>).
    /// </summary>
    /// <param name="app">The attached SolidWorks.</param>
    /// <param name="path">The document.</param>
    /// <param name="caller">How the refusal renders the path.</param>
    /// <returns>The document, or null. The caller releases it.</returns>
    internal static ModelDoc2? FindOpen(ISldWorks app, SwPath path, CallerContext caller)
    {
        ModelDoc2? found = null;
        string? conflict = null;
        foreach (var item in ComObjects.AsArray(app.GetDocuments()))
        {
            var keep = false;
            try
            {
                JobCommandScope.Between();
                if (found is not null || conflict is not null || item is not ModelDoc2 model)
                    continue;
                var docPath = model.GetPathName() ?? string.Empty;
                if (docPath.Length == 0 || !Path.GetFileName(docPath).Equals(path.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (KitPaths.FromSolidWorks(docPath) == path)
                {
                    found = model;
                    keep = true;
                }
                else
                    conflict = docPath;
            }
            finally
            {
                if (!keep)
                    ComObjects.Release(item);
            }
        }
        if (conflict is null)
            return found;
        ComObjects.Release(found);
        throw SafetyRules.Attach(new KitArgumentException(
            $"'{path.ToString(caller)}' cannot be read now: SolidWorks has another document named '{path.Name}' open ('{conflict}'), " +
            "and it holds only one document per file name. Read that one, or ask the user to close it.", nameof(path)), SafetyRules.FloorSameNameDocument);
    }

    private List<Target> Plan(ISldWorks app, IReadOnlyList<string> targets)
    {
        var plan = new List<Target>(targets.Count);
        foreach (var name in targets)
        {
            runtime.Cancel.ThrowIfCancellationRequested();
            if (name.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
            {
                var untitled = FindByTitle(app, name[4..]) ?? throw new InvalidOperationException($"'{name}' is not open in SolidWorks.");
                try
                {
                    var saved = untitled.GetPathName() ?? string.Empty;
                    plan.Add(new(name, saved.Length == 0 ? "doc:" + untitled.GetTitle() : saved, saved.Length == 0 ? null : saved,
                        untitled.Visible || saved.Length == 0 ? Hold.InPlace : Hold.Claimed));
                }
                finally { ComObjects.Release(untitled); }
                continue;
            }

            var path = SwPath.From(name, runtime.Caller);
            KitPaths.RequireNotOnWslFileSystem(path, runtime.Caller);
            var open = FindOpen(app, path, runtime.Caller);
            if (open is not null)
            {
                try
                {
                    var saved = open.GetPathName();
                    plan.Add(new(name, saved, saved, open.Visible ? Hold.InPlace : Hold.Claimed));
                }
                finally { ComObjects.Release(open); }
                continue;
            }
            if (!File.Exists(path.WindowsPath))
                throw new KitFileNotFoundException($"'{path.ToString(runtime.Caller)}' does not exist.", path.WindowsPath);
            plan.Add(new(name, path.WindowsPath, path.WindowsPath, Hold.HiddenOpen));
        }
        if (plan.Select(target => target.Key).Distinct(PathIdentity.Comparer).Count() != plan.Count)
            throw new KitArgumentException("Each target must name a different document.", nameof(targets));
        return plan;
    }

    // DocumentVisible defaults and the working directory are put back when they changed (SPEC/11 §6.1 item 4); raw OpenDoc calls in
    // a script bypass the HiddenDoc journal that restores them for Kit's own opens.
    private static List<JobFinding> RestorePreferences(ISldWorks app, ObservedSession before, ObservedSession after)
    {
        var findings = new List<JobFinding>();
        for (var index = 0; index < DocumentTypes.Length; index++)
        {
            if (before.VisibilityDefaults[index] == after.VisibilityDefaults[index])
                continue;
            var type = DocumentTypes[index];
            string outcome;
            try
            {
                app.DocumentVisible(before.VisibilityDefaults[index], type);
                outcome = app.GetDocumentVisible(type) == before.VisibilityDefaults[index] ? "restored" : "could not be restored";
            }
            catch (System.Runtime.InteropServices.COMException error) when (!ComErrors.IsDisconnect(error))
            {
                outcome = "could not be restored: " + error.Message;
            }
            findings.Add(new("preferenceChanged", "(session)", string.Create(CultureInfo.InvariantCulture,
                $"The {((swDocumentTypes_e)type).ToString()[5..].ToLowerInvariant()} DocumentVisible default changed during the read and was {outcome}.")));
        }
        if (!PathIdentity.Comparer.Equals(before.WorkingDirectory, after.WorkingDirectory) && before.WorkingDirectory is { Length: > 0 } directory)
        {
            var restored = app.SetCurrentWorkingDirectory(directory) &&
                PathIdentity.Comparer.Equals(app.GetCurrentWorkingDirectory(), directory);
            findings.Add(new("preferenceChanged", "(session)",
                $"The SolidWorks working directory changed during the read and was {(restored ? "restored" : "could not be restored")}."));
        }
        return findings;
    }

    internal static SafetyWaiver Waiver(IReadOnlyList<string> targets) => new(SafetyRules.ModeObservedRead,
        [.. targets.Take(SafetyWaiver.MaxTargets).Select(target => SnippetWireLimits.Clip(target, SnippetWireLimits.PathLength))],
        "The read ran observed: SW-Agent compared the open documents before and after the script instead of verifying it. " +
        "Differences are reported as findings.");
}
