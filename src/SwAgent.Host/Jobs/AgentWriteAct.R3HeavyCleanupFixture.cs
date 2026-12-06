#if DEBUG
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    private JsonObject CreateR3HeavyCleanupFixture(OutputDirectory work, string lease)
    {
        if (_plan.Route != AgentWritePlan.CreatePart || captureJournal is null ||
            AgentDocuments.Inventory(_app).Length != 0 || _app.GetDocumentCount() != 0)
            throw new IOException("The R3 heavy fixture requires an empty pinned Debug create-part cohort.");
        var group = AgentAcceptanceFixture.ConsumeR3TemplateGroup(data, instance, lease);
        using var directory = AgentAcceptanceFixture.PinR3Templates(group);
        var pins = new List<OutputDirectory.OutputFile>();
        try
        {
            foreach (var template in group.Templates)
                pins.Add(directory.OpenForBackup(Path.GetFileName(template.Path)));
            return CreateR3HeavyCleanupFromPinnedTemplates(work, group, directory, pins);
        }
        finally
        {
            foreach (var pin in pins)
                pin.Dispose();
        }
    }

    private JsonObject CreateR3HeavyCleanupFromPinnedTemplates(OutputDirectory work,
        AgentAcceptanceFixture.R3TemplateGroup group, OutputDirectory directory, List<OutputDirectory.OutputFile> pins)
    {
        var paths = group.Templates.Select(template => template.Path).ToArray();
        // NewDocument intentionally reopens each template. All four deny-write/delete handles
        // stay pinned while the data-only witness observes those reopens and fences completion.
        using var observation = FileWriteObservation.ArmForPinnedFixtureReopen(paths, cancel);
        observation.CaptureBaseline(cancel);
        foreach (var (template, pin) in group.Templates.Zip(pins))
            RequireTemplate(template, pin);
        var created = new List<AgentDocumentArtifact>();
        var journal = captureJournal ?? throw new IOException("No originating ownership journal was installed.");
        Start();
        foreach (var (template, pinned) in group.Templates.Zip(pins))
        {
            RequireInventory();
            RequireTemplate(template, pinned);
            RequireHolding();
            object? candidate = null;
            AgentDocumentState? observed = null;
            string? ownedReference = null;
            try
            {
                candidate = _app.NewDocument(template.Path, 0, 0, 0);
                if (candidate is not ModelDoc2 model)
                    throw new IOException("The private native template returned no model.");
                var document = AgentDocuments.Observe(_app, model);
                if (created.Any(item => item.Document.DocumentRef == document.DocumentRef))
                    throw new IOException("SolidWorks returned an existing owned fixture document.");
                observed = document;
                if (candidate is not PartDoc part || document is not { Path.Length: 0, Visible: true, Type: 1 } ||
                    document.Configuration != template.Configuration || AgentDocuments.BodyCount(part) != 1)
                    throw new IOException("The private native template did not create an exact visible untitled single-solid part.");
                var evidence = AgentAcceptanceFixture.ReadR3Content(model, document, template.Teeth,
                    template.EquationDrivenCurves, template.Arcs, cancel);
                if (AgentDocuments.ContentHash(evidence.Content) != template.ContentSha256 ||
                    evidence.Arcs != template.Arcs ||
                    pinned.ReadCurrentState() != pinned.State)
                    throw new IOException("The fresh untitled gear does not match the independently verified native template.");
                RequireInventory(document);
                RequireHolding();
                ownedReference = AgentDocuments.Own(_app, request.ChangeId, document,
                    () => hold.IsHolding, request.OwnerSessionId, cancel);
                var artifact = AgentDocuments.CapturedArtifact(ownedReference) ??
                    throw new IOException("No normal originating ownership record was installed for the created part.");
                var artifactRef = artifact.ArtifactRef;
                report(new("artifactRetained", artifactRef, document.DocumentRef));
                created.Add(artifact);
                RecordOwnership(artifact);
                var refusal = AgentDocuments.CleanupProofRefusal(artifactRef);
                report(AgentDocuments.CleanupProofFinding(artifactRef, refusal, document.Stamp));
                foreach (var entry in AgentDocuments.ArtifactCaptureTiming(artifactRef))
                    journal.Record($"{artifactRef}.capture[1].{entry.CallSite}", entry.Milliseconds);
                if (refusal is not null || AgentDocuments.ArtifactCaptureMilliseconds(artifactRef) is not { } milliseconds)
                    throw new IOException(refusal ?? "No measured cleanup witness was installed.");
                journal.RecordOwnedCapture(artifact, milliseconds);
                RequireTemplate(template, pinned);
                RequireInventory();
            }
            catch (Exception error) when (ownedReference is null)
            {
                ClosedStepAct.InspectFailedWrite(work.Path, () => ReconcileAllocation(template, observed, error), report);
                throw;
            }
            finally { ComObjects.Release(candidate); }
        }
        Verify();
        RequireInventory();
        foreach (var (template, pin) in group.Templates.Zip(pins))
            RequireTemplate(template, pin);
        var findings = observation.Verify(cancel);
        foreach (var finding in findings)
        {
            var nativeError = finding.NativeError?.ToString(CultureInfo.InvariantCulture) ?? "none";
            report(new("r3HeavyTemplateObservation", finding.Path,
                $"{finding.Kind}: {finding.Evidence} (native error: {nativeError})."));
        }
        if (findings.Count != 0)
            throw new IOException("The continuous observation of the pinned heavy cleanup templates failed during ownership creation.");
        var memberOrder = group.Templates.Select(template => template.Label);
        return new JsonObject
        {
            ["summary"] = "Created four independently verified untitled heavy parts under one originating change.",
            ["artifacts"] = JsonSerializer.SerializeToNode(created, Wire),
            ["result"] = new JsonObject
            {
                ["nativeTemplateGeometryVerified"] = true,
                ["labels"] = JsonSerializer.SerializeToNode(memberOrder, Wire),
                ["templateContentSha256"] = JsonSerializer.SerializeToNode(group.Templates.Select(template => template.ContentSha256), Wire),
                ["teeth"] = JsonSerializer.SerializeToNode(group.Templates.Select(template => template.Teeth), Wire),
                ["equationDrivenCurves"] = JsonSerializer.SerializeToNode(group.Templates.Select(template => template.EquationDrivenCurves), Wire),
                ["arcs"] = JsonSerializer.SerializeToNode(group.Templates.Select(template => template.Arcs), Wire),
            },
        };

        void ReconcileAllocation(AgentAcceptanceFixture.R3Template template, AgentDocumentState? observed, Exception failure)
        {
            var disposition = "open-state-unconfirmed";
            AgentDocumentState[]? unmatched = null;
            if (hold.IsHolding && !cancel.IsCancellationRequested)
            {
                try
                {
                    var known = created.Select(item => item.Document.DocumentRef).ToHashSet(StringComparer.Ordinal);
                    var inventory = AgentDocuments.Inventory(_app);
                    if (inventory.Length == _app.GetDocumentCount() && hold.IsHolding && !cancel.IsCancellationRequested)
                    {
                        unmatched = inventory.Where(document => !known.Contains(document.DocumentRef)).ToArray();
                        disposition = unmatched.Length == 0 ? "no-unowned-document-observed" : "unowned-documents-retained";
                    }
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    // The failed native allocation may have returned no handle or disconnected CAD.
                    // Preserve the last exact observation and leave any uncertain documents untouched.
                }
            }

            var detail = JsonSerializer.Serialize(new
            {
                changeId = request.ChangeId,
                template.Label,
                template.Path,
                disposition,
                lastObservedDocument = observed,
                unmatchedOpenDocuments = unmatched,
                reason = VerifiedReadFindings.Diagnosis(failure),
            }, Wire);
            report(new("r3HeavyAllocationInterrupted", observed?.DocumentRef ?? template.Label, detail));
            work.RequireCurrent();
            AtomicFile.Write(Path.Combine(work.Path, $"r3-heavy-interruption-{template.Label}.json"),
                System.Text.Encoding.UTF8.GetBytes(detail), flushToDisk: true, overwrite: false);
        }

        void RequireInventory(AgentDocumentState? candidate = null)
        {
            RequireHolding();
            var expected = created.Select(item => item.Document).ToHashSet();
            if (candidate is not null)
                expected.Add(candidate);
            if (!AgentDocuments.Inventory(_app).ToHashSet().SetEquals(expected) ||
                _app.GetDocumentCount() != expected.Count)
                throw new IOException("The live heavy fixture inventory escaped its exact owned scratch scope.");
        }

        void RequireTemplate(AgentAcceptanceFixture.R3Template template, OutputDirectory.OutputFile pin) =>
            AgentAcceptanceFixture.RequireR3Template(directory, template, pin.ReadCurrentState());
    }
}
#endif
