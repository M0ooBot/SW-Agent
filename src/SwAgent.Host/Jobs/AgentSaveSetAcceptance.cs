#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Injects a controlled document change into a disposable, explicitly armed acceptance run.</summary>
internal static class AgentSaveSetAcceptance
{
    private const string InstancePrefix = "e3saveset";
    private const string ArmDirectory = "save-set-acceptance";

    internal static bool MeasureReopenedSymmetry(DataRoot data, ISldWorks app, AgentFirstSaveSetTarget[] order)
    {
        if (System.Environment.GetEnvironmentVariable("SW_AGENT_TEST_SAVE_SET_SYMMETRY") is not { } pin ||
            data.Instance is not { Length: 23 } instance || !instance.StartsWith(InstancePrefix, StringComparison.Ordinal) ||
            !instance[InstancePrefix.Length..].All(char.IsAsciiHexDigitLower) ||
            order is not [{ Document.Type: (int)swDocumentTypes_e.swDocPART } target] ||
            !PathIdentity.Comparer.Equals(data.Root, Path.Combine(@"C:\SwAgentSpikes", instance, "p", "AppData",
                "Local", "SwAgentData-" + instance)) ||
            !PathIdentity.Comparer.Equals(target.Destination, Path.Combine(@"C:\SwAgentSpikes", instance + "-output",
                "Symmetric-25.sldprt")))
            return false;
        var generation = FixtureGeneration.Read(app);
        return pin == FormattableString.Invariant($"{generation.Pid}@{generation.Started.UtcTicks}");
    }

    internal static bool MatchesGearDriftPin(string instance, FixtureGeneration generation) =>
        instance.StartsWith(InstancePrefix, StringComparison.Ordinal) && instance.Length == InstancePrefix.Length + 14 &&
        instance[InstancePrefix.Length..].All(char.IsAsciiHexDigitLower) &&
        System.Environment.GetEnvironmentVariable("SW_AGENT_TEST_SAVE_SET_DRIFT") ==
            FormattableString.Invariant($"{generation.Pid}@{generation.Started.UtcTicks}");

    internal static void BeforePrepass(DataRoot data, AgentWriteActRequest request, ISldWorks app,
        AgentFirstSaveSetTarget[] order, Func<bool> holding, CancellationToken cancel) =>
        Apply(data, request, app, order, "prepass", 1, holding, requireHolding: null, cancel);

    internal static void BeforeMember(DataRoot data, AgentWriteActRequest request, ISldWorks app,
        AgentFirstSaveSetTarget[] order, int next, Func<bool> holding, Action requireHolding, CancellationToken cancel)
    {
        if (next == 2)
            Apply(data, request, app, order, "beforeSaveAs", next, holding, requireHolding, cancel);
    }

    private static void Apply(DataRoot data, AgentWriteActRequest request, ISldWorks app,
        AgentFirstSaveSetTarget[] order, string stage, int index, Func<bool> holding, Action? requireHolding, CancellationToken cancel)
    {
        if (data.Instance is not { } instance || !instance.StartsWith(InstancePrefix, StringComparison.Ordinal) ||
            instance.Length != InstancePrefix.Length + 14 || !instance[InstancePrefix.Length..].All(char.IsAsciiHexDigitLower))
            return;
        var directory = Path.Combine(data.Root, ArmDirectory);
        var marker = Path.Combine(directory, request.ChangeId + ".json");
        if (!File.Exists(marker))
            return;
        if (!PathIdentity.Comparer.Equals(data.Root, WritePreflight.Resolve(data.Root)) ||
            !PathIdentity.Comparer.Equals(directory, WritePreflight.Resolve(directory)) ||
            !PathIdentity.Comparer.Equals(marker, WritePreflight.Resolve(marker)) ||
            new FileInfo(marker).Length > 2048)
            throw new IOException("The save-set acceptance marker is not a small file in the exact private data root.");

        using var input = OpenMarker(marker);
        using var json = JsonDocument.Parse(input);
        var fields = new Payload(json.RootElement, "save-set acceptance marker");
        var mode = fields.RequiredString("mode");
        var mutation = fields.RequiredString("mutation");
        var planHash = fields.RequiredString("planHash");
        var nonce = fields.RequiredString("nonce");
        var pid = fields.RequiredInt("pid", 1, int.MaxValue);
        var started = fields.RequiredString("started");
        var targetRef = fields.RequiredString("documentRef");
        fields.RejectUnknown();
        if (mode is not ("prepass" or "beforeSaveAs") || mutation is not ("equation" or "gear-equation" or "dimension" or "relation" or "substitute" or "pause-release" or "pause-stop" or "pause-force") ||
            planHash != request.PlanHash || nonce != request.Nonce ||
            !DateTimeOffset.TryParse(started, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsedStart) ||
            FixtureGeneration.Read(app) != new FixtureGeneration(pid, parsedStart) ||
            request.Plan.Route != AgentWritePlan.FirstSaveSet || order.Length != 3 ||
            order.Any(row => row.Document.Type != (int)swDocumentTypes_e.swDocPART))
            throw new IOException("The save-set acceptance marker does not bind this approved disposable act and process generation.");
        if (mode != stage)
            return;
        var target = order[index];
        if (target.Document.DocumentRef != targetRef)
            throw new IOException("The save-set acceptance marker does not bind the correct ordered member.");

        var approved = AgentFirstSaveSetScope.Read(request.Plan, requirePartEvidence: true);
        if (approved.OutputTree.Length != 0 || request.Plan.Request.Params["overwrite"]?.GetValue<bool>() != false)
            throw new IOException("The acceptance act requires a fresh output tree and an approved no-overwrite scope.");
        var folder = Path.Combine(@"C:\SwAgentSpikes", instance + "-output");
        if (!PathIdentity.Comparer.Equals(folder, WritePreflight.Resolve(folder)) ||
            order.Any(row => !PathIdentity.Comparer.Equals(Path.GetDirectoryName(row.Destination), folder) ||
                !ClosedStepPlan.IsPartLeaf(Path.GetFileName(row.Destination))))
            throw new IOException("The save-set acceptance act requires exact disposable fixture destinations.");
        if (mutation == "substitute" && stage != "prepass" || mutation.StartsWith("pause-", StringComparison.Ordinal) && stage != "beforeSaveAs")
            throw new IOException("The disposable fault does not belong to this acceptance stage.");
        var inventory = AgentDocuments.Inventory(app);
        var written = stage == "prepass" ? 0 : index;
        if (inventory.Length != order.Length || order.Skip(written).Any(row => !inventory.Contains(row.Document)) ||
            order.Take(written).Any(row => !inventory.Any(doc => doc.DocumentRef == row.Document.DocumentRef &&
                PathIdentity.Comparer.Equals(doc.Path, row.Destination) && !doc.Dirty) || !File.Exists(row.Destination)))
            throw new IOException("The open documents do not match the disposable fixture at the mutation point.");

        foreach (var row in order.Skip(written))
        {
            var owned = AgentDocuments.RequireFirstSaveOwner(app, row.Document.DocumentRef, request.OwnerSessionId);
            if (owned.ArtifactRef != row.ArtifactRef || owned.ChangeId != row.OriginatingChangeId)
                throw new IOException("The exact disposable artifact owner or creation identity changed.");
        }

        using var live = AgentDocuments.Resolve(app, targetRef);
        if (live.Model is not PartDoc part || live.State != target.Document)
            throw new IOException("The disposable equation fixture lost its live identity.");
        cancel.ThrowIfCancellationRequested();
        if (!holding())
            throw new IOException("The input hold ended before the disposable equation change.");
        if (mutation == "substitute")
        {
            using var decoy = AgentDocuments.Resolve(app, order[2].Document.DocumentRef);
            File.Delete(marker);
            AgentAcceptanceFixture.SubstituteSaveSetTitle(app, live.Model, live.State, decoy.Model, decoy.State,
                holding, cancel);
            return;
        }
        if (mutation is "pause-release" or "pause-stop" or "pause-force")
        {
            // Publish a bounded rendezvous only after two verified saves. The force probe simulates
            // an in-flight native call with no COM work so the real tray can exercise worker loss.
            File.Move(marker, Path.Combine(directory, request.ChangeId + ".entered"));
            WaitForControl(mutation == "pause-force", holding, TimeSpan.FromSeconds(45), cancel);
            cancel.ThrowIfCancellationRequested();
            requireHolding!.Invoke();
            throw new IOException("The expected acceptance control did not interrupt the set.");
        }
        if (mutation == "gear-equation" && !MatchesGearDriftPin(instance, FixtureGeneration.Read(app)))
            throw new IOException("The real gear drift requires its explicitly pinned disposable generation.");
        var active = app.ActiveDoc;
        try
        {
            if (active is not ModelDoc2 current)
                throw new IOException("The disposable fixture has no active document.");
            var before = AgentDocuments.Observe(app, current);
            if (!inventory.Contains(before))
                throw new IOException("The active document is outside the disposable fixture.");
            File.Delete(marker);
            if (before.DocumentRef == targetRef)
            {
                AgentAcceptanceFixture.ChangeSaveSetPart(live.Model, part, mutation, holding, cancel);
                return;
            }
            try
            {
                Activate(live.State);
                AgentAcceptanceFixture.ChangeSaveSetPart(live.Model, part, mutation, holding, cancel);
            }
            finally
            {
                if (holding())
                    Activate(before);
            }
        }
        finally { ComObjects.Release(active); }

        void Activate(AgentDocumentState document)
        {
            if (!holding())
                throw new IOException("The input hold ended before activating a disposable fixture.");
            AgentDocuments.RequireUniqueCloseAlias(inventory, document);
            var errors = 0;
            var activated = app.ActivateDoc3(document.Title, false,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
            try
            {
                if (errors != 0 || activated is not ModelDoc2 model || AgentDocuments.Observe(app, model) != document)
                    throw new IOException("The exact disposable fixture activation did not verify.");
            }
            finally { ComObjects.Release(activated); }
        }
    }

    internal static void WaitForControl(bool simulatesNativeCall, Func<bool> holding, TimeSpan duration,
        CancellationToken cancel)
    {
        if (simulatesNativeCall)
        {
            // Stop releases the hold and requests cancellation. An in-flight native call
            // may observe neither, so let the real Force stop confirmation act on this worker.
            Thread.Sleep(duration);
            return;
        }

        var elapsed = Stopwatch.StartNew();
        while (holding() && elapsed.Elapsed < duration)
        {
            cancel.ThrowIfCancellationRequested();
            Thread.Sleep(25);
        }
    }

    // Keep the validated handle open through the rename and pause. The tray must be
    // able to read the published arm even after Stop releases SolidWorks input.
    internal static FileStream OpenMarker(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

}
#endif
