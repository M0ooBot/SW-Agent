using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Sta;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Stages and independently reopens exact single-configuration native parts.</summary>
internal static class ClosedPartConfigurationSplit
{
    internal sealed record Staged(string Configuration, string Leaf, WriteFileState Disk, string Content);
    internal sealed record Observed(WriteFileState Master, WriteFileIdentity OutputParent,
        IReadOnlyList<ConfigurationSplitOutputs.Row> Outputs,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ConfigurationSplitOpenMaster? OpenMaster = null);

    internal static JsonObject Inspect(ConfigurationSplitInspection request, AttachedInstance instance, string protectedRoot,
        CancellationToken cancel, StaRunner? sta = null, bool openMasterWrites = false)
    {
        var isOpen = request.AllowOpenMaster && IsOpenMaster(request, instance, cancel);
        var observed = isOpen ? ObserveOpen() : Observe(request, instance, protectedRoot, cancel);
        var report = new JsonObject
        {
            ["summary"] = observed.Outputs.Count == 1 ? "The closed master has one configuration." : isOpen
                ? "Planned the split from the open master's live configurations." : "Planned the closed configuration split.",
            ["master"] = request.Master,
            ["masterSha256"] = observed.Master.Sha256,
            ["outputFolder"] = Path.Combine(request.OutputFolder, Path.GetFileNameWithoutExtension(request.Master)),
            ["outputs"] = JsonSerializer.SerializeToNode(observed.Outputs, JsonSerializerOptions.Web),
            ["skipped"] = observed.Outputs.Count == 1,
            ["dryRun"] = true,
        };
        if (observed.OpenMaster is { } source)
        {
            report["masterOpen"] = true;
            report["masterLiveSha256"] = source.ContentSha256;
            report["masterActiveConfiguration"] = source.ActiveConfiguration;
            report["masterDirty"] = source.Dirty;
        }
        if (request.IncludeWriteEvidence)
            report["writeEvidence"] = JsonSerializer.SerializeToNode(observed, JsonSerializerOptions.Web);
        return report;

        Observed ObserveOpen()
        {
            if (!openMasterWrites || sta is null)
                throw new IOException("The attached worker does not support configuration splits from an open master.");
            var scope = OpenScope(request, instance, protectedRoot, cancel);
            OpenConfigurationSplitSource? source = OpenConfigurationSplitSource.Open(instance, request.Master, scope.Master, cancel);
            try
            {
                var result = scope with { OpenMaster = source.Evidence };
                if (request.IncludeWriteEvidence)
                {
                    source.Offer(sta);
                    source = null;
                }
                return result;
            }
            finally { source?.Dispose(); }
        }
    }

    private static bool IsOpenMaster(ConfigurationSplitInspection request, AttachedInstance instance, CancellationToken cancel)
    {
        var ownership = WriteOwnership.Capture(instance, cancel);
        return DocumentWritePreflight.Classify([request.Master], instance.Pid, ownership.Instances, ownership.Problems)
            is [{ State: DocumentWritePreflight.State.Visible }];
    }

    internal static Observed OpenScope(ConfigurationSplitInspection request, AttachedInstance instance, string protectedRoot,
        CancellationToken cancel, bool requireVacancy = true)
    {
        var inspected = WritePreflight.InspectOpenSplitOwnership(request, instance, protectedRoot, cancel);
        if (inspected["unverifiedOwnership"] is not JsonArray { Count: 0 } ||
            !PathIdentity.Comparer.Equals(inspected["outputFolder"]?.GetValue<string>(), request.OutputFolder))
            throw new IOException("The exact open split master and output ownership could not be verified.");
        var masterName = Path.GetFileNameWithoutExtension(request.Master);
        if (requireVacancy && Directory.EnumerateFileSystemEntries(request.OutputFolder).Any(path =>
            string.Equals(Path.GetFileName(path), masterName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The candidate requires a new per-master output directory.");
        var outputParent = inspected["outputIdentity"]?.Deserialize<WriteFileIdentity>(JsonSerializerOptions.Web)
            ?? throw new IOException("The selected output parent could not be identified.");
        return new(LivePartWritePreflight.ReadFile(request.Master), outputParent,
            ConfigurationSplitOutputs.Plan(masterName, request.NameFormat, ["Default", "Long"]));
    }

    internal static Observed Observe(ConfigurationSplitInspection request, AttachedInstance instance, string protectedRoot,
        CancellationToken cancel)
    {
        var scope = new WritePreflightRequest(new(instance.Pid, instance.Started), [request.Master], request.OutputFolder,
            ClosedTargetsOnly: true);
        var inspected = WritePreflight.Inspect(scope, instance, protectedRoot, cancel);
        if (inspected["unverifiedOwnership"] is not JsonArray { Count: 0 })
            throw new IOException("The exact closed master and output ownership could not be verified.");
        var source = LivePartWritePreflight.ReadFile(request.Master);
        var app = (ISldWorks)instance.App;
        var names = ComObjects.AsStrings(app.GetConfigurationNames(request.Master));
        var masterName = Path.GetFileNameWithoutExtension(request.Master);
        var plan = ConfigurationSplitOutputs.Plan(masterName, request.NameFormat, names);
        if (plan.Count > 1 && HasOutputEntry())
            throw new IOException("The candidate requires a new per-master output directory.");
        if (LivePartWritePreflight.ReadFile(request.Master) != source)
            throw new IOException("The exact master changed while reading its saved configurations.");
        var confirmed = WritePreflight.Inspect(scope, instance, protectedRoot, cancel);
        if (confirmed["unverifiedOwnership"] is not JsonArray { Count: 0 } ||
            !JsonNode.DeepEquals(confirmed["outputIdentity"], inspected["outputIdentity"]) ||
            !JsonNode.DeepEquals(confirmed["targets"], inspected["targets"]) ||
            LivePartWritePreflight.ReadFile(request.Master) != source || (plan.Count > 1 && HasOutputEntry()))
            throw new IOException("The exact closed split scope changed during planning.");
        var outputParent = confirmed["outputIdentity"]?.Deserialize<WriteFileIdentity>(JsonSerializerOptions.Web)
            ?? throw new IOException("The selected output parent could not be identified.");
        return new(source, outputParent, plan);

        bool HasOutputEntry() => Directory.EnumerateFileSystemEntries(request.OutputFolder).Any(path =>
            string.Equals(Path.GetFileName(path), masterName, StringComparison.OrdinalIgnoreCase));
    }

    internal static IReadOnlyList<Staged> Stage(string snapshot, OutputDirectory destination,
        IReadOnlyList<ConfigurationSplitOutputs.Row> outputs, HiddenDoc<ModelDoc2> hidden,
        HiddenDoc<ModelDoc2> writableHidden, Action requireSource, CancellationToken cancel)
    {
        var baseline = LivePartWritePreflight.ReadFile(snapshot);
        var expected = outputs.Select(item => item.Configuration).ToArray();
        var written = new List<Staged>(outputs.Count);
        foreach (var item in outputs)
        {
            requireSource();
            if (destination.Find(item.Leaf) is not null)
                throw new IOException("A private output name is already occupied.");
            var path = Path.Combine(destination.Path, item.Leaf);
            ClosedPartSnapshot.Copy(snapshot, path);
            var copy = LivePartWritePreflight.ReadFile(path);
            if (copy.Identity == baseline.Identity || copy.Sha256 != baseline.Sha256 || LivePartWritePreflight.ReadFile(snapshot) != baseline)
                throw new IOException("The private configuration copy was not an independent baseline.");
            var content = writableHidden.With(path, model =>
            {
                RequireWritableCopy(model, path);
                if (!ComObjects.AsStrings(model.GetConfigurationNames()).Order(StringComparer.Ordinal).SequenceEqual(expected))
                    throw new IOException("The private copy has a different configuration list.");
                foreach (var configurationName in expected)
                    RequireIndependentConfiguration(model, configurationName);
                model.ShowConfiguration2(item.Configuration);
                var extension = model.Extension;
                try
                {
                    ClosedPartStepExport.RequireConfiguration(model, extension, item.Configuration);
                    if (extension.ListExternalFileReferencesCount() != 0)
                        throw new IOException("The private master contains external references.");
                }
                finally { ComObjects.Release(extension); }
                var preserved = ConfiguredContent(model, cancel);
                foreach (var other in expected.Where(name => name != item.Configuration))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!model.DeleteConfiguration2(other))
                        throw new IOException($"SolidWorks could not remove configuration '{other}' from the private copy.");
                }
                if (!model.EditRebuild3() || ComObjects.AsStrings(model.GetConfigurationNames()) is not [var only] || only != item.Configuration ||
                    ConfiguredContent(model, cancel) != preserved)
                    throw new IOException("Pruning the private copy changed the selected configuration's measured content.");
                requireSource();
                destination.RequireCurrent();
                RequireWritableCopy(model, path);
                if (LivePartWritePreflight.ReadFile(path) != copy)
                    throw new IOException("The private output file changed before saving its reduced configuration.");
                int errors = 0, warnings = 0;
                if (!model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) || errors != 0 || warnings != 0)
                    throw new IOException($"Saving configuration '{item.Configuration}' failed ({errors}/{warnings}).");
                RequireWritableCopy(model, path);
                return preserved;
            }, cancel, allowedOpenWarnings: 0);
            var actual = LivePartWritePreflight.ReadFile(path);
            if (actual.Identity == baseline.Identity || actual.Sha256 == baseline.Sha256 || LivePartWritePreflight.ReadFile(snapshot) != baseline)
                throw new IOException("The output is not an independent configuration file.");
            written.Add(new(item.Configuration, item.Leaf, actual, content));
        }

        foreach (var output in written)
        {
            requireSource();
            using var sealedOutput = destination.OpenForBackup(output.Leaf);
            if (sealedOutput.State.Sha256 != output.Disk.Sha256 || StepOutputInventory.Wire(sealedOutput.State.Identity) != output.Disk.Identity)
                throw new IOException("A staged configuration changed before independent reopen.");
            var path = Path.Combine(destination.Path, output.Leaf);
            hidden.With(path, reopened =>
            {
                ClosedPartStepExport.RequireOwnedPart(reopened, path);
                if (ComObjects.AsStrings(reopened.GetConfigurationNames()) is not [var only] || only != output.Configuration ||
                    KitReader.ActiveConfigurationOf(reopened, DocType.Part) != output.Configuration ||
                    ConfiguredContent(reopened, cancel) != output.Content)
                    throw new IOException($"'{output.Leaf}' did not independently reopen with just its approved configuration.");
                return 0;
            }, cancel, allowedOpenWarnings: 0);
        }
        requireSource();
        return written;
    }

    private static void RequireIndependentConfiguration(ModelDoc2 model, string name)
    {
        var selected = model.GetConfigurationByName(name);
        try
        {
            if (selected is not Configuration configuration || configuration.IsDerived())
                throw new IOException("The candidate requires independently selectable top-level configurations.");
        }
        finally { ComObjects.Release(selected); }
    }

    private static void RequireWritableCopy(ModelDoc2 model, string path)
    {
        if (model is not PartDoc || model.Visible || model.IsOpenedReadOnly() ||
            !string.Equals(model.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The exact private configuration copy is no longer hidden or writable at its owned path.");
    }

    private static string ConfiguredContent(ModelDoc2 model, CancellationToken cancel) => ClosedPartEditAct.ReadSolidContentHash(model, cancel);
}
