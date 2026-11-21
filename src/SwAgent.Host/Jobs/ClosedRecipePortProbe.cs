#if HOLD_OFF_PROBE && CLOSED_RECIPE_PORT_CANDIDATE
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class ClosedRecipePortProbe
{
    private const string Root = @"C:\SwAgentSpikes\fixtures";
    private static readonly string[] UpgradeSeedNames = ["knob-1.sldprt", "knob-2.sldprt"];
    [ThreadStatic] private static SplitWitness? _split;
    [ThreadStatic] private static SplitWitness? _interruptSplit;

    internal static JsonObject Run(ISldWorks app, JsonElement args, HiddenDoc<ModelDoc2> hidden,
        HiddenDoc<ModelDoc2> writableHidden, CancellationToken cancel)
    {
        var action = args.GetProperty("action").GetString();
        var observingOpenSplit = action == "measurePublishedSplit" &&
            args.TryGetProperty("expectOpenMaster", out var open) && open.ValueKind == JsonValueKind.True;
        if (!observingOpenSplit && app.GetDocumentCount() != 0)
            throw new IOException("This recipe fixture requires the disposable SolidWorks instance to be empty.");
        return action switch
        {
            "prepareUpgrade" => PrepareUpgrade(app, cancel),
            "qualifyOpenUpgrade" => QualifyOpenUpgrade(app, hidden, cancel),
            "qualifyTutorialOpenUpgrade" => QualifyOpenUpgrade(app, hidden, cancel, tutorials: true),
            "measureUpgrade" => Measure(app, args, cancel),
            "prepareSplit" => PrepareSplit(app, args, writableHidden, holding: null, cancel),
            "measureSplit" => SplitState(app, RequireSplit(args), cancel),
            "probeSplit" => ProbeSplit(app, args, hidden, writableHidden, cancel),
            "measurePublishedSplit" => MeasurePublishedSplit(app, RequireSplit(args), hidden, observingOpenSplit, cancel),
            "armFirstSplitPublication" => ArmSplitPublication(app, RequireSplit(args), cancel),
            _ => throw new ArgumentException("Unknown closed recipe fixture action."),
        };
    }

    private static JsonObject ArmSplitPublication(ISldWorks app, SplitWitness fixture, CancellationToken cancel)
    {
        _ = SplitState(app, fixture, cancel);
        if (_interruptSplit is not null)
            throw new IOException("A split checkpoint is already armed.");
        _interruptSplit = fixture;
        return new JsonObject { ["armed"] = true };
    }

    internal static void SplitPublished(ISldWorks app, ConfigurationSplitWriteRequest request, OutputDirectory output, int index,
        CancellationToken cancel)
    {
        if (index != 0 || _interruptSplit is not { } fixture ||
            request.Plan.Scope.Master != fixture.Master || request.Plan.Master != fixture.MasterDisk ||
            request.Plan.Scope.OutputFolder != fixture.Preview || request.Plan.OutputParent != StepOutputInventory.Wire(fixture.PreviewIdentity) ||
            output.Path != Path.Combine(fixture.Preview, Path.GetFileNameWithoutExtension(fixture.Master)))
            return;
        _interruptSplit = null;
        if (request.Plan.OpenMaster is not null)
            _ = MeasureOpenMaster(app, fixture.Master, cancel);
        else if (app.GetDocumentCount() != 0)
            throw new IOException("The scoped closed publication checkpoint found an unexpected document.");
        if (output.Find(request.Plan.Outputs[0].Leaf) is null ||
            output.Find(request.Plan.Outputs[1].Leaf) is not null)
            throw new IOException("The scoped publication checkpoint could not be re-established.");
        throw new IOException("Injected disposable split interruption after exactly one native publication.");
    }

    private static JsonObject MeasurePublishedSplit(ISldWorks app, SplitWitness fixture,
        HiddenDoc<ModelDoc2> hidden, bool expectOpenMaster, CancellationToken cancel)
    {
        var liveBefore = expectOpenMaster ? MeasureOpenMaster(app, fixture.Master, cancel) : null;
        using var parent = OutputDirectory.Pin(fixture.Preview, fixture.PreviewIdentity);
        var folder = Path.Combine(parent.Path, Path.GetFileNameWithoutExtension(fixture.Master));
        var outputs = new JsonObject();
        var siblings = new JsonArray();
        if (Directory.Exists(folder))
        {
            using var output = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
            var expected = ConfigurationSplitOutputs.Plan(Path.GetFileNameWithoutExtension(fixture.Master),
                ConfigurationSplitOutputs.DefaultFormat, fixture.Names);
            foreach (var row in expected)
            {
                if (output.Find(row.Leaf) is null)
                    continue;
                var path = Path.Combine(output.Path, row.Leaf);
                using var pinned = output.OpenForBackup(row.Leaf);
                var depth = hidden.With(path, model =>
                {
                    if (model.Visible || !model.IsOpenedReadOnly() || ComObjects.AsStrings(model.GetConfigurationNames()) is not [var only] ||
                        only != row.Configuration || KitReader.ActiveConfigurationOf(model, DocType.Part) != row.Configuration)
                        throw new IOException("The independent public-output reopen did not match its approved configuration.");
                    return LivePartDimension.Read(model, "D1@Boss-Extrude1");
                }, cancel, allowedOpenWarnings: 0);
                outputs[row.Configuration] = new JsonObject
                {
                    ["disk"] = JsonSerializer.SerializeToNode(pinned.State, JsonSerializerOptions.Web),
                    ["depthMetres"] = depth,
                };
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(output.Path).Select(Path.GetFileName))
                if (!expected.Any(row => string.Equals(row.Leaf, entry, StringComparison.OrdinalIgnoreCase)))
                    siblings.Add(entry);
        }
        var liveAfter = expectOpenMaster ? MeasureOpenMaster(app, fixture.Master, cancel) : null;
        if (!JsonNode.DeepEquals(liveBefore, liveAfter) || app.GetDocumentCount() != (expectOpenMaster ? 1 : 0) ||
            LivePartWritePreflight.ReadFile(fixture.Source) != fixture.SourceDisk ||
            LivePartWritePreflight.ReadFile(fixture.Master) != fixture.MasterDisk)
            throw new IOException("The test master, source or session was not preserved.");
        var report = new JsonObject
        {
            ["outputs"] = outputs,
            ["siblings"] = siblings,
            ["masterState"] = JsonSerializer.SerializeToNode(fixture.MasterDisk, JsonSerializerOptions.Web),
            ["sourceState"] = JsonSerializer.SerializeToNode(fixture.SourceDisk, JsonSerializerOptions.Web),
            ["documentCount"] = expectOpenMaster ? 1 : 0,
        };
        if (liveAfter is not null)
            report["liveMaster"] = liveAfter;
        return report;
    }

    internal static JsonObject PrepareSplit(ISldWorks app, JsonElement args, HiddenDoc<ModelDoc2> writableHidden,
        Func<bool>? holding, CancellationToken cancel)
    {
        if (!Guid.TryParseExact(args.GetProperty("fixture").GetString(), "N", out var id))
            throw new ArgumentException("The originating disposable part fixture ID is required.");
        if (app.GetDocumentCount() != 0)
            throw new IOException("The disposable SolidWorks generation must start empty.");
        var origin = Path.Combine(Root, "phaseD-undo-" + id.ToString("N"), "dimension.SLDPRT");
        _ = LivePartWritePreflight.ReadFile(origin);
        using var root = OutputDirectory.Pin(Root, FileObjectIdentity.ReadDirectory(Root));
        using var work = root.CreateChild("phaseE-recipe-" + Guid.NewGuid().ToString("N"));
        using var output = work.CreateChild("stage");
        using var preview = work.CreateChild("output");
        var source = holding is null ? origin : AuthorSimpleSplitSource(app, work, holding, cancel);
        var sourceDisk = LivePartWritePreflight.ReadFile(source);
        var master = Path.Combine(work.Path, "multi-configuration.SLDPRT");
        ClosedPartSnapshot.Copy(source, master);
        var initial = LivePartWritePreflight.ReadFile(master);
        if (initial.Identity == sourceDisk.Identity || initial.Sha256 != sourceDisk.Sha256)
            throw new IOException("The generated master did not start with the exact known copied source.");
        writableHidden.With(master, model =>
        {
            if (model is not PartDoc || model.Visible || model.IsOpenedReadOnly() || model.GetPathName() != master ||
                ComObjects.AsStrings(model.GetConfigurationNames()) is not ["Default"] ||
                !LivePartDimension.SameValue(LivePartDimension.Read(model, "D1@Boss-Extrude1"), .020))
                throw new IOException("The generated private configuration fixture is not the expected baseline.");
            var manager = model.ConfigurationManager;
            object? configuration = null;
            object? parameter = null;
            try
            {
                configuration = manager.AddConfiguration2("Long", "", "", 0, "", "", false);
                if (configuration is not Configuration created || created.Name != "Long" || created.IsDerived())
                    throw new IOException("The generated top-level alternate configuration could not be created.");
                model.ShowConfiguration2("Long");
                if (KitReader.ActiveConfigurationOf(model, DocType.Part) != "Long" ||
                    (parameter = model.Parameter("D1@Boss-Extrude1")) is not Dimension dimension ||
                    dimension.SetSystemValue3(.032, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null) != 0 ||
                    !model.EditRebuild3() || !LivePartDimension.SameValue(LivePartDimension.Read(model, "D1@Boss-Extrude1"), .032))
                    throw new IOException("The alternate configuration did not rebuild to its distinctive 32 mm depth.");
                model.ShowConfiguration2("Default");
                if (KitReader.ActiveConfigurationOf(model, DocType.Part) != "Default" ||
                    !LivePartDimension.SameValue(LivePartDimension.Read(model, "D1@Boss-Extrude1"), .020))
                    throw new IOException("The original configuration changed while creating the alternate.");
                int errors = 0, warnings = 0;
                if (!model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) || errors != 0 || warnings != 0)
                    throw new IOException($"The generated fixture did not save ({errors}/{warnings}).");
            }
            finally
            {
                ComObjects.Release(parameter);
                ComObjects.Release(configuration);
                ComObjects.Release(manager);
            }
            return 0;
        }, cancel, allowedOpenWarnings: 0);
        var masterDisk = LivePartWritePreflight.ReadFile(master);
        if (masterDisk.Identity != initial.Identity || masterDisk.Sha256 == initial.Sha256)
            throw new IOException("The alternate fixture did not persist on the owned private master.");
        var names = ComObjects.AsStrings(app.GetConfigurationNames(master));
        if (!names.ToHashSet(StringComparer.Ordinal).SetEquals(["Default", "Long"]))
            throw new IOException("The closed private master does not carry both measured configurations.");
        _split = new(Guid.NewGuid(), source, sourceDisk, master, masterDisk, work.Path, work.Identity,
            output.Path, output.Identity, preview.Path, preview.Identity, names);
        return SplitState(app, _split, cancel);
    }

    private static SplitWitness RequireSplit(JsonElement args)
    {
        if (!Guid.TryParseExact(args.GetProperty("token").GetString(), "D", out var token) || _split is not { } fixture || fixture.Token != token)
            throw new IOException("The prepared split fixture lease is unavailable.");
        return fixture;
    }

    private static JsonObject SplitState(ISldWorks app, SplitWitness fixture, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var preview = OutputDirectory.Pin(fixture.Preview, fixture.PreviewIdentity);
        if (app.GetDocumentCount() != 0 || Directory.EnumerateFileSystemEntries(preview.Path).Any() ||
            LivePartWritePreflight.ReadFile(fixture.Source) != fixture.SourceDisk || LivePartWritePreflight.ReadFile(fixture.Master) != fixture.MasterDisk)
            throw new IOException("The source or master changed, the preview folder is occupied, or a fixture remains open.");
        return new JsonObject
        {
            ["token"] = fixture.Token,
            ["master"] = fixture.Master,
            ["previewFolder"] = preview.Path,
            ["masterState"] = JsonSerializer.SerializeToNode(fixture.MasterDisk, JsonSerializerOptions.Web),
            ["sourceState"] = JsonSerializer.SerializeToNode(fixture.SourceDisk, JsonSerializerOptions.Web),
            ["previewIdentity"] = JsonSerializer.SerializeToNode(fixture.PreviewIdentity, JsonSerializerOptions.Web),
            ["documentCount"] = 0,
        };
    }

    private static JsonObject ProbeSplit(ISldWorks app, JsonElement args, HiddenDoc<ModelDoc2> hidden,
        HiddenDoc<ModelDoc2> writableHidden, CancellationToken cancel)
    {
        var fixture = RequireSplit(args);
        var start = SplitState(app, fixture, cancel);
        using var work = OutputDirectory.Pin(fixture.Work, fixture.WorkIdentity);
        using var output = OutputDirectory.Pin(fixture.Stage, fixture.StageIdentity);
        if (Directory.EnumerateFileSystemEntries(output.Path).Any())
            throw new IOException("The retained stage already has files from an earlier attempt.");
        var split = new FixtureSplitRuntime(app, hidden, writableHidden, fixture.Master, output, fixture.Names, RequireFixture, cancel);
        IReadOnlyList<ClosedPartConfigurationSplit.Staged> observed;
        try
        {
            using (KitRuntime.Install(split))
                Kit.Docs.SplitClosedPartConfigurations(fixture.Master, output.Path, ConfigurationSplitOutputs.DefaultFormat);
            observed = split.Outputs ?? throw new IOException("The fixture's Kit split grant did not stage the approved parts.");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return new JsonObject
            {
                ["verified"] = false,
                ["failure"] = error.Message,
                ["started"] = start,
                ["afterFailure"] = SplitState(app, fixture, cancel),
                ["privateStage"] = output.Path,
            };
        }
        var depths = new JsonObject();
        foreach (var part in observed)
        {
            var path = Path.Combine(output.Path, part.Leaf);
            var depth = hidden.With(path, model => LivePartDimension.Read(model, "D1@Boss-Extrude1"), cancel, allowedOpenWarnings: 0);
            if (!LivePartDimension.SameValue(depth, part.Configuration == "Default" ? .020 : .032))
                throw new IOException("An independent reopen did not show the distinctive configuration geometry.");
            depths[part.Configuration] = depth;
        }
        RequireFixture();
        if (app.GetDocumentCount() != 0)
            throw new IOException("The private configuration witness left a model open.");
        return new JsonObject
        {
            ["started"] = start,
            ["after"] = SplitState(app, fixture, cancel),
            ["outputs"] = JsonSerializer.SerializeToNode(observed, JsonSerializerOptions.Web),
            ["depthMetres"] = depths,
            ["verified"] = true,
        };

        void RequireFixture()
        {
            cancel.ThrowIfCancellationRequested();
            work.RequireCurrent();
            if (LivePartWritePreflight.ReadFile(fixture.Source) != fixture.SourceDisk ||
                LivePartWritePreflight.ReadFile(fixture.Master) != fixture.MasterDisk)
                throw new IOException("The original fixture or generated master changed during the split.");
        }
    }

    private sealed record SplitWitness(Guid Token, string Source, WriteFileState SourceDisk, string Master, WriteFileState MasterDisk,
        string Work, FileObjectIdentity WorkIdentity, string Stage, FileObjectIdentity StageIdentity,
        string Preview, FileObjectIdentity PreviewIdentity, string[] Names);

    private sealed class FixtureSplitRuntime(ISldWorks app, HiddenDoc<ModelDoc2> hidden, HiddenDoc<ModelDoc2> writableHidden, string master,
        OutputDirectory output, string[] names, Action requireFixture, CancellationToken cancel) : IClosedPartSplitRuntime
    {
        public ISldWorks App => app;
        public CallerContext Caller => CallerContext.Windows;
        public CancellationToken Cancel => cancel;

        internal IReadOnlyList<ClosedPartConfigurationSplit.Staged>? Outputs { get; private set; }

        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw new InvalidOperationException("The fixture grants only the exact closed configuration split.");

        public void SplitClosedPartConfigurations(SwPath source, SwPath destination, string format)
        {
            if (Outputs is not null || source.WindowsPath != master || destination.WindowsPath != output.Path ||
                format != ConfigurationSplitOutputs.DefaultFormat)
                throw new IOException("The requested split differs from the measured fixture scope.");
            var rows = ConfigurationSplitOutputs.Plan(Path.GetFileNameWithoutExtension(master), format, names);
            Outputs = ClosedPartConfigurationSplit.Stage(master, output, rows, hidden, writableHidden, requireFixture, cancel);
        }
    }

    private static JsonObject PrepareUpgrade(ISldWorks app, CancellationToken cancel)
    {
        const string library = @"C:\ProgramData\SolidWorks\SOLIDWORKS 2025\design library\parts\knobs";
        var source = UpgradeSeedNames.Select(name => Path.Combine(library, name)).FirstOrDefault(path =>
            File.Exists(path) && !WritePreflight.ReadVersion(app, path, cancel).IsCurrent &&
            ComObjects.AsStrings(app.GetConfigurationNames(path)) is ["Default"]);
        if (source is null)
            throw new IOException("No installed prior-version standalone knob sample has one Default configuration.");
        var before = FileFingerprint.Read(source);
        var version = WritePreflight.ReadVersion(app, source, cancel);
        using var root = OutputDirectory.Pin(Root, FileObjectIdentity.ReadDirectory(Root));
        using var folder = root.CreateChild("phaseE-recipe-" + Guid.NewGuid().ToString("N"));
        var fixture = Path.Combine(folder.Path, "upgrade.SLDPRT");
        ClosedPartSnapshot.Copy(source, fixture);
        var copied = FileFingerprint.Read(fixture);
        if (copied.Identity == before.Identity || copied.Sha256 != before.Sha256 || before != FileFingerprint.Read(source) ||
            version != WritePreflight.ReadVersion(app, fixture, cancel) || app.GetDocumentCount() != 0)
            throw new IOException("The independent previous-version fixture failed verification.");
        return State(app, fixture, cancel);
    }

    private static JsonObject QualifyOpenUpgrade(ISldWorks app, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel,
        bool tutorials = false)
    {
        var library = tutorials
            ? @"C:\Users\Public\Documents\SOLIDWORKS\SOLIDWORKS 2025\samples"
            : @"C:\ProgramData\SolidWorks\SOLIDWORKS 2025\design library\parts";
        string[] directories = tutorials
            ? [Path.Combine("tutorial", "lesson1"), "introsw", Path.Combine("tutorial", "introtosw")]
            : ["hardware", "inserts", "knobs", Path.Combine("sheetmetal", "lofted bends")];
        using var root = OutputDirectory.Pin(Root, FileObjectIdentity.ReadDirectory(Root));
        var refused = new JsonArray();
        foreach (var source in directories.Select(directory => Path.Combine(library, directory))
                     .Where(Directory.Exists).SelectMany(directory =>
                         Directory.EnumerateFiles(directory, "*.sldprt").Order(StringComparer.OrdinalIgnoreCase)).Take(24))
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var version = WritePreflight.ReadVersion(app, source, cancel);
                if (version.IsCurrent || (!tutorials && version.Saved != 18000) || version.Latest != 19000 ||
                    ComObjects.AsStrings(app.GetConfigurationNames(source)) is not ["Default"])
                    throw new IOException("The sample is not in the required older format and one Default configuration.");
                var original = FileFingerprint.Read(source);
                using var folder = root.CreateChild("phaseE-recipe-" + Guid.NewGuid().ToString("N"));
                var fixture = Path.Combine(folder.Path, "upgrade.SLDPRT");
                ClosedPartSnapshot.Copy(source, fixture);
                var copied = FileFingerprint.Read(fixture);
                var content = hidden.With(fixture, model =>
                {
                    using var state = LivePartState.Capture(model, "", cancel, compareStrict: true);
                    if (state.Dirty)
                        throw new IOException("The older sample opened dirty.");
                    return state.NativeContentSha256();
                }, cancel);
                if (copied.Identity == original.Identity || copied.Sha256 != original.Sha256 ||
                    original != FileFingerprint.Read(source) || copied != FileFingerprint.Read(fixture) ||
                    version != WritePreflight.ReadVersion(app, fixture, cancel))
                    throw new IOException("The independent fixture did not retain the source format and bytes.");
                var qualified = State(app, fixture, cancel);
                qualified["source"] = source;
                qualified["nativeContentSha256"] = content;
                qualified["refused"] = refused;
                return qualified;
            }
            catch (Exception error) when (error is IOException or ArgumentException or COMException)
            {
                if (app.GetDocumentCount() != 0)
                    throw;
                refused.Add(new JsonObject { ["sample"] = Path.GetFileName(source), ["reason"] = error.Message });
            }
        }
        return new JsonObject { ["eligible"] = false, ["refused"] = refused, ["documentCount"] = 0 };
    }

    private static JsonObject Measure(ISldWorks app, JsonElement args, CancellationToken cancel)
    {
        if (!Guid.TryParseExact(args.GetProperty("fixture").GetString(), "N", out var id))
            throw new ArgumentException("The exact disposable recipe fixture ID is required.");
        return State(app, Path.Combine(Root, "phaseE-recipe-" + id.ToString("N"), "upgrade.SLDPRT"), cancel);
    }

    private static JsonObject State(ISldWorks app, string path, CancellationToken cancel)
    {
        var file = LivePartWritePreflight.ReadFile(path);
        var version = WritePreflight.ReadVersion(app, path, cancel);
        if (LivePartWritePreflight.ReadFile(path) != file || app.GetDocumentCount() != 0)
            throw new IOException("The fixture changed during inspection.");
        return new JsonObject
        {
            ["path"] = path,
            ["savedVersion"] = version.Saved,
            ["writerVersion"] = version.Latest,
            ["sha256"] = file.Sha256,
            ["identity"] = JsonSerializer.SerializeToNode(file.Identity, JsonSerializerOptions.Web),
            ["documentCount"] = 0,
        };
    }
}
#endif
