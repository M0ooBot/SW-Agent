using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>Guarded cleanup for the verified part and reference-plane profile.</summary>
internal sealed class UiCleanup(ISldWorks app, int pid, UiDocumentScope scope, PartUiObservation events)
{
    internal UiDisposition RestoreSelection(ModelDoc2 doc, UiSelection baseline, UiSelection? installed,
        ref PartUiObservation.Sample checkpoint, Action<int>? betweenPicks = null, Func<bool>? windowsMatch = null)
    {
        var disposition = InspectSelection(doc, baseline, installed, checkpoint);
        if (disposition != UiDisposition.RestoreWorkerState)
            return disposition;
        if (baseline.Picks.Count == 0)
        {
            // Clearing a selection is permitted only when the worker can still prove it owns
            // the installed list and SolidWorks is idle. A user or command may have taken it.
            if (!MayMutate(baseline.Document, checkpoint,
                () => doc.Visible && installed!.Matches(scope, UiSelection.Capture(scope, doc), doc), windowsMatch: windowsMatch))
                return SelectionInterruption(baseline.Document, checkpoint);

            doc.ClearSelection2(true);
            return CheckSelection(doc, baseline, ref checkpoint, windowsMatch);
        }
        if (baseline.Picks.Any(pick => pick.Type != (int)swSelectType_e.swSelDATUMPLANES))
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
                ref checkpoint, betweenPicks, windowsMatch: windowsMatch);
        }
        finally
        {
            foreach (var entity in entities)
                ComObjects.Release(entity);
            ComObjects.Release(extension);
        }
    }

    internal UiDisposition SelectPlanes(ModelDoc2 doc, UiSelection installed, IReadOnlyList<UiPick> desired,
        IReadOnlyList<object> features, ref PartUiObservation.Sample checkpoint, Action<int>? betweenPicks = null,
        Func<bool>? guard = null, Action? startingMutation = null, Func<bool>? windowsMatch = null)
    {
        var expected = installed;
        var prefix = new List<UiPick>(desired.Count);
        for (var index = 0; index < desired.Count; index++)
        {
            if (index > 0)
                betweenPicks?.Invoke(index);
            var feature = (Feature)features[index];
            var mark = desired[index].Mark;
            if (!MayMutate(expected.Document, checkpoint,
                () => doc.Visible && expected.Matches(scope, UiSelection.Capture(scope, doc), doc),
                guard, throwIfBusy: startingMutation is not null, windowsMatch: windowsMatch))
                return SelectionInterruption(expected.Document, checkpoint);

            startingMutation?.Invoke();
            if (!feature.Select2(index > 0, mark))
                return UiDisposition.Ambiguous;

            // Read the state the worker intended to install, not an arbitrary post-call state.
            // Any unexpected pick, activation, or interactive signal invalidates this sequence.
            prefix.Add(desired[index]);
            expected = new(installed.Document, prefix.ToArray());
            var disposition = CheckSelection(doc, expected, ref checkpoint, windowsMatch);
            if (disposition != UiDisposition.RestoreWorkerState)
                return disposition;
        }
        return UiDisposition.RestoreWorkerState;
    }

    internal static bool SupportsReplay(ModelDoc2 doc, UiSelection selection)
    {
        var extension = doc.Extension;
        try
        {
            foreach (var pick in selection.Picks)
            {
                if (pick.Type != (int)swSelectType_e.swSelDATUMPLANES)
                    return false;
                var entity = extension.GetObjectByPersistReference3(pick.Entity, out var status);
                try
                {
                    if (status != 0 || entity is not Feature)
                        return false;
                }
                finally { ComObjects.Release(entity); }
            }
            return true;
        }
        finally { ComObjects.Release(extension); }
    }

    private UiDisposition CheckSelection(ModelDoc2 doc, UiSelection expected, ref PartUiObservation.Sample checkpoint,
        Func<bool>? windowsMatch)
    {
        var afterCall = events.Read();
        if (afterCall.Activation != checkpoint.Activation ||
            afterCall.UserSelection != checkpoint.UserSelection ||
            !expected.Matches(scope, UiSelection.Capture(scope, doc), doc) ||
            (windowsMatch is not null && !windowsMatch()) ||
            scope.Active(app) != expected.Document || afterCall != events.Read())
            return SelectionInterruption(expected.Document, checkpoint);
        checkpoint = afterCall;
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

        return baseline is not null && TryActivate(installed, baseline, ref checkpoint)
            ? UiDisposition.RestoreWorkerState : UiDisposition.Ambiguous;
    }

    internal bool TryActivate(UiDocument current, UiDocument destination,
        ref PartUiObservation.Sample checkpoint, Func<bool>? guard = null, Action? startingMutation = null,
        PartUiObservation? otherPart = null, Func<bool>? windowsMatch = null)
    {
        var otherBefore = otherPart?.Read();
        if (!MayMutate(current, checkpoint, () => CanActivate(destination) && CanActivate(current),
            () => otherBefore == otherPart?.Read() && (guard is null || guard()),
            throwIfBusy: startingMutation is not null, windowsMatch: windowsMatch))
            return false;

        var errors = 0;
        startingMutation?.Invoke();
        var activated = app.ActivateDoc3(destination.Title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
        try
        {
            var afterCall = events.Read();
            if (errors != 0 || activated is not ModelDoc2 model || scope.Identify(model) != destination ||
                (windowsMatch is not null && !windowsMatch()) ||
                scope.Active(app) != destination || afterCall.UserSelection != checkpoint.UserSelection ||
                otherBefore?.UserSelection != otherPart?.Read().UserSelection ||
                afterCall.ActivationNotices != checkpoint.ActivationNotices + 1 || afterCall != events.Read())
                return false;
            checkpoint = afterCall;
            return true;
        }
        finally { ComObjects.Release(activated); }
    }

    internal bool CanActivate(UiDocument destination)
    {
        var open = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var titles = 0;
            var visible = false;
            foreach (var item in open)
            {
                if (item is not ModelDoc2 model)
                    return false;
                var identity = scope.Identify(model);
                if (MatchesActivationName(destination.Title, identity))
                    titles++;
                if (identity == destination)
                    visible = model.Visible;
            }
            return titles == 1 && visible;
        }
        finally
        {
            foreach (var item in open)
                ComObjects.Release(item);
        }
    }

    internal static bool MatchesActivationName(string title, UiDocument candidate)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        if (names.Equals(title, candidate.Title) || names.Equals(title, Path.GetFileName(candidate.Path)))
            return true;

        // ActivateDoc3 resolves a name without a SolidWorks file extension by filename stem.
        return DocTypes.FromPath(title) == DocType.Other &&
            (names.Equals(title, Path.GetFileNameWithoutExtension(candidate.Path)) ||
                (DocTypes.FromPath(candidate.Title) != DocType.Other &&
                    names.Equals(title, Path.GetFileNameWithoutExtension(candidate.Title))));
    }

    internal bool MayMutate(UiDocument? expectedActive, PartUiObservation.Sample checkpoint,
        Func<bool>? expectedState = null, Func<bool>? guard = null, bool throwIfBusy = false,
        Func<bool>? windowsMatch = null) =>
        CheckMutation(expectedState,
            () => (windowsMatch is null || windowsMatch()) && scope.Active(app) == expectedActive,
            () => InteractivePrecheck.FindBusy(app, pid),
            () => (guard is null || guard()) && checkpoint == events.Read(), throwIfBusy);

    internal static bool CheckMutation(Func<bool>? expectedState, Func<bool>? windowsMatch, Func<string?> findBusy,
        Func<bool> checkOwner, bool throwIfBusy)
    {
        if ((expectedState is not null && !expectedState()) || (windowsMatch is not null && !windowsMatch()))
            return false;
        // The inventory and selection reads may have given a new command time to start.
        var busy = findBusy();
        if (busy is not null)
        {
            if (throwIfBusy)
                throw new UserBusyException(busy);
            return false;
        }

        return checkOwner();
    }

    private UiDisposition SelectionInterruption(UiDocument document, PartUiObservation.Sample checkpoint) =>
        scope.Active(app) == document && events.Read().ShowsInteractivePickAfter(checkpoint)
            ? UiDisposition.UserTookOver
            : UiDisposition.Ambiguous;
}
