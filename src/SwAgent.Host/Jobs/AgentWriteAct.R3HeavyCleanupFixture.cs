#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    private JsonObject CreateR3HeavyCleanupFixture(string lease)
    {
        if (_plan.Route != AgentWritePlan.CreatePart || captureJournal is null ||
            AgentDocuments.Inventory(_app).Length != 0 || _app.GetDocumentCount() != 0)
            throw new IOException("The R3 heavy fixture requires an empty pinned Debug create-part cohort.");
        var group = AgentAcceptanceFixture.ConsumeR3TemplateGroup(data, instance, lease);
        using var directory = AgentAcceptanceFixture.PinR3Templates(group);
        var paths = group.Templates.Select(template => template.Path).ToArray();
        using var observation = FileWriteObservation.Arm(paths, cancel);
        observation.CaptureBaseline(cancel);
        foreach (var template in group.Templates)
            RequireTemplate(template);
        var created = new List<AgentDocumentArtifact>();
        Start();
        foreach (var template in group.Templates)
        {
            RequireInventory();
            RequireTemplate(template);
            using var pinned = directory.OpenForBackup(Path.GetFileName(template.Path));
            RequireHolding();
            var candidate = _app.NewDocument(template.Path, 0, 0, 0);
            try
            {
                if (candidate is not PartDoc part || candidate is not ModelDoc2 model ||
                    AgentDocuments.Observe(_app, model) is not { Path.Length: 0, Visible: true, Type: 1 } document ||
                    document.Configuration != template.Configuration ||
                    created.Any(item => item.Document.DocumentRef == document.DocumentRef) || AgentDocuments.BodyCount(part) != 1)
                    throw new IOException("The private native template did not create an exact visible untitled single-solid part.");
                var evidence = AgentAcceptanceFixture.ReadR3Content(model, document, template.Teeth,
                    template.EquationDrivenCurves, template.Arcs, cancel);
                if (AgentDocuments.ContentHash(evidence.Content) != template.ContentSha256 ||
                    evidence.Arcs != template.Arcs ||
                    pinned.ReadCurrentState() != pinned.State)
                    throw new IOException("The fresh untitled gear does not match the independently verified native template.");
                RequireInventory(document);
                RequireHolding();
                var artifactRef = AgentDocuments.Own(_app, request.ChangeId, document,
                    () => hold.IsHolding, request.OwnerSessionId, RecordOwnership, cancel);
                var artifact = AgentDocuments.CapturedArtifact(artifactRef) ??
                    throw new IOException("No normal originating ownership record was installed for the created part.");
                created.Add(artifact);
                var refusal = AgentDocuments.CleanupProofRefusal(artifactRef);
                report(new("artifactRetained", artifactRef, document.DocumentRef));
                report(AgentDocuments.CleanupProofFinding(artifactRef, refusal, document.Stamp));
                foreach (var entry in AgentDocuments.ArtifactCaptureTiming(artifactRef))
                    captureJournal.Record($"{artifactRef}.capture[1].{entry.CallSite}", entry.Milliseconds);
                if (refusal is not null || AgentDocuments.ArtifactCaptureMilliseconds(artifactRef) is not { } milliseconds)
                    throw new IOException(refusal ?? "No measured cleanup witness was installed.");
                captureJournal.RecordOwnedCapture(artifact, milliseconds);
                RequireTemplate(template);
                RequireInventory();
            }
            finally { ComObjects.Release(candidate); }
        }
        Verify();
        RequireInventory();
        foreach (var template in group.Templates)
            RequireTemplate(template);
        if (observation.Verify(cancel).Count != 0)
            throw new IOException("A template backing the heavy cleanup fixture changed during ownership creation.");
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

        void RequireTemplate(AgentAcceptanceFixture.R3Template template) =>
            AgentAcceptanceFixture.RequireR3Template(directory, template);
    }
}
#endif
