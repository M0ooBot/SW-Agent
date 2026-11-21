#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class PairedStandaloneRetainedProbe
{
    internal static JsonObject Run(AttachedInstance instance, DataRoot data, JsonElement input, HiddenDoc<ModelDoc2> archive,
        HiddenDoc<ModelDoc2> writable, Func<bool> holding, CancellationToken cancel)
    {
        var args = new Payload(input, "archiveRetainedPairedFailure");
        _ = args.RequiredString("action");
        var folder = Guid.ParseExact(args.RequiredString("folder"), "N");
        var change = args.RequiredString("change");
        var seal = args.RequiredString("seal");
        var planHash = args.RequiredString("planHash");
        var actualDigest = args.RequiredString("actualDigest");
        args.RejectUnknown();
        if (!change.StartsWith("c_", StringComparison.Ordinal) || !JobId.TryParse("j_" + change[2..], out _) ||
            seal.Length != 64 || planHash.Length != 64 || actualDigest.Length != 64)
            throw new IOException("The retained paired probe requires the exact partial receipt and model digest.");
        var app = (ISldWorks)instance.App;
        var root = Path.Combine(@"C:\SwAgentSpikes\fixtures", $"phaseD-undo-{folder:N}");
        var first = Path.Combine(root, "dimension.SLDPRT");
        var second = Path.Combine(root, "rename.SLDPRT");
        const string dimension = LivePartLoadedParent.Dimension;
        LivePartDimensionEdit[] edits = [new(first, dimension, .022), new(second, dimension, .023)];
        using var prior = ClosedFileSetRecovery.OpenGroup(data, change);
        var saved = PairedStandaloneBackup.Read(prior, change, planHash, seal, new(instance.Pid, instance.Started), edits);
        using var ui = new UiDocumentScope();
        var identity = ui.Inventory(app);
        if (identity.Length != 2 || ui.Active(app) is not { } active || active.Path != second ||
            !identity.Select(member => member.Path).ToHashSet(PathIdentity.Comparer).SetEquals([first, second]))
            throw new IOException("The exact previously observed disposable pair is not visible.");
        RequirePair();
        return LivePartState.WithLive(app, first, model =>
        {
            using var actual = LivePartState.Capture(model, dimension, cancel, compareStrict: true);
            if (PairedStandaloneModelState.Read(model, actual, cancel) != new PairedStandaloneModelState(actualDigest, .022, true))
                throw new IOException("The unexpected retained first part no longer matches its exact partial receipt.");
            var actualContent = Detail(model, actual);
            var originalStamp = model.GetUpdateStamp();
            var exactSibling = LivePartState.WithLive(app, second, sibling => PairedStandaloneRestore.Measure(sibling, dimension, cancel));
            if (exactSibling != saved.Parts[1].LiveModel)
                throw new IOException("The unrelated standalone fixture changed since the partial result.");

            using var fixture = OutputDirectory.Pin(root, FileObjectIdentity.ReadDirectory(root));
            using var work = fixture.CreateChild("paired-partial-diagnosis-" + Guid.NewGuid().ToString("N"));
            const string leaf = "retained-first-live.SLDPRT";
            var target = Path.Combine(work.Path, leaf);
            RequirePair();
            LiveStepSource.SaveNativeCopy(model, target);
            using var retained = work.OpenForBackup(leaf);
            var savedEvidence = archive.With(target, reopened =>
            {
                using var observed = LivePartState.Capture(reopened, dimension, cancel, compareStrict: true);
                if (reopened.Visible || !reopened.IsOpenedReadOnly() || observed.Dirty || !actual.SameModel(observed, (PartDoc)reopened))
                    throw new IOException("The independently reopened retained result differs from the exact live model.");
                return Detail(reopened, observed);
            }, cancel, allowedOpenWarnings: 0);
            RequirePair();
            if (retained.ReadCurrentState() != retained.State || model.GetUpdateStamp() != originalStamp ||
                PairedStandaloneRestore.Measure(model, dimension, cancel).ContentSha256 != actualDigest)
                throw new IOException("The exact dirty fixture or retained native result changed during verification.");

            using var beforeFile = prior.OpenForBackup(PairedStandaloneBackup.SavedLeaf(0));
            var rehearsal = Path.Combine(work.Path, "expected-first-rehearsal.SLDPRT");
            beforeFile.CopyBackup(rehearsal);
            var prospective = writable.With(rehearsal, privatePart =>
            {
                if (PairedStandaloneRestore.Measure(privatePart, dimension, cancel) != saved.Parts[0].SavedModel)
                    throw new IOException("The private prospective part differs from the approved saved baseline.");
                LivePartDimension.Set(privatePart, dimension, .022);
                LivePartDimension.Rebuild(privatePart);
                using var observed = LivePartState.Capture(privatePart, dimension, cancel, compareStrict: true);
                return new JsonObject
                {
                    ["matchesVisibleGeometry"] = !actual.GeometryChanged((PartDoc)privatePart),
                    ["matchesVisibleStructure"] = actual.SameStructure(observed),
                    ["matchesVisibleContent"] = actual.SameNativeContent(observed),
                    ["independent"] = Detail(privatePart, observed),
                };
            }, cancel, allowedOpenWarnings: 0);
            RequirePair();
            return new JsonObject
            {
                ["retainedActual"] = target, ["retainedSha256"] = retained.State.Sha256, ["visible"] = actualContent,
                ["independentActual"] = savedEvidence, ["prospective"] = prospective,
                ["expectedDigest"] = saved.Parts[0].ExpectedResult!.ContentSha256,
            };
        });

        void RequirePair()
        {
            cancel.ThrowIfCancellationRequested();
            if (!holding() || ui.Active(app) != active || !ui.Inventory(app).ToHashSet().SetEquals(identity) ||
                edits.Where((edit, index) => LivePartWritePreflight.ReadFile(edit.Target) != saved.Parts[index].Disk).Any())
                throw new IOException("The exact held fixture pair or either protected saved file changed.");
        }

        JsonObject Detail(ModelDoc2 model, LivePartState state)
        {
            var native = ReadModelState.Capture(model, full: true, cancel);
            return new JsonObject
            {
                ["native"] = state.NativeContentSha256(),
                ["solid"] = ClosedPartEditAct.ReadSolidContentHash(model, cancel),
                ["combined"] = PairedStandaloneModelState.Read(model, state, cancel).ContentSha256,
                ["metres"] = state.Metres, ["dirty"] = state.Dirty,
                ["metadata"] = JsonNode.Parse(LivePartState.ReadDocumentMetadata((PartDoc)model, model)),
                ["features"] = JsonSerializer.SerializeToNode(native.Content!.Features, JsonSerializerOptions.Web),
            };
        }
    }
}
#endif
