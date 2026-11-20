using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>Guarded cleanup for the verified part and reference-plane profile.</summary>
internal sealed class UiCleanup(ISldWorks app, int pid, UiDocumentScope scope, PartUiObservation events)
{
    internal UiDisposition RestoreSelection(ModelDoc2 doc, UiSelection baseline, UiSelection? installed,
        PartUiObservation.Sample checkpoint, Action<int>? betweenPicks = null)
    {
        var disposition = InspectSelection(doc, baseline, installed, checkpoint);
        if (disposition != UiDisposition.RestoreWorkerState)
            return disposition;
        // Resolve every reference before making a change. The current prototype only replays
        // reference-plane picks and never clears an empty list.
        if (baseline.Picks.Count == 0 || baseline.Picks.Any(pick => pick.Type != (int)swSelectType_e.swSelDATUMPLANES))
            return UiDisposition.Ambiguous;

        var extension = doc.Extension;
        var entities = new List<object>();
        try
        {
            foreach (var pick in baseline.Picks)
            {
                var entity = extension.GetObjectByPersistReference3(pick.Entity, out var status);
                if (entity is not null)
                    entities.Add(entity);
                if (status != 0 || entity is not Feature)
                    return UiDisposition.Ambiguous;
            }

            return SelectPlanes(doc, installed!, baseline.Picks, entities,
                checkpoint, betweenPicks);
        }
        finally
        {
            foreach (var entity in entities)
                ComObjects.Release(entity);
            ComObjects.Release(extension);
        }
    }

    internal UiDisposition SelectPlanes(ModelDoc2 doc, UiSelection installed, IReadOnlyList<UiPick> desired,
        IReadOnlyList<object> features, PartUiObservation.Sample checkpoint, Action<int>? betweenPicks = null)
    {
        var expected = installed;
        var prefix = new List<UiPick>(desired.Count);
        for (var index = 0; index < desired.Count; index++)
        {
            if (index > 0)
                betweenPicks?.Invoke(index);
            var feature = (Feature)features[index];
            var mark = desired[index].Mark;
            if (!MayMutate(expected.Document, checkpoint, () => expected.Matches(scope, UiSelection.Capture(scope, doc), doc)))
                return SelectionInterruption(expected.Document, checkpoint);

            if (!feature.Select2(index > 0, mark))
                return UiDisposition.Ambiguous;

            // Read the state the worker intended to install, not an arbitrary post-call state.
            // Any unexpected pick, activation, or interactive signal invalidates this sequence.
            prefix.Add(desired[index]);
            expected = new(installed.Document, prefix.ToArray());
            var afterCall = events.Read();
            if (afterCall.Activation != checkpoint.Activation ||
                afterCall.UserSelection != checkpoint.UserSelection ||
                !expected.Matches(scope, UiSelection.Capture(scope, doc), doc) ||
                afterCall != events.Read())
                return SelectionInterruption(expected.Document, checkpoint);
            checkpoint = afterCall;
        }
        return UiDisposition.RestoreWorkerState;
    }

    internal UiDisposition InspectSelection(ModelDoc2 doc, UiSelection baseline, UiSelection? installed,
        PartUiObservation.Sample checkpoint)
    {
        var before = events.Read();
        var current = UiSelection.Capture(scope, doc);
        var active = scope.Active(app);
        var sameBaseline = baseline.Matches(scope, current, doc);
        var sameInstalled = installed?.Matches(scope, current, doc) == true;
        var after = events.Read();
        if (after != before)
            return UiDisposition.Ambiguous;
        var evidence = active == current.Document && after.ShowsInteractivePickAfter(checkpoint)
            ? UiEvidence.PositiveUserAction
            : installed is not null && after == checkpoint ? UiEvidence.UninterruptedWorkerAction : UiEvidence.Unattributed;
        return UiOwnership.Decide(sameBaseline, sameInstalled, evidence);
    }

    internal UiDisposition RestoreActivation(UiDocument? baseline, UiDocument installed,
        PartUiObservation.Sample checkpoint, UiDocument? corroboratingPart, bool shownForUser = false,
        bool restoreOwned = true)
    {
        var before = events.Read();
        var active = scope.Active(app);
        var after = events.Read();
        if (before != after)
            return UiDisposition.Ambiguous;
        var evidence = active is not null && active == corroboratingPart && after.ShowsActiveTakeoverAfter(checkpoint)
            ? UiEvidence.PositiveUserAction
            : after == checkpoint ? UiEvidence.UninterruptedWorkerAction : UiEvidence.Unattributed;
        var disposition = UiOwnership.DecideActivation(baseline, installed, active, evidence, shownForUser);
        if (disposition != UiDisposition.RestoreWorkerState || !restoreOwned)
            return disposition;

        var inventory = scope.Inventory(app);
        if (baseline is null || !inventory.Contains(baseline) ||
            inventory.Count(doc => StringComparer.OrdinalIgnoreCase.Equals(doc.Title, baseline.Title)) != 1)
            return UiDisposition.Ambiguous;
        var title = baseline.Title;
        int errors = 0;
        if (!MayMutate(installed, checkpoint))
            return UiDisposition.Ambiguous;
        var activated = app.ActivateDoc3(title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
        try
        {
            return errors == 0 && scope.Active(app) == baseline && events.Read().UserSelection == checkpoint.UserSelection
                ? UiDisposition.RestoreWorkerState
                : UiDisposition.Ambiguous;
        }
        finally { ComObjects.Release(activated); }
    }

    internal bool MayMutate(UiDocument? expectedActive, PartUiObservation.Sample checkpoint,
        Func<bool>? expectedState = null) =>
        (expectedState is null || expectedState()) &&
        InteractivePrecheck.FindBusy(app, pid) is null &&
        scope.Active(app) == expectedActive &&
        checkpoint == events.Read();

    private UiDisposition SelectionInterruption(UiDocument document, PartUiObservation.Sample checkpoint) =>
        scope.Active(app) == document && events.Read().ShowsInteractivePickAfter(checkpoint)
            ? UiDisposition.UserTookOver
            : UiDisposition.Ambiguous;
}
