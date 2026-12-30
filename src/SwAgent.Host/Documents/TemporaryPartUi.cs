using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Connection;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>One synchronous, non-nesting UI borrow in a verified job.</summary>
internal sealed class TemporaryPartUi(ISldWorks app, int pid, UiDocumentScope scope, ReadSessionNotices notices,
    Action<VerifiedReadFinding> report, CancellationToken cancel)
{
    private bool _entered;

    // Where no application sink may be advised, the active document is looked at each time the count is read.
    private long Epoch()
    {
        notices.SampleActive();
        return notices.Epoch;
    }

    internal void Run(ModelDoc2 doc, Feature? feature, int mark, Action read)
    {
        if (_entered)
            throw new InvalidOperationException("Temporary UI scopes cannot be nested.");

        _entered = true;
        try { RunCore(doc, feature, mark, read); }
        finally { _entered = false; }
    }

    private void RunCore(ModelDoc2 doc, Feature? feature, int mark, Action read)
    {
        var epoch = Epoch();
        var target = scope.Identify(doc);
        var events = notices.PartObserver(target.Identity);
        if (events is null || doc is not PartDoc || !doc.Visible)
            throw new InvalidOperationException("Temporary UI requires a visible, observed part.");

        var previous = scope.Active(app);
        var switched = previous != target;
        if (!switched && feature is null)
        {
            cancel.ThrowIfCancellationRequested();
            read();
            return;
        }

        var cleanup = new UiCleanup(app, pid, scope, events);
        var previousEvents = previous is null ? null : notices.PartObserver(previous.Identity);
        if (switched &&
            (previous is null || previousEvents is null ||
                !cleanup.CanActivate(previous) || !cleanup.CanActivate(target)))
            throw new InvalidOperationException("Temporary activation requires two observed parts with unambiguous SolidWorks activation names.");

        var checkpoint = events.Read();
        var baseline = UiSelection.Capture(scope, doc);
        var requested = feature is null ? null : RequestedSelection(doc, target, feature, mark);
        var changeSelection = requested is not null && !baseline.Matches(scope, requested, doc);
        if (!switched && !changeSelection)
        {
            if (Epoch() != epoch || !baseline.Matches(scope, UiSelection.Capture(scope, doc), doc) ||
                scope.Active(app) != target || checkpoint != events.Read())
                throw new InvalidOperationException("SolidWorks UI changed while checking the requested selection.");
            cancel.ThrowIfCancellationRequested();
            read();
            return;
        }

        var busy = InteractivePrecheck.FindBusy(app, pid);
        if (busy is not null)
            throw new UserBusyException(busy);
        if (changeSelection && !UiCleanup.SupportsReplay(doc, baseline))
            throw new InvalidOperationException("Temporary selection requires an empty list or restorable reference-plane picks.");
        var views = UiPartViews.Capture(app, scope, target, previous ?? target)
            ?? throw new InvalidOperationException("Temporary UI requires exactly one identifiable model window for each affected part.");
        if (Epoch() != epoch || checkpoint != events.Read())
            throw new InvalidOperationException("SolidWorks UI changed while preparing temporary UI state.");

        var activationInstalled = false;
        var selectionInstalled = false;
        var certain = true;
        var samples = CaptureSamples();
        try
        {
            if (switched)
            {
                cancel.ThrowIfCancellationRequested();
                activationInstalled = cleanup.TryActivate(previous!, target, ref checkpoint,
                    () => Epoch() == epoch && !cancel.IsCancellationRequested, () => certain = false, previousEvents,
                    windowsMatch: WindowsMatch);
                if (!activationInstalled)
                    throw new InvalidOperationException("The worker could not verify the temporary active window.");
                certain = true;
            }

            if (changeSelection)
            {
                cancel.ThrowIfCancellationRequested();
                var selected = cleanup.SelectPlanes(doc, baseline, requested!.Picks, [feature!], ref checkpoint,
                    guard: () => !cancel.IsCancellationRequested, startingMutation: () => certain = false,
                    windowsMatch: WindowsMatch);
                if (selected != UiDisposition.RestoreWorkerState)
                    throw new InvalidOperationException("The worker could not verify the temporary selection.");
                selectionInstalled = true;
                certain = true;
            }

            cancel.ThrowIfCancellationRequested();
            read();
        }
        finally
        {
            // Cancellation and callback exceptions must leave the UI borrow before the executor
            // observes surviving documents or releases its borrowed COM handles.
            try { Restore(); }
#pragma warning disable CA1031 // A cleanup failure must hold the result even if a script catches an exception.
            catch (Exception error) when (!ComErrors.IsDisconnect(error))
#pragma warning restore CA1031
            {
                Report("uiCleanupUnverified", target, VerifiedReadFindings.Diagnosis(error));
            }
        }

        Dictionary<Guid, PartUiObservation.Sample> CaptureSamples()
        {
            var seen = new Dictionary<Guid, PartUiObservation.Sample>();
            foreach (var identity in scope.Inventory(app))
                if (notices.PartSample(identity.Identity) is { } sample)
                    seen.Add(identity.Identity, sample);
            return seen;
        }

        bool WindowsMatch() => views == UiPartViews.Capture(app, scope, target, previous ?? target);

        void Restore()
        {
            if (certain && !selectionInstalled && !activationInstalled)
                return;

            var before = Epoch();
            var active = scope.Active(app);
            var positivePick = false;
            var userWindow = false;
            if (active is not null && samples.TryGetValue(active.Identity, out var initial) &&
                notices.PartSample(active.Identity) is { } latest)
            {
                positivePick = latest.ShowsInteractivePickAfter(initial);
                userWindow = latest.ShowsActiveTakeoverAfter(initial);
            }
            if (before != Epoch())
            {
                Report("uiCleanupUnverified", target, "SolidWorks UI changed during the cleanup observation.");
                return;
            }

            if (userWindow)
                Report("userActivation", active!, "Kept the user's active window.");
            if (positivePick)
                Report("userSelection", active!, "Kept the user's ordered selection.");

            if (!WindowsMatch())
            {
                Report("uiCleanupUnverified", target, "An affected part's model window changed or could not be identified.");
                return;
            }

            if (!certain)
            {
                Report("uiCleanupUnverified", target, "The worker could not prove what its temporary UI action installed.");
                return;
            }

            if (selectionInstalled)
            {
                if (positivePick && active == target)
                    return;

                var disposition = scope.Inventory(app).Contains(target)
                    ? cleanup.RestoreSelection(doc, baseline, requested, ref checkpoint, windowsMatch: WindowsMatch)
                    : UiDisposition.Ambiguous;
                if (disposition == UiDisposition.UserTookOver)
                {
                    Report("userSelection", target, "Kept the user's ordered selection.");
                    if (activationInstalled)
                        Report("userActivation", target, "Kept the user's active window.");
                    return;
                }
                if (disposition != UiDisposition.RestoreWorkerState)
                {
                    Report("uiCleanupUnverified", target, "Could not restore the ordered selection with verified ownership.");
                    return;
                }
            }

            var restoreEpoch = Epoch();
            if (activationInstalled && !userWindow &&
                !cleanup.TryActivate(target, previous!, ref checkpoint, () => Epoch() == restoreEpoch,
                    otherPart: previousEvents, windowsMatch: WindowsMatch))
                Report("uiCleanupUnverified", target, "Could not restore the previous window with verified ownership.");
        }
    }

    private static UiSelection RequestedSelection(ModelDoc2 doc, UiDocument target, Feature feature, int mark)
    {
        if (!string.Equals(feature.GetTypeName2(), "RefPlane", StringComparison.Ordinal))
            throw new InvalidOperationException("Temporary selection supports reference planes only.");

        var extension = doc.Extension;
        try
        {
            var reference = UiSelection.Reference(feature, extension, doc, 1);
            var entity = extension.GetObjectByPersistReference3(reference, out var status);
            try
            {
                if (status != 0 || !ReferenceEquals(feature, entity))
                    throw new InvalidOperationException("The reference plane is no longer available in the verified part.");
                return new(target, [new((int)swSelectType_e.swSelDATUMPLANES, mark, reference)]);
            }
            finally { ComObjects.Release(entity); }
        }
        finally { ComObjects.Release(extension); }
    }

    private void Report(string kind, UiDocument document, string evidence) =>
        report(new(kind, string.IsNullOrEmpty(document.Path) ? "doc:" + document.Title : document.Path, evidence));
}
