using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Verification;

internal sealed record VerifiedReadFinding(string Kind, string Identity, string Evidence);

internal sealed record VerifiedReadOutcome(JsonNode? Value, ErrorCode? Error, IReadOnlyList<VerifiedReadFinding> Findings, Exception? Cause = null)
{
    internal JsonObject ToJson() => new()
    {
        ["value"] = Value,
        ["findings"] = JsonSerializer.SerializeToNode(Findings, JsonSerializerOptions.Web),
    };
}

/// <summary>Models are borrowed for the synchronous callback. Only JSON results may leave it.</summary>
internal sealed record VerifiedReadContext(
    IReadOnlyDictionary<string, ModelDoc2> Targets,
    IReadOnlyDictionary<string, ModelDoc2> LiveModels,
    IReadOnlyDictionary<string, string> TargetAliases,
    ReadScope Scope,
    Action<VerifiedReadFinding> ReportFinding,
    UiDocumentScope UiIdentities,
    ReadSessionNotices Notices)
{
    internal void ReportWrite(string identity) => ReportFinding(new("reportedWrite", identity, "The read reported a write."));
}

/// <summary>Verifies a synchronous read of already-loaded inputs on the worker STA.
/// The callback may temporarily borrow UI state through the guarded Kit scopes.</summary>
internal sealed class VerifiedReadExecutor(ISldWorks app, CallerContext caller, CancellationToken cancel)
{
    internal VerifiedReadOutcome Execute(IReadOnlyList<string> names, Func<VerifiedReadContext, JsonNode?> work,
        Action? onExecuting = null, Action<Exception?>? onVerifying = null, Action<VerifiedReadFinding>? onFinding = null, bool allowOpenTargets = true)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(work);
        CheckSta();
        using var identities = new UiDocumentScope();
        var reports = new VerifiedReadFindings(Display, onFinding);
        var findings = reports.Items;
        var liveBaseline = new Dictionary<Guid, LiveState>();
        var retainedForNotices = new List<ModelDoc2>();
        var baselinePartNotices = new Dictionary<Guid, PartUiObservation.Sample>();
        var borrowed = new Dictionary<string, ModelDoc2>(PathIdentity.Comparer);
        var liveModels = new Dictionary<string, ModelDoc2>(PathIdentity.Comparer);
        var aliases = new Dictionary<string, string>(PathIdentity.Comparer);
        FileWriteObservation? disk = null;
        ReadSessionNotices? notices = null;
        JsonNode? staged = null;
        Exception? callbackError = null;
        var dispatched = false;
        var completed = false;
        ReadScope? plan = null;
        UiSessionSnapshot? ui = null;
        string? workingDirectory = null;
        bool[]? visibilityDefaults = null;
        void AddFinding(VerifiedReadFinding finding) => reports.Add(finding);
        try { return ExecuteCore(); }
        finally
        {
            try { notices?.Dispose(); }
            finally
            {
                foreach (var model in retainedForNotices)
                    ComObjects.Release(model);
                disk?.Dispose();
            }
        }

        static T Unheld<T>(Func<T> work)
        {
            using var aside = JobCommandScope.Aside();
            return work();
        }

        VerifiedReadOutcome ExecuteCore()
        {
            // SPEC/12 "CommandInProgress in reads": held over the baseline, given back before the script.
            IDisposable? reading = null;
            try
            {
                reading = JobCommandScope.Reads();
                ReadStageTrace.Mark("inventory", string.Join(", ", names));
                var initial = identities.Inventory(app);
                ReadStageTrace.Mark("resolve.1", initial.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                plan = ReadScope.Resolve(app, names, initial, identities, caller, cancel, allowOpenTargets);
                foreach (var target in plan.Targets)
                {
                    if (!initial.Any(document => IsTarget(target, document)))
                        throw SafetyRules.Attach(new InvalidOperationException($"'{Display(target.Identity)}' is closed. Continuous observation across a SolidWorks hidden open is unavailable."),
                            SafetyRules.ScopeReadClosedTarget);
                }
                var watched = plan.Inputs.Concat(initial.Select(doc => doc.Path).Where(path => !string.IsNullOrEmpty(path))
                    .Select(ReadScope.Canonical)).Distinct(PathIdentity.Comparer);
                ReadStageTrace.Mark("disk.arm");
                try
                {
                    using var aside = JobCommandScope.Aside(); // file work, no SolidWorks call
                    disk = FileWriteObservation.Arm(watched, cancel);
                }
                catch (IOException unobservable) when (SafetyRules.RuleOf(unobservable) == SafetyRules.ProofWriteDiskObservation)
                {
                    // The same storage limits refuse a read's observation; the read has its own rule.
                    SafetyRules.Attach(unobservable, SafetyRules.ProofReadDiskObservation);
                    throw;
                }
                ReadStageTrace.Mark("inventory.2");
                var afterArm = identities.Inventory(app);
                if (!initial.ToHashSet().SetEquals(afterArm))
                    throw BaselineChanged("The open document inventory changed while arming disk observation.");
                ReadStageTrace.Mark("resolve.2");
                var reconciled = ReadScope.Resolve(app, names, afterArm, identities, caller, cancel);
                if (!plan.SameTopology(reconciled))
                    throw BaselineChanged("The dependency inventory changed while arming disk observation.");

                ReadStageTrace.Mark("notices.subscribe");
                notices = new ReadSessionNotices(app);
                VisitModels((model, identity) =>
                {
                    ReadStageTrace.Mark("notices.track", identity.Path is { Length: > 0 } ? identity.Path : identity.Title);
                    retainedForNotices.Add(model);
                    notices.Track(app, model, identity);
                }, retain: () => retainedForNotices);

                // What changed while the documents were being tracked is in the count this starts from, as with a notice.
                notices.Sample();
                var baselineEpoch = notices.Epoch;
                ReadStageTrace.Mark("ui.capture");
                ui = UiSessionSnapshot.Capture(app, identities);
                workingDirectory = app.GetCurrentWorkingDirectory();
                visibilityDefaults = ReadVisibilityDefaults();
                if (!initial.ToHashSet().SetEquals(ui.Documents.Select(state => state.Selection.Document)))
                    throw BaselineChanged("The UI baseline does not match the armed open document inventory.");
                ReadStageTrace.Mark("disk.baseline");
                using (JobCommandScope.Aside()) // reads each file's details, no SolidWorks call
                    disk.CaptureBaseline(cancel);
                VisitModels((model, identity) =>
                {
                    ReadStageTrace.Mark("baseline.capture", identity.Path is { Length: > 0 } ? identity.Path : identity.Title);
                    var key = Key(identity);
                    var isInput = IsInput(identity, key);
                    // Unit settings of the inputs only: a read changes nothing, and they cost each open document on every query.
                    liveBaseline.Add(identity.Identity,
                        new(identity, key, isInput, ReadModelState.Capture(model, isInput, cancel, units: isInput)));
                    if (notices.PartSample(identity.Identity) is { } sample)
                        baselinePartNotices.Add(identity.Identity, sample);
                });
                if (!initial.ToHashSet().SetEquals(liveBaseline.Values.Select(state => state.Identity)))
                    throw BaselineChanged("The live content baseline does not match the open document inventory.");

                notices.Sample();
                notices.Observation.RequirePreflightCoverage(baselineEpoch,
                    "SolidWorks changed while the live baseline was being read.");

                foreach (var model in retainedForNotices)
                {
                    var identity = identities.Identify(model);
                    var key = Key(identity);
                    if (!IsInput(identity, key))
                        continue;
                    liveModels.Add(key, model);
                    if (!string.IsNullOrEmpty(identity.Path))
                        aliases[PathTranslator.NormalizeWindows(identity.Path)] = key;
                }
                foreach (var (alias, key) in plan.TargetAliases)
                {
                    if (aliases.TryGetValue(alias, out var liveKey) && !PathIdentity.Comparer.Equals(liveKey, key))
                        throw new InvalidOperationException($"'{Display(alias)}' identifies a different live model.");
                    aliases[alias] = key;
                }
                foreach (var target in plan.Targets)
                {
                    var matches = retainedForNotices.Where(model => IsTarget(target, identities.Identify(model))).ToArray();
                    if (matches.Length != 1)
                        throw new InvalidOperationException($"'{Display(target.Identity)}' no longer identifies one loaded target.");
                    borrowed.Add(target.Identity, matches[0]);
                }
                ReadStageTrace.Mark("resolve.3");
                var dispatchInventory = identities.Inventory(app);
                var dispatchScope = ReadScope.Resolve(app, names, dispatchInventory, identities, caller, cancel);
                if (!initial.ToHashSet().SetEquals(dispatchInventory) || !plan.SameTopology(dispatchScope))
                    throw BaselineChanged("The dependency or open document inventory changed before dispatch.");

                ReadStageTrace.Mark("disk.verify");
                var earlyChanges = Unheld(() => disk.Verify(cancel));
                if (earlyChanges.Count != 0)
                {
                    foreach (var finding in earlyChanges)
                        AddFinding(new(finding.Kind.ToString(), finding.Path, finding.Evidence));
                    throw BaselineChanged("Disk observation changed before the callback could run.");
                }
                // The last look before the script, where the session is sampled and not heard (spike 14).
                notices.Sample();
                // Given back first, so a notice SolidWorks only delivers then is still counted.
                reading?.Dispose();
                notices.Observation.RequirePreflightCoverage(baselineEpoch,
                    "SolidWorks changed before the callback could run.");

                cancel.ThrowIfCancellationRequested();
                ReadStageTrace.Mark("callback");
                onExecuting?.Invoke();
                dispatched = true;
                using (JobCommandScope.Script())
                    staged = work(new(borrowed, liveModels, aliases, plan, AddFinding, identities, notices))?.DeepClone();
                completed = true;
            }
#pragma warning disable CA1031 // Preflight and callback failures are classified without releasing a value.
            catch (Exception error) when (!ComErrors.IsDisconnect(error))
#pragma warning restore CA1031
            {
                if (error is OperationCanceledException && !dispatched)
                    throw;
                var diagnosis = dispatched ? "callbackFailed" : "preflight";
                ReadStageTrace.Mark("failed." + diagnosis, error.Message);
                AddFinding(new(diagnosis, string.Empty, VerifiedReadFindings.Diagnosis(error)));
                if (!dispatched)
                    return new(null, ErrorCode.PreflightFailed, findings, error);
                callbackError = error;
            }
            finally
            {
                reading?.Dispose();
            }

            ReadStageTrace.Mark("verify");
            onVerifying?.Invoke(callbackError);
            // The look right after the script, before the first count a verification pass compares with.
            notices!.Sample();
            try
            {
                cancel.ThrowIfCancellationRequested();
                VerifyCoherently();
            }
            catch (OperationCanceledException)
            {
                RecordNotices(AddFinding);
                AddFinding(new("comparisonInterrupted", "(session)", "Cancellation interrupted the final comparison."));
                return new(null, completed ? ErrorCode.VerifyIncomplete : ErrorCode.QueryFailed, findings, callbackError);
            }
#pragma warning disable CA1031 // A comparison that could not be read invalidates verification.
            catch (Exception error) when (!ComErrors.IsDisconnect(error))
#pragma warning restore CA1031
            {
                AddFinding(new("comparisonUnavailable", "(session)", VerifiedReadFindings.Diagnosis(error)));
            }

            ReadStageTrace.Mark("done", reports.Failed ? "verifyFailed" : completed ? "ok" : "queryFailed");
            if (reports.Failed)
                return new(null, ErrorCode.VerifyFailed, findings);
            return completed ? new(staged, null, findings) : new(null, ErrorCode.QueryFailed, findings, callbackError);
        }

        void CompareSurvivingModels(Action<VerifiedReadFinding> report)
        {
            var final = UiSessionSnapshot.Capture(app, identities);
            if (!PathIdentity.Comparer.Equals(workingDirectory, app.GetCurrentWorkingDirectory()))
                report(new("preferenceChanged", "(session)", "The SolidWorks working directory changed."));
            if (!visibilityDefaults!.SequenceEqual(ReadVisibilityDefaults()))
                report(new("preferenceChanged", "(session)", "The SolidWorks document visibility defaults changed."));
            var seen = new HashSet<Guid>();
            var oldUi = ui!.Documents.ToDictionary(state => state.Selection.Document.Identity);
            var finalUi = final.Documents.ToDictionary(state => state.Selection.Document.Identity);
            if (ui.Active != final.Active)
            {
                var takeover = final.Active is { } active &&
                    baselinePartNotices.TryGetValue(active.Identity, out var before) &&
                    notices!.PartSample(active.Identity) is { } after && after.ShowsActiveTakeoverAfter(before);
                report(new(takeover ? "userActivation" : "activationUnattributed",
                    final.Active?.Title ?? "(none)", takeover ? "Kept the user's active window." :
                    "The active window changed without verified user ownership."));
            }
            VisitModels((model, identity) =>
            {
                ReadStageTrace.Mark("verify.compare", identity.Path is { Length: > 0 } ? identity.Path : identity.Title);
                seen.Add(identity.Identity);
                if (liveBaseline.TryGetValue(identity.Identity, out var original))
                {
                    Compare(model, original, report);
                    if (!finalUi.TryGetValue(identity.Identity, out var currentUi) ||
                        oldUi[identity.Identity].Visible != currentUi.Visible)
                    {
                        report(new("uiChanged", Display(original.Key), "The document visibility changed."));
                    }
                    else if (!oldUi[identity.Identity].Selection.Matches(identities, currentUi.Selection, model))
                    {
                        var user = identity == final.Active &&
                            baselinePartNotices.TryGetValue(identity.Identity, out var before) &&
                            notices!.PartSample(identity.Identity) is { } after && after.ShowsInteractivePickAfter(before);
                        report(new(user ? "userSelection" : "uiChanged", Display(original.Key),
                            user ? "Kept the user's ordered selection." : "Ordered selection changed without verified ownership."));
                    }
                }
                else
                {
                    report(new("unexpectedDocument", Display(Key(identity)), "A new document appeared outside the expected cleanup inventory."));
                }
            });
            foreach (var missing in liveBaseline.Values.Where(state => !seen.Contains(state.Identity.Identity)))
                report(new("missingDocument", Display(missing.Key), "The document disappeared before final verification."));
            if (!final.Documents.Select(state => state.Selection.Document.Identity).ToHashSet().SetEquals(seen))
                report(new("inventoryChanged", "(session)", "The open document inventory changed during final verification."));

            ReadStageTrace.Mark("resolve.final");
            var finalScope = ReadScope.Resolve(app, names, identities.Inventory(app), identities, caller, cancel);
            if (!plan!.SameTopology(finalScope))
                report(new("dependencyInventoryChanged", string.Join(", ", names), "The recorded or resolved dependency inventory changed."));
        }

        void VerifyCoherently()
        {
            var passes = new ReadVerificationPass();
            var coherent = passes.Run(() => notices!.Epoch, ReadPass, cancel, AddFinding);
            if (!coherent)
                AddFinding(new("comparisonUnavailable", "(session)", "SolidWorks kept changing during final verification."));

            void ReadPass(Action<VerifiedReadFinding> report)
            {
                try
                {
                    // Given back before the pass compares the epoch and reads the notices.
                    using var comparing = JobCommandScope.Reads();
                    CompareSurvivingModels(report);
                }
#pragma warning disable CA1031 // Preserve disk findings when a live comparison cannot be completed.
                catch (Exception error) when (error is not OperationCanceledException && !ComErrors.IsDisconnect(error))
#pragma warning restore CA1031
                {
                    report(new("comparisonUnavailable", "(session)", error.Message));
                }
                foreach (var finding in Unheld(() => disk!.Verify(cancel)))
                    report(new(finding.Kind.ToString(), Display(finding.Path), finding.Evidence));
                // Last in the pass, also after a comparison that failed: what changed during it moves the count.
                notices!.Sample();
                RecordNotices(report);
            }
        }

        void RecordNotices(Action<VerifiedReadFinding> report)
        {
            notices!.Observation.ReportCoverageLoss(report);
            DispatchNotices(notices.Notices, Display,
                model => liveBaseline.TryGetValue(model, out var baseline)
                    ? (baseline.Input, baseline.State.Dirty) : null,
                report);
        }

        void Compare(ModelDoc2 model, LiveState baseline, Action<VerifiedReadFinding> report)
        {
            var now = ReadModelState.Capture(model, baseline.State.Content is not null, cancel, units: baseline.State.Units is not null);
            if (baseline.State.SameAs(now) && identities.Identify(model) == baseline.Identity)
                return;
            report(new(baseline.Input ? "inputChanged" : "changedDuringJob", Display(baseline.Key),
                "The live document identity, configuration, stamp, save state or content changed."));
        }

        void VisitModels(Action<ModelDoc2, UiDocument> visit, Func<IReadOnlyCollection<ModelDoc2>>? retain = null)
        {
            var open = ComObjects.AsArray(app.GetDocuments());
            try
            {
                foreach (var item in open)
                {
                    cancel.ThrowIfCancellationRequested();
                    JobCommandScope.Between();
                    if (item is not ModelDoc2 model)
                        throw new InvalidOperationException("An open document could not be identified.");
                    visit(model, identities.Identify(model));
                }
            }
            finally
            {
                var retained = retain?.Invoke();
                foreach (var item in open)
                    if (item is not ModelDoc2 model || retained?.Contains(model) != true)
                        ComObjects.Release(item);
            }
        }

        bool IsInput(UiDocument identity, string key) => plan!.Inputs.Contains(key) ||
            plan.Targets.Any(target => target.OpenIdentity == identity.Identity);

        static bool IsTarget(ReadTarget target, UiDocument document) => target.OpenIdentity is { } id
            ? id == document.Identity
            : PathIdentity.Comparer.Equals(Key(document), target.Identity);

        static string Key(UiDocument document) =>
            string.IsNullOrEmpty(document.Path) ? "doc:" + document.Title : ReadScope.Canonical(document.Path);

        bool[] ReadVisibilityDefaults() =>
        [
            app.GetDocumentVisible((int)SolidWorks.Interop.swconst.swDocumentTypes_e.swDocPART),
            app.GetDocumentVisible((int)SolidWorks.Interop.swconst.swDocumentTypes_e.swDocASSEMBLY),
            app.GetDocumentVisible((int)SolidWorks.Interop.swconst.swDocumentTypes_e.swDocDRAWING),
        ];

        string Display(string value)
        {
            if (!Path.IsPathFullyQualified(value))
                return value;
            try { return PathTranslator.ToCaller(value, caller.ToCallerInfo()); }
            catch (PathFormatException) { return value; }
        }
    }

    // The read's baseline moved while it was being armed (SPEC/11 §4.1).
    private static InvalidOperationException BaselineChanged(string message) =>
        SafetyRules.Attach(new InvalidOperationException(message), SafetyRules.ProofReadBaselineChanged);

    internal static void DispatchNotices(IEnumerable<ReadNotice> notices, Func<string, string> display,
        Func<Guid, (bool Input, bool Dirty)?> baselineFor, Action<VerifiedReadFinding> report)
    {
        foreach (var notice in notices)
        {
            var path = display(notice.Identity);
            switch (notice.Kind)
            {
                case ReadNoticeKind.Save:
                    report(new("solidWorksSave", path, "SolidWorks reported a completed save."));
                    break;
                case ReadNoticeKind.Closed:
                case ReadNoticeKind.Opened:
                    report(new("inventoryChanged", path, "SolidWorks reported a document open or close."));
                    break;
                case ReadNoticeKind.Modified:
                case ReadNoticeKind.Content:
                case ReadNoticeKind.Configuration:
                    if (notice.Model is not { } model || baselineFor(model) is not { } baseline)
                    {
                        report(new("comparisonUnavailable", path, "The document notice has no matching baseline."));
                        break;
                    }

                    // ModifyNotify is first-dirty evidence for a clean baseline. A previously
                    // dirty model needs a specific notice or the live fingerprint comparison.
                    var evidence = notice.Kind switch
                    {
                        ReadNoticeKind.Modified when !baseline.Dirty => "SolidWorks reported the document becoming modified.",
                        ReadNoticeKind.Content => "SolidWorks reported a content edit.",
                        ReadNoticeKind.Configuration => "SolidWorks reported a configuration change.",
                        _ => null,
                    };
                    if (evidence is not null)
                        report(new(baseline.Input ? "inputChanged" : "changedDuringJob", path, evidence));
                    break;
            }
        }
    }

    private static void CheckSta()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Verified reads must run on the worker STA.");
    }

    private sealed record LiveState(UiDocument Identity, string Key, bool Input, ReadModelState State);
}
