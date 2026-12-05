#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    private JsonObject CreateR3HeavyCleanupFixture(string lease)
    {
        if (_plan.Route != AgentWritePlan.CreatePart || data.Instance is not { } fixtureInstance ||
            _plan.Request.Purpose != "R3 private heavy cleanup fixture" || _plan.Request.Targets.Length != 0 ||
            !Guid.TryParseExact(lease, "N", out _) || captureJournal is null ||
            AgentDocuments.Inventory(_app).Length != 0 || _app.GetDocumentCount() != 0)
            throw new IOException("The R3 heavy fixture requires an empty pinned Debug create-part cohort.");
        var group = AgentAcceptanceFixture.OpenR3TemplateGroup(fixtureInstance, new(instance.Pid, instance.Started), lease);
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
            RequireHolding();
            var candidate = _app.NewDocument(template.Path, 0, 0, 0);
            try
            {
                if (candidate is not PartDoc part || candidate is not ModelDoc2 model ||
                    AgentDocuments.Observe(_app, model) is not { Path.Length: 0, Visible: true, Type: 1 } document ||
                    document.Configuration != template.Configuration ||
                    created.Any(item => item.Document.DocumentRef == document.DocumentRef) || AgentDocuments.BodyCount(part) != 1)
                    throw new IOException("The private native template did not create an exact visible untitled single-solid part.");
                var artifactRef = AgentDocuments.Own(_app, request.ChangeId, document,
                    () => hold.IsHolding, request.OwnerSessionId, RecordOwnership, cancel);
                var artifact = AgentDocuments.CapturedArtifact(artifactRef) ??
                    throw new IOException("No normal originating ownership record was installed for the created part.");
                created.Add(artifact);
                if (AgentDocuments.ArtifactCaptureMilliseconds(artifactRef) is not { } milliseconds ||
                    AgentDocuments.CleanupProofRefusal(artifactRef) is { } refusal)
                    throw new IOException(AgentDocuments.CleanupProofRefusal(artifactRef) ?? "No measured cleanup witness was installed.");
                foreach (var entry in AgentDocuments.ArtifactCaptureTiming(artifactRef))
                    captureJournal.Record($"{artifactRef}.capture[1].{entry.CallSite}", entry.Milliseconds);
                captureJournal.RecordOwnedCapture(artifact, milliseconds);
                report(new("artifactRetained", artifactRef, document.DocumentRef));
                report(AgentDocuments.CleanupProofFinding(artifactRef, null, document.Stamp));

                if (AgentAcceptanceFixture.R3ExactHash(model, template.Configuration, cancel) != template.ContentSha256)
                    throw new IOException("The fresh owned part does not match the independently verified native template.");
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
            },
        };

        void RequireInventory()
        {
            RequireHolding();
            if (!AgentDocuments.Inventory(_app).ToHashSet().SetEquals(created.Select(item => item.Document)) ||
                _app.GetDocumentCount() != created.Count)
                throw new IOException("The live heavy fixture inventory escaped its exact owned scratch scope.");
        }

        void RequireTemplate(AgentAcceptanceFixture.R3Template template)
        {
            if (FileFingerprint.Read(template.Path) != template.File)
                throw new IOException("The approved private heavy template identity or digest changed.");
        }
    }
}
#endif
