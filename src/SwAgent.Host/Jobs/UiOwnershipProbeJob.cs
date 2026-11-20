#if DEBUG
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swcommands;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Disposable selection and activation evidence through the real worker STA.</summary>
internal static class UiOwnershipProbeJob
{
    private static Probe? _hand;

    internal static JsonObject Run(ISldWorks app, JsonElement payload)
    {
        var args = new Payload(payload, "uiOwnershipProbe");
        var pid = args.RequiredInt("pid", 1, int.MaxValue);
        var action = args.OptionalChoice("action", "automatic", "automatic", "prepareHand", "sampleHand", "closeHand");
        args.RejectUnknown();
        Require(pid == app.GetProcessID(), "The worker is attached to the wrong process.");
        if (action == "sampleHand")
            return (_hand ?? throw new InvalidOperationException("The hand probe is not armed.")).SampleHand();
        if (action == "closeHand")
        {
            var hand = _hand ?? throw new InvalidOperationException("The hand probe is not armed.");
            _hand = null;
            return hand.Close();
        }

        Require(_hand is null && app.GetDocumentCount() == 0, "The pinned SolidWorks instance must be empty.");
        var probe = new Probe(app, pid);
        return probe.Run(action == "prepareHand");
    }

    private sealed record Fixture(ModelDoc2 Model, UiDocument Identity, int Stamp);

    // Close releases the scope and observers on the STA and returns the cleanup outcome.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable")]
    private sealed class Probe(ISldWorks app, int pid)
    {
        private readonly UiDocumentScope _scope = new();
        private readonly List<Fixture> _owned = [];
        private PartUiObservation? _events;
        private UiCleanup? _cleanup;
        private UiSelection? _baseline;
        private PartUiObservation.Sample _handCheckpoint;

        internal JsonObject Run(bool hand)
        {
            Exception? fault = null;
            JsonObject? result = null;
            try
            {
                var template = app.GetDocumentTemplate((int)swDocumentTypes_e.swDocPART, "", 0, 0, 0);
                Require(template.Length > 0 && _scope.Active(app) is null, "The probe requires a part template and no active document.");
                var first = NewPart(template, null, null);
                _events = new(app, (PartDoc)first.Model);
                _cleanup = new(app, pid, _scope, _events);
                var planes = PlaneNames(first.Model);
                Pick(first, planes, [0, 1], [2, 4]);
                _baseline = UiSelection.Capture(_scope, first.Model);
                if (hand)
                {
                    var second = NewPart(template, first.Identity, _events.Read());
                    _handCheckpoint = _events.Read();
                    _hand = this;
                    return new JsonObject
                    {
                        ["active"] = second.Identity.Title,
                        ["switchTo"] = first.Identity.Title,
                        ["selectPlane"] = planes[2],
                    };
                }

                result = Automatic(template, first, planes, _baseline);
            }
#pragma warning disable CA1031 // Report the original failure and all independent cleanup failures.
            catch (Exception ex) { fault = ex; }
#pragma warning restore CA1031
            var closed = Close(fault);
            result!["openDocuments"] = closed["openDocuments"]!.DeepClone();
            return result;
        }

        private JsonObject Automatic(string template, Fixture first, string[] planes, UiSelection baseline)
        {
            var doc = first.Model;
            var events = _events!;
            var cleanup = _cleanup!;
            var beforeApi = events.Read();
            Pick(first, planes, [0, 2], [2, 4]);
            var installed = UiSelection.Capture(_scope, doc);
            var afterApi = events.Read();
            Require(afterApi.UserSelection == beforeApi.UserSelection && afterApi.Selection > beforeApi.Selection,
                "Programmatic selection did not produce the expected generic-only evidence.");
            Require(baseline.Picks.Count == 2 && installed.Picks.Count == 2 && !baseline.Matches(_scope, installed, doc),
                "Equal counts must preserve the difference between ordered entities.");

            Pick(first, planes, [1, 0], [4, 2]);
            Require(!baseline.Matches(_scope, UiSelection.Capture(_scope, doc), doc), "Selection order must matter.");
            Pick(first, planes, [0, 1], [4, 2]);
            Require(!baseline.Matches(_scope, UiSelection.Capture(_scope, doc), doc), "Selection marks must matter.");

            Pick(first, planes, [0, 2], [2, 4]);
            var restoreCheckpoint = events.Read();
            Require(cleanup.RestoreSelection(doc, baseline, installed, ref restoreCheckpoint) == UiDisposition.RestoreWorkerState &&
                baseline.Matches(_scope, UiSelection.Capture(_scope, doc), doc), "The original ordered selection did not return.");

            Pick(first, planes, [0, 2], [2, 4]);
            UiSelection? interference = null;
            restoreCheckpoint = events.Read();
            var interrupted = cleanup.RestoreSelection(doc, baseline, installed, ref restoreCheckpoint, _ =>
            {
                RawClear(first);
                interference = UiSelection.Capture(_scope, doc);
            });
            Require(interrupted == UiDisposition.Ambiguous && interference is not null &&
                interference.Matches(_scope, UiSelection.Capture(_scope, doc), doc),
                "The second restore pick must stop and preserve an intervening raw change.");
            Pick(first, planes, [0, 1], [2, 4]);

            var second = NewPart(template, first.Identity, events.Read());
            var activationCheckpoint = events.Read();
            var snapshot = UiSessionSnapshot.Capture(app, _scope);
            var inactive = snapshot.Documents.Single(state => state.Selection.Document == first.Identity).Selection;
            Require(snapshot.Active == second.Identity && baseline.Matches(_scope, inactive, doc) && _scope.Active(app) == second.Identity,
                "Reading the inactive selection must preserve both the active window and the selection.");

            Require(cleanup.RestoreActivation(first.Identity, second.Identity, activationCheckpoint, null) ==
                UiDisposition.RestoreWorkerState && baseline.Matches(_scope, UiSelection.Capture(_scope, doc), doc),
                "The worker activation should restore the previous active document and preserve its picks.");

            var beforeRaw = events.Read();
            RawClear(first);
            var raw = UiSelection.Capture(_scope, doc);
            var afterRaw = events.Read();
            var ambiguity = cleanup.RestoreSelection(doc, baseline, installed, ref beforeRaw);
            Require(afterRaw.UserSelection == beforeRaw.UserSelection && raw.Picks.Count == 0 &&
                ambiguity == UiDisposition.Ambiguous && raw.Matches(_scope, UiSelection.Capture(_scope, doc), doc),
                "Raw clearing must be diagnosed and left alone.");

            Pick(first, planes, [2], [16]);
            var installedOverEmpty = UiSelection.Capture(_scope, doc);
            var emptyCheckpoint = events.Read();
            Require(cleanup.RestoreSelection(doc, raw, installedOverEmpty, ref emptyCheckpoint) ==
                UiDisposition.RestoreWorkerState && raw.Matches(_scope, UiSelection.Capture(_scope, doc), doc),
                "A worker selection installed over an empty list must be removed while ownership is provable.");

            var views = UiPartViews.Capture(app, _scope, first.Identity, second.Identity) ??
                throw new InvalidOperationException("The two original model windows could not be identified.");
            Pick(first, planes, [2], [16]);
            var installedBeforeSwitch = UiSelection.Capture(_scope, doc);
            var switchCheckpoint = events.Read();
            UiSelection? afterSwitch = null;
            var switchedDuringReplay = cleanup.RestoreSelection(doc, baseline, installedBeforeSwitch, ref switchCheckpoint, _ =>
            {
                CheckIdle();
                Require(_scope.Active(app) == first.Identity && !doc.GetSaveFlag() && doc.GetUpdateStamp() == first.Stamp,
                    "The active disposable fixture changed before the window switch.");
                Require(app.RunCommand((int)swCommands_e.swCommands_NewWindow, ""), "SolidWorks did not run New Window.");
                afterSwitch = UiSelection.Capture(_scope, doc);
            }, windowsMatch: () => views == UiPartViews.Capture(app, _scope, first.Identity, second.Identity));
            Require(switchedDuringReplay == UiDisposition.Ambiguous && afterSwitch is not null &&
                _scope.Active(app) == first.Identity && UiPartViews.Capture(app, _scope, first.Identity, second.Identity) is null &&
                afterSwitch.Matches(_scope, UiSelection.Capture(_scope, doc), doc),
                "Selection replay must stop after a switch to another window for the same model.");

            return new JsonObject
            {
                ["revision"] = app.RevisionNumber(),
                ["equalCountIdentityChanged"] = true,
                ["equalCountOrderChanged"] = true,
                ["equalCountMarksChanged"] = true,
                ["restoredMarks"] = new JsonArray(baseline.Picks.Select(pick => (JsonNode?)JsonValue.Create(pick.Mark)).ToArray()),
                ["interveningRawChange"] = interrupted.ToString(),
                ["inactiveSelectionObserved"] = true,
                ["workerActivationRestored"] = true,
                ["apiSelectionNoticeDelta"] = afterApi.SelectionNotices - beforeApi.SelectionNotices,
                ["rawClearNoticeDelta"] = afterRaw.SelectionNotices - beforeRaw.SelectionNotices,
                ["rawClearInteractiveNoticeDelta"] = afterRaw.UserSelectionNotices - beforeRaw.UserSelectionNotices,
                ["rawClear"] = ambiguity.ToString(),
                ["rawClearPreserved"] = true,
                ["restoredEmptySelection"] = true,
                ["samePartWindowSwitchDuringReplay"] = switchedDuringReplay.ToString(),
            };
        }

        internal JsonObject SampleHand()
        {
            var first = _owned[0];
            var second = _owned[1];
            var baseline = _baseline!;
            var cleanup = _cleanup!;
            var before = _events!.Read();
            var active = _scope.Active(app);
            var selected = UiSelection.Capture(_scope, first.Model);
            var selection = cleanup.RestoreSelection(first.Model, baseline, null, ref _handCheckpoint);
            var activation = cleanup.RestoreActivation(first.Identity, second.Identity, _handCheckpoint, first.Identity, restoreOwned: false);
            var preserved = selected.Matches(_scope, UiSelection.Capture(_scope, first.Model), first.Model) &&
                active == _scope.Active(app);
            var after = _events.Read();
            return new JsonObject
            {
                ["active"] = active?.Title,
                ["selectionChanged"] = !baseline.Matches(_scope, selected, first.Model),
                ["selectionCount"] = selected.Picks.Count,
                ["selectionDisposition"] = selection.ToString(),
                ["activationDisposition"] = activation.ToString(),
                ["activationSignal"] = after.Activation,
                ["selectionSignal"] = after.Selection,
                ["interactiveSelectionSignal"] = after.UserSelection,
                ["coherent"] = before == after,
                ["preserved"] = preserved,
            };
        }

        private Fixture NewPart(string template, UiDocument? expectedActive, PartUiObservation.Sample? checkpoint)
        {
            CheckIdle();
            Require(_scope.Active(app) == expectedActive && checkpoint == _events?.Read(), "The active window changed before fixture creation.");
            var created = app.NewDocument(template, 0, 0, 0);
            try
            {
                Require(created is ModelDoc2, "SolidWorks did not create the disposable part.");
                var model = (ModelDoc2)created;
                var fixture = new Fixture(model, _scope.Identify(model), model.GetUpdateStamp());
                _owned.Add(fixture);
                created = null;
                Require(_scope.Active(app) == fixture.Identity, "The new fixture was superseded.");
                return fixture;
            }
            finally { ComObjects.Release(created); }
        }

        private void Pick(Fixture part, string[] planes, int[] order, int[] marks)
        {
            var extension = part.Model.Extension;
            var entities = new List<object>();
            try
            {
                var desired = new List<UiPick>(order.Length);
                for (var index = 0; index < order.Length; index++)
                {
                    var feature = ((PartDoc)part.Model).FeatureByName(planes[order[index]]) as Feature ??
                        throw new InvalidOperationException("A fixture plane was unavailable.");
                    entities.Add(feature);
                    desired.Add(new((int)swSelectType_e.swSelDATUMPLANES, marks[index],
                        UiSelection.Reference(feature, extension, part.Model, index + 1)));
                }
                var checkpoint = _events!.Read();
                var current = UiSelection.Capture(_scope, part.Model);
                Require(_cleanup!.SelectPlanes(part.Model, current, desired, entities, ref checkpoint) == UiDisposition.RestoreWorkerState,
                    "The plane selection was interrupted or could not be installed.");
            }
            finally
            {
                foreach (var entity in entities)
                    ComObjects.Release(entity);
                ComObjects.Release(extension);
            }
        }

        private void RawClear(Fixture part)
        {
            var checkpoint = _events!.Read();
            Require(_cleanup!.MayMutate(part.Identity, checkpoint), "The raw control must run on an idle fixture.");
            part.Model.ClearSelection2(true);
        }

        internal JsonObject Close(Exception? original = null)
        {
            var failures = new List<Exception>();
            if (original is not null)
                failures.Add(original);
            Attempt(() => _events?.Dispose(), failures);
            foreach (var part in Enumerable.Reverse(_owned))
            {
                Attempt(() => CloseFixture(part), failures);
                Attempt(() => ComObjects.Release(part.Model), failures);
            }
            Attempt(_scope.Dispose, failures);
            if (failures.Count == 1)
                ExceptionDispatchInfo.Throw(failures[0]);
            if (failures.Count > 1)
                throw new AggregateException("The UI probe reported multiple failures.", failures);
            return new JsonObject { ["openDocuments"] = app.GetDocumentCount() };
        }

        private void CloseFixture(Fixture part)
        {
            var inventory = _scope.Inventory(app);
            if (!inventory.Any(doc => doc.Identity == part.Identity.Identity))
                return;
            var title = part.Identity.Title;
            Require(inventory.Contains(part.Identity) && part.Identity.Path.Length == 0 &&
                inventory.Count(doc => SameDocumentName(doc, title)) == 1,
                $"The disposable part '{title}' can no longer be uniquely identified and was left open.");
            CheckIdle();
            Require(!part.Model.GetSaveFlag() && part.Model.GetUpdateStamp() == part.Stamp &&
                _scope.Inventory(app).Where(doc => SameDocumentName(doc, title))
                    .SequenceEqual([part.Identity]),
                $"The disposable part '{title}' changed and was left open.");
            app.QuitDoc(title);
            Require(!_scope.Inventory(app).Any(doc => doc.Identity == part.Identity.Identity),
                $"The disposable part '{title}' remained open.");
        }

        private static bool SameDocumentName(UiDocument doc, string title) =>
            StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(doc.Title), title) ||
            StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(doc.Path), title);

        private void CheckIdle()
        {
            if (InteractivePrecheck.FindBusy(app, pid) is { } busy)
                throw new InvalidOperationException($"SolidWorks is busy: {busy}.");
        }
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

    private static void Attempt(Action action, List<Exception> failures)
    {
        try { action(); }
#pragma warning disable CA1031 // Attempt each independent cleanup even when another one fails.
        catch (Exception ex) { failures.Add(ex); }
#pragma warning restore CA1031
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
#endif
