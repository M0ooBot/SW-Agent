#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Disposable selection and activation evidence, collected through the real worker on its STA.</summary>
internal static class UiOwnershipProbeJob
{
    private static HandProbe? _hand;

    internal static JsonObject Run(ISldWorks app, JsonElement payload)
    {
        var args = new Payload(payload, "uiOwnershipProbe");
        var pid = args.RequiredInt("pid", 1, int.MaxValue);
        var action = args.OptionalChoice("action", "automatic", "automatic", "prepareHand", "sampleHand", "closeHand");
        args.RejectUnknown();
        Require(pid == app.GetProcessID(), "The worker is attached to the wrong process.");
        if (action == "prepareHand")
            return PrepareHand(app, pid);
        if (action == "sampleHand")
            return SampleHand(app);
        if (action == "closeHand")
            return CloseHand(app);
        Require(pid == app.GetProcessID() && app.GetDocumentCount() == 0 && UiDocument.Active(app) is null,
            "The pinned SolidWorks instance must be empty.");
        CheckIdle(app, pid);
        var template = app.GetDocumentTemplate((int)swDocumentTypes_e.swDocPART, "", 0, 0, 0);
        Require(!string.IsNullOrEmpty(template), "No part template is available.");
        ModelDoc2? first = null, second = null;
        try
        {
            first = NewPart(app, template);
            using var events = new PartUiObservation(app, (PartDoc)first);
            var beforeApiSelection = events.Read();
            var planes = PlaneNames(first);
            Pick(app, pid, first, planes, [0, 1], [2, 4]);
            var baseline = UiSelection.Capture(first);

            Pick(app, pid, first, planes, [0, 2], [2, 4]);
            var installed = UiSelection.Capture(first);
            var afterApiSelection = events.Read();
            Require(afterApiSelection.UserSelection == beforeApiSelection.UserSelection,
                 $"Programmatic selection changed evidence from {beforeApiSelection} to {afterApiSelection}.");
            Require(baseline.Picks.Count == 2 && installed.Picks.Count == 2 && !baseline.Matches(installed, first),
                "Equal counts must preserve the difference between the ordered entities.");

            Pick(app, pid, first, planes, [1, 0], [4, 2]);
            var reversed = UiSelection.Capture(first);
            Require(reversed.Picks.Count == 2 && !baseline.Matches(reversed, first), "Selection order must matter.");

            Pick(app, pid, first, planes, [0, 1], [4, 2]);
            var differentMarks = UiSelection.Capture(first);
            Require(differentMarks.Picks.Count == 2 && !baseline.Matches(differentMarks, first), "Selection marks must matter.");

            Pick(app, pid, first, planes, [0, 2], [2, 4]);
            var checkpoint = events.Read();
            var beforeCleanup = UiSelection.Capture(first);
            Require(UiOwnership.Decide(baseline.Matches(beforeCleanup, first), installed.Matches(beforeCleanup, first),
                checkpoint == events.Read() ? UiEvidence.UninterruptedWorkerAction : UiEvidence.Unattributed)
                == UiDisposition.RestoreWorkerState, "The worker pick should be restorable.");
            RestoreFeatures(app, pid, first, baseline, installed, events, checkpoint);
            Require(baseline.Matches(UiSelection.Capture(first), first), "The original ordered selection did not return.");

            second = NewPart(app, template);
            var secondDocument = UiDocument.Of(second);
            var activationCheckpoint = events.Read();
            Require(UiDocument.Active(app) == secondDocument, "The second part should now be active.");
            var snapshot = UiSessionSnapshot.Capture(app);
            var inactive = snapshot.Documents.Single(state => state.Selection.Document == baseline.Document).Selection;
            Require(snapshot.Active == secondDocument && baseline.Matches(inactive, first) && UiDocument.Active(app) == secondDocument,
                "Reading the inactive selection must preserve the active window and selection.");

            var activeNow = UiDocument.Active(app);
            var activation = UiOwnership.DecideActivation(baseline.Document, secondDocument, activeNow,
                activationCheckpoint == events.Read() ? UiEvidence.UninterruptedWorkerAction : UiEvidence.Unattributed);
            Require(activation == UiDisposition.RestoreWorkerState, "The worker activation should be restorable.");
            CheckIdle(app, pid);
            Require(UiDocument.Active(app) == secondDocument && activationCheckpoint == events.Read(),
                "The active-window checkpoint was superseded.");
            Activate(app, first);
            var noPriorActive = UiOwnership.DecideActivation(null, baseline.Document, UiDocument.Active(app),
                UiEvidence.UninterruptedWorkerAction, shownForUser: true);
            Require(noPriorActive == UiDisposition.KeepShownWindow, "A legitimately shown window should remain active.");
            Require(baseline.Matches(UiSelection.Capture(first), first), "Reactivation changed the baseline selection.");

            CheckIdle(app, pid);
            first.ClearSelection2(true); // Deliberately untracked/raw mutation on the disposable fixture only.
            var raw = UiSelection.Capture(first);
            var afterRaw = events.Read();
            Require(afterRaw.UserSelection == beforeApiSelection.UserSelection,
                "Raw clearing must not generate interactive selection evidence.");
            var ambiguity = UiOwnership.Decide(baseline.Matches(raw, first), installed.Matches(raw, first), UiEvidence.Unattributed);
            Require(ambiguity == UiDisposition.Ambiguous && raw.Picks.Count == 0 &&
                raw.Matches(UiSelection.Capture(first), first), "Raw clearing must be diagnosed and left alone.");
            Require(UiOwnership.Decide(false, true, UiEvidence.Unattributed) == UiDisposition.Ambiguous,
                "An exact match alone must not re-establish ownership.");

            return new JsonObject
            {
                ["revision"] = app.RevisionNumber(),
                ["equalCountIdentityChanged"] = true,
                ["equalCountOrderChanged"] = true,
                ["equalCountMarksChanged"] = true,
                ["restoredMarks"] = new JsonArray(baseline.Picks.Select(pick => (JsonNode?)JsonValue.Create(pick.Mark)).ToArray()),
                ["inactiveSelectionObserved"] = true,
                ["workerActivationRestored"] = true,
                ["apiSelectionNotices"] = afterApiSelection.Selection,
                ["rawClearNotices"] = afterRaw.Selection,
                ["interactiveNotices"] = afterRaw.UserSelection,
                ["activationNotices"] = afterRaw.Activation,
                ["rawClear"] = ambiguity.ToString(),
                ["rawClearPreserved"] = true,
                ["matchingInstalledWithoutAttribution"] = UiDisposition.Ambiguous.ToString(),
                ["noPriorActiveDisposition"] = noPriorActive.ToString(),
            };
        }
        finally
        {
            CloseFixture(app, second);
            CloseFixture(app, first);
            Require(app.GetDocumentCount() == 0 && UiDocument.Active(app) is null, "A probe fixture remained open.");
        }
    }

    private sealed record HandProbe(ModelDoc2 First, ModelDoc2 Second, UiSelection Baseline,
        UiDocument WorkerActive, PartUiObservation Events, PartUiObservation.Sample Checkpoint);

    private static JsonObject PrepareHand(ISldWorks app, int pid)
    {
        Require(_hand is null && app.GetDocumentCount() == 0 && UiDocument.Active(app) is null,
            "The pinned SolidWorks instance must be empty.");
        CheckIdle(app, pid);
        var template = app.GetDocumentTemplate((int)swDocumentTypes_e.swDocPART, "", 0, 0, 0);
        ModelDoc2? first = null, second = null;
        PartUiObservation? observation = null;
        try
        {
            first = NewPart(app, template);
            var planes = PlaneNames(first);
            Pick(app, pid, first, planes, [0, 1], [2, 4]);
            var baseline = UiSelection.Capture(first);
            second = NewPart(app, template);
            var workerActive = UiDocument.Of(second);
            Require(UiDocument.Active(app) == workerActive, "The worker fixture is not active.");
            observation = new PartUiObservation(app, (PartDoc)first);
            _hand = new(first, second, baseline, workerActive, observation, observation.Read());
            return new JsonObject
            {
                ["active"] = workerActive.Title,
                ["switchTo"] = baseline.Document.Title,
                ["selectPlane"] = planes[2],
            };
        }
        catch
        {
            observation?.Dispose();
            try { CloseFixture(app, second); }
            finally { CloseFixture(app, first); }
            throw;
        }
    }

    private static JsonObject SampleHand(ISldWorks app)
    {
        var hand = _hand ?? throw new InvalidOperationException("The hand probe is not armed.");
        var before = hand.Events.Read();
        var active = UiDocument.Active(app);
        var selected = UiSelection.Capture(hand.First);
        var changed = !hand.Baseline.Matches(selected, hand.First);
        var activeAgain = UiDocument.Active(app);
        var after = hand.Events.Read();
        var coherent = before == after && active == activeAgain;
        var selectionEvidence = coherent && after.ShowsInteractivePickAfter(hand.Checkpoint)
            ? UiEvidence.PositiveUserAction : UiEvidence.Unattributed;
        var activationEvidence = coherent && active == hand.Baseline.Document && after.ShowsActiveTakeoverAfter(hand.Checkpoint)
            ? UiEvidence.PositiveUserAction : UiEvidence.Unattributed;
        return new JsonObject
        {
            ["active"] = active?.Title,
            ["selectionChanged"] = changed,
            ["selectionCount"] = selected.Picks.Count,
            ["selectionDisposition"] = UiOwnership.Decide(!changed, false, selectionEvidence).ToString(),
            ["activationDisposition"] = UiOwnership.DecideActivation(hand.Baseline.Document, hand.WorkerActive, active, activationEvidence).ToString(),
            ["activationSignal"] = after.Activation,
            ["selectionSignal"] = after.Selection,
            ["interactiveSelectionSignal"] = after.UserSelection,
            ["coherent"] = coherent,
        };
    }

    private static JsonObject CloseHand(ISldWorks app)
    {
        var hand = _hand ?? throw new InvalidOperationException("The hand probe is not armed.");
        _hand = null;
        try { hand.Events.Dispose(); }
        finally
        {
            try { CloseFixture(app, hand.Second); }
            finally { CloseFixture(app, hand.First); }
        }
        Require(app.GetDocumentCount() == 0, "A hand probe fixture remained open.");
        return new JsonObject { ["openDocuments"] = 0 };
    }

    private static ModelDoc2 NewPart(ISldWorks app, string template) =>
        app.NewDocument(template, 0, 0, 0) as ModelDoc2 ??
        throw new InvalidOperationException("SolidWorks did not create the disposable part.");

    private static void CloseFixture(ISldWorks app, ModelDoc2? model)
    {
        if (model is null)
            return;
        try
        {
            if (model.GetPathName().Length == 0 && !model.GetSaveFlag())
                app.QuitDoc(model.GetTitle());
            else
                throw new InvalidOperationException("The disposable part changed outside the probe and was left open.");
        }
        finally { ComObjects.Release(model); }
    }

    private static string[] PlaneNames(ModelDoc2 doc)
    {
        var names = new List<string>();
        var current = doc.FirstFeature() as Feature;
        while (current is not null)
        {
            var feature = current;
            try
            {
                if (feature.GetTypeName2() == "RefPlane")
                    names.Add(feature.Name);
                if (names.Count == 3)
                    return names.ToArray();
                current = feature.GetNextFeature() as Feature;
            }
            finally { ComObjects.Release(feature); }
        }
        throw new InvalidOperationException("The disposable part has fewer than three reference planes.");
    }

    private static void Pick(ISldWorks app, int pid, ModelDoc2 doc, string[] planes, int[] order, int[] marks)
    {
        CheckIdle(app, pid);
        Require(UiDocument.Active(app) == UiDocument.Of(doc), "The probe part is no longer active.");
        for (var index = 0; index < order.Length; index++)
        {
            var feature = ((PartDoc)doc).FeatureByName(planes[order[index]]) as Feature;
            try { Require(feature?.Select2(index > 0, marks[index]) == true, "A reference plane could not be selected."); }
            finally { ComObjects.Release(feature); }
        }
    }

    private static void RestoreFeatures(ISldWorks app, int pid, ModelDoc2 doc, UiSelection baseline, UiSelection installed,
        PartUiObservation events, PartUiObservation.Sample checkpoint)
    {
        var extension = doc.Extension;
        var features = new List<object>();
        try
        {
            foreach (var pick in baseline.Picks)
            {
                var entity = extension.GetObjectByPersistReference3(pick.Entity, out var status);
                if (entity is not null)
                    features.Add(entity);
                Require(status == 0 && entity is Feature, "A saved pick cannot be restored as a feature.");
            }
            CheckIdle(app, pid);
            Require(UiDocument.Active(app) == baseline.Document && installed.Matches(UiSelection.Capture(doc), doc) &&
                checkpoint == events.Read(),
                "The worker no longer owns the installed selection.");
            for (var index = 0; index < features.Count; index++)
                Require(((Feature)features[index]).Select2(index > 0, baseline.Picks[index].Mark), "A saved pick could not be restored.");
        }
        finally
        {
            foreach (var feature in features)
                ComObjects.Release(feature);
            ComObjects.Release(extension);
        }
    }

    private static void Activate(ISldWorks app, ModelDoc2 doc)
    {
        int errors = 0;
        var activated = app.ActivateDoc3(doc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
        try { Require(errors == 0 && UiDocument.Active(app) == UiDocument.Of(doc), $"Activation failed ({errors})."); }
        finally { ComObjects.Release(activated); }
    }

    private static void CheckIdle(ISldWorks app, int pid)
    {
        if (InteractivePrecheck.FindBusy(app, pid) is { } busy)
            throw new InvalidOperationException($"SolidWorks is busy: {busy}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
#endif
