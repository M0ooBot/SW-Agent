#if DEBUG
using System.Globalization;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Qualifies an isolated copy of a previously saved historical gear pair.</summary>
internal static class SavedGearPairFixture
{
    internal const string PrepareAction = "prepareSavedGearPair";
    internal const string CloseAction = "closeSavedGearPair";
    private const string ProvenanceCommit = "4c8a73a86658731659904c121b065506325c1326";
    private static readonly string[] Leaves = ["spur pair.SLDASM", "spur gear 1.SLDPRT", "spur gear 2.SLDPRT"];
    private static readonly StringComparer Paths = PathIdentity.Comparer;
    private static Prepared? _prepared;

    private sealed record Prepared(FixtureGeneration Generation, OutputDirectory Origin, OutputDirectory Scratch,
        OutputDirectory.OutputFile[] Originals, string[] Copies, FileFingerprint[] Baseline, JsonArray Live, UiDocumentScope Scope, UiDocument[] Documents);

    internal static FixtureGeneration RequireGeneration(ISldWorks app, string instance, JsonElement args)
    {
        Require(System.Text.RegularExpressions.Regex.IsMatch(instance, @"\Ae3savedpair[a-f0-9]{14}\z"),
            "The saved-pair fixture requires its own test instance.");
        var generation = FixtureGeneration.Read(app);
        Require(generation == new FixtureGeneration(args.GetProperty("pid").GetInt32(),
            DateTimeOffset.ParseExact(args.GetProperty("started").GetString()!, "O", CultureInfo.InvariantCulture)),
            "The saved-pair fixture requires the exact private generation.");
        return generation;
    }

    internal static JsonObject Run(ISldWorks app, string instance, JsonElement args, Func<bool> holding, CancellationToken cancel)
    {
        var generation = RequireGeneration(app, instance, args);
        return args.GetProperty("action").GetString() switch
        {
            PrepareAction => Prepare(app, generation, instance, holding, cancel),
            CloseAction => Close(app, generation, holding, cancel),
            _ => throw new IOException("Unknown saved-pair fixture action."),
        };
    }

    private static JsonObject Prepare(ISldWorks app, FixtureGeneration generation, string instance, Func<bool> holding, CancellationToken cancel)
    {
        RequireHolding(holding, cancel);
        Require(_prepared is null && app.GetDocumentCount() == 0, "Scratch authority escaped: The private CAD generation must start empty.");
        var historical = app.RevisionNumber() switch
        {
            "32.5.0" => "pairs-sw2024-20261113-184641",
            "34.0.0" => "pairs-sw2026-20261113-173930",
            _ => throw new IOException("No documented saved-pair artifact for this SolidWorks revision."),
        };
        const string originRoot = @"C:\Users\M0obo\Documents\GearGeneratorProbe";
        var originPath = WritePreflight.ResolveDeclaredPath(Path.Combine(originRoot, historical), "Historical fixture");
        var origin = OutputDirectory.Pin(originPath, FileObjectIdentity.ReadDirectory(originPath));
        var originals = new List<OutputDirectory.OutputFile>();
        OutputDirectory? scratch = null;
        UiDocumentScope? scope = null;
        var pins = new List<SafeFileHandle>();
        try
        {
            var source = Leaves.Select(leaf => WritePreflight.ResolveDeclaredPath(Path.Combine(origin.Path, leaf), "Historical member")).ToArray();
            foreach (var leaf in Leaves)
                originals.Add(origin.OpenForBackup(leaf, 32 * 1024 * 1024));
            var identities = originals.Select(file => file.State.Identity).ToHashSet();
            Require(identities.Count == Leaves.Length, "The historical files alias one another.");
            RequireGraph(app, source, cancel);
            Require(app.GetDocumentCount() == 0, "Scratch authority escaped: The closed source graph read opened a model.");
            var scratchRoot = WritePreflight.ResolveDeclaredPath(@"C:\SwAgentSpikes", "Disposable fixture root");
            using var parent = OutputDirectory.Pin(scratchRoot, FileObjectIdentity.ReadDirectory(scratchRoot));
            scratch = parent.CreateChild(instance + "-output");
            var copies = Leaves.Select(leaf => Path.Combine(scratch.Path, leaf)).ToArray();
            Require(copies.All(path => !File.Exists(path)), "The private copy paths must start absent.");
            var copied = new FileFingerprint[copies.Length];
            for (var i = 0; i < copies.Length; i++)
            {
                RequireHolding(holding, cancel);
                originals[i].CopyBackup(copies[i]);
                var copy = copied[i] = FileFingerprint.Read(copies[i]);
                var original = originals[i].State;
                Require(identities.Add(copy.Identity) && copy.Length == original.Length && copy.Sha256 == original.Sha256,
                    "The independent copy does not match its pinned original.");
            }
            for (var i = 0; i < copies.Length; i++)
            {
                pins.Add(scratch.PinAgainstReplacement(Leaves[i], out var identity));
                Require(identity == copied[i].Identity, "A scratch file was replaced before pinning.");
            }
            var privateParent = copied[0].Identity;
            for (var i = 1; i < copies.Length; i++)
            {
                RequireHolding(holding, cancel);
                Require(app.ReplaceReferencedDocument(copies[0], source[i], copies[i]), "Could not rebase an exact native reference.");
            }
            RequireGraph(app, copies, cancel);
            var baseline = copies.Select(FileFingerprint.Read).ToArray();
            Require(baseline[0].Identity == privateParent &&
                baseline.Skip(1).SequenceEqual(copied.Skip(1)),
                "Rebasing changed a private file identity or a copied child.");
            using (var checkScope = new UiDocumentScope())
            {
                RequireHolding(holding, cancel);
                RequireVerifiedGraph(app, scratch, copies, baseline, cancel);
                var checkedLive = VerifyOpen(app, copies, baseline, readOnly: true, checkScope);
                var checkedDocs = checkScope.Inventory(app);
                CloseScratch(app, copies, baseline, checkedLive, checkScope, checkedDocs, readOnly: true, holding, cancel);
            }
            RequireHolding(holding, cancel);
            RequireVerifiedGraph(app, scratch, copies, baseline, cancel);
            scope = new UiDocumentScope();
            var live = VerifyOpen(app, copies, baseline, readOnly: false, scope);
            var prepared = new Prepared(generation, origin, scratch, [.. originals], copies, baseline,
                live, scope, scope.Inventory(app));
            var report = Report(prepared);
            report["revision"] = app.RevisionNumber();
            report["historicalRun"] = historical;
            report["trackedLogCommit"] = ProvenanceCommit;
            report["readOnlyReopenVerified"] = true;
            RequireHolding(holding, cancel);
            _prepared = prepared;
            return report;
        }
        catch
        {
            scope?.Dispose();
            scratch?.Dispose();
            foreach (var file in originals)
                file.Dispose();
            origin.Dispose();
            throw;
        }
        finally
        {
            foreach (var pin in pins)
                pin.Dispose();
        }
    }

    private static JsonObject Close(ISldWorks app, FixtureGeneration generation, Func<bool> holding, CancellationToken cancel)
    {
        RequireHolding(holding, cancel);
        var prepared = _prepared ?? throw new IOException("No verified private pair is staged.");
        Require(prepared.Generation == generation, "The fixture belongs to a different generation.");
        CloseScratch(app, prepared.Copies, prepared.Baseline, prepared.Live, prepared.Scope, prepared.Documents,
            readOnly: false, holding, cancel);
        RequireGraph(app, prepared.Copies, cancel);
        var report = Report(prepared);
        prepared.Scratch.Dispose();
        foreach (var file in prepared.Originals)
            file.Dispose();
        prepared.Origin.Dispose();
        prepared.Scope.Dispose();
        _prepared = null;
        report["closed"] = true;
        return report;
    }

    private static void RequireGraph(ISldWorks app, string[] files, CancellationToken cancel)
    {
        var graph = ClosedPartReferenceGraph.Inspect(app, files[0], cancel);
        Require(graph.Count == files.Length && graph.Select(node => node.Path).ToHashSet(Paths).SetEquals(files) &&
            graph[0].References.ToHashSet(Paths).SetEquals(files.Skip(1)) &&
            graph.Skip(1).All(node => node.References.Length == 0), "The native dependency closure is not the exact three files.");
    }

    private static JsonArray VerifyOpen(ISldWorks app, string[] copies, FileFingerprint[] fingerprints, bool readOnly, UiDocumentScope ui)
    {
        Require(app.GetDocumentCount() == 0, "Scratch authority escaped: Only the scratch pair may open in the private generation.");
        var options = swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight;
        if (readOnly)
            options |= swOpenDocOptions_e.swOpenDocOptions_ReadOnly;
        int errors = 0, warnings = 0;
        using var reads = new AssemblyReads();
        var opened = reads.Keep(app.OpenDoc6(copies[0], (int)swDocumentTypes_e.swDocASSEMBLY, (int)options, "", ref errors, ref warnings));
        var allowedWarnings = readOnly ? (int)swFileLoadWarning_e.swFileLoadWarning_ReadOnly : 0;
        Require(opened is AssemblyDoc && errors == 0 && (warnings & ~allowedWarnings) == 0,
            $"Could not open the verified scratch assembly ({errors}/{warnings}).");
        return InspectLoaded(app, copies, fingerprints, readOnly, ui);
    }

    private static JsonArray InspectLoaded(ISldWorks app, string[] copies, FileFingerprint[] fingerprints, bool readOnly, UiDocumentScope ui)
    {
        using var reads = new AssemblyReads();
        var active = reads.Keep(app.ActiveDoc as ModelDoc2);
        Require(active is AssemblyDoc && Paths.Equals(active.GetPathName(), copies[0]) && active.IsOpenedReadOnly() == readOnly,
            "Scratch authority escaped: Only the exact scratch assembly may be active.");
        var assembly = (AssemblyDoc)active!;
        var docs = ui.Inventory(app);
        Require(docs.Length == copies.Length && docs.Select(doc => doc.Path).ToHashSet(Paths).SetEquals(copies),
            "Scratch authority escaped: The open inventory includes something outside the private pair.");
        var components = ComObjects.AsArray(assembly.GetComponents(false));
        reads.KeepAll(components);
        Require(components.Length == 2, "The scratch assembly must resolve exactly two occurrences.");
        var expected = copies.Skip(1).ToHashSet(Paths);
        var configuration = reads.Keep(active!.GetActiveConfiguration() as Configuration);
        var rows = new JsonArray(State(active, configuration?.Name, null));
        var children = new SortedDictionary<string, JsonObject>(Paths);
        foreach (var item in components)
        {
            var component = item as Component2 ?? throw new IOException("Unresolved scratch occurrence.");
            var model = reads.Keep(component.GetModelDoc2() as ModelDoc2);
            var path = component.GetPathName();
            Require(model is PartDoc && !component.IsVirtual && expected.Remove(path) &&
                Paths.Equals(model.GetPathName(), path) && (!readOnly || model.IsOpenedReadOnly()),
                "Scratch authority escaped: The loaded occurrence does not bind an independent scratch part.");
            children.Add(path, State(model!, component.ReferencedConfiguration, component.Name2));
        }
        foreach (var child in children.Values)
            rows.Add(child);
        Require(copies.Select(FileFingerprint.Read).SequenceEqual(fingerprints), "The scratch bytes or file identity changed.");
        return rows;
    }

    private static JsonObject State(ModelDoc2 model, string? configuration, string? occurrence)
    {
        Require(!model.GetSaveFlag() && !string.IsNullOrEmpty(configuration), "The fixture is dirty or lacks a configuration.");
        using var reads = new AssemblyReads();
        var active = reads.Keep(model.GetActiveConfiguration() as Configuration);
        Require(active is not null, "The fixture model has no active configuration.");
        return new JsonObject
        {
            ["path"] = model.GetPathName(), ["updateStamp"] = model.GetUpdateStamp(),
            ["configuration"] = configuration, ["modelConfiguration"] = active!.Name, ["occurrence"] = occurrence,
        };
    }

    private static void RequireVerifiedGraph(ISldWorks app, OutputDirectory scratch, string[] copies,
        FileFingerprint[] fingerprints, CancellationToken cancel)
    {
        scratch.RequireCurrent();
        Require(copies.Select(FileFingerprint.Read).SequenceEqual(fingerprints), "A verified scratch fingerprint changed.");
        RequireGraph(app, copies, cancel);
        Require(copies.Select(FileFingerprint.Read).SequenceEqual(fingerprints), "A scratch fingerprint changed during dependency inspection.");
    }

    private static void CloseScratch(ISldWorks app, string[] paths, FileFingerprint[] fingerprints, JsonArray expected,
        UiDocumentScope scope, UiDocument[] documents, bool readOnly, Func<bool> holding, CancellationToken cancel)
    {
        var actual = InspectLoaded(app, paths, fingerprints, readOnly, scope);
        Require(scope.Inventory(app).ToHashSet().SetEquals(documents) && JsonNode.DeepEquals(actual, expected),
            "The exact clean fixture objects did not survive; the open documents were retained.");
        RequireHolding(holding, cancel);
        app.QuitDoc(paths[0]);
        var children = documents.Where(document => !Paths.Equals(document.Path, paths[0])).ToHashSet();
        RequireExactRemainingChildren();
        for (var index = 1; index < paths.Length; index++)
        {
            RequireExactRemainingChildren();
            RequireHolding(holding, cancel);
            using var reads = new AssemblyReads();
            var path = paths[index];
            var model = reads.Keep(app.GetOpenDocumentByName(path) as ModelDoc2);
            if (model is null)
                continue;
            var configuration = reads.Keep(model.GetActiveConfiguration() as Configuration);
            var row = expected.Single(value => Paths.Equals(value!["path"]!.GetValue<string>(), path))!;
            Require(model is PartDoc && documents.Contains(scope.Identify(model)) && !model.Visible &&
                !model.GetSaveFlag() && model.GetUpdateStamp() == row["updateStamp"]!.GetValue<int>() &&
                configuration?.Name == row["modelConfiguration"]!.GetValue<string>() &&
                FileFingerprint.Read(path) == fingerprints[index],
                "An open child changed and was retained.");
            RequireExactRemainingChildren();
            RequireHolding(holding, cancel);
            app.QuitDoc(path);
            children.RemoveWhere(document => Paths.Equals(document.Path, path));
        }
        Require(scope.Inventory(app).Length == 0 && app.GetDocumentCount() == 0,
            "The private pair did not close cleanly.");

        void RequireExactRemainingChildren()
        {
            Require(scope.Inventory(app).ToHashSet().IsSubsetOf(children),
                "Scratch authority escaped: The parent remained open or an unexpected model appeared; remaining documents were retained.");
        }
    }

    private static JsonObject Report(Prepared prepared)
    {
        prepared.Origin.RequireCurrent();
        prepared.Scratch.RequireCurrent();
        Require(prepared.Originals.Select((file, index) => file.ReadCurrentState() == file.State && prepared.Origin.Find(Leaves[index]) == file.State.Identity).All(same => same) &&
            prepared.Copies.Select(FileFingerprint.Read).SequenceEqual(prepared.Baseline), "An origin or scratch fingerprint changed.");
        return new JsonObject
        {
            ["verified"] = true,
            ["assembly"] = prepared.Copies[0],
            ["originals"] = JsonSerializer.SerializeToNode(prepared.Originals.Select((file, i) =>
                new { Path = Path.Combine(prepared.Origin.Path, Leaves[i]), State = file.State }), JsonSerializerOptions.Web),
            ["scratch"] = JsonSerializer.SerializeToNode(prepared.Copies.Select((path, i) =>
                new { Path = path, State = prepared.Baseline[i] }), JsonSerializerOptions.Web),
            ["live"] = prepared.Live.DeepClone(),
        };
    }

    private static void RequireHolding(Func<bool> holding, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Require(holding(), "The input hold was released before a scratch fixture operation.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new IOException(message);
    }
}
#endif
