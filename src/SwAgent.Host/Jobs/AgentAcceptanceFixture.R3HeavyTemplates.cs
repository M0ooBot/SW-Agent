#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class AgentAcceptanceFixture
{
    private static R3TemplateGroup? _r3Group;

    internal sealed record R3Template(string Path, FileFingerprint File, string Configuration, string ContentSha256,
        string Label, int Teeth, int EquationDrivenCurves, int Arcs, int RebasedCurves, string SourceContentSha256);
    internal sealed record R3TemplateGroup(string Instance, InstanceRef Generation, string Lease, R3Template[] Templates,
        FileObjectIdentity DirectoryIdentity);
    internal const string R3HeavyPurpose = "R3 private heavy cleanup fixture";
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record R3Source(string DocumentRef, string Label, string ArtifactRef, string ChangeId);

    private sealed record R3Design(string Label, int Teeth, int EquationDrivenCurves, int MinimumArcs);

    // The pinned Gear Generator recipes use equation-driven sections for cone bevels
    // and arcs for crowns. Both families use the native Count@Teeth dimension.
    private static readonly R3Design[] R3HeavyDesigns =
        [new("Bevel20", 20, 4, 0), new("Bevel35", 35, 4, 0), new("Crown40", 40, 0, 4), new("Crown55", 55, 0, 4)];

    internal static string? R3HeavyLease(AgentWriteRequest request) =>
        request.Purpose == R3HeavyPurpose
            ? request.Params["r3HeavyLease"]?.GetValue<string>() ??
                throw new IOException("The private heavy cleanup fixture requires its prepared lease.")
            : null;

    internal static R3TemplateGroup InspectR3TemplateGroup(DataRoot data, AttachedInstance attached, string lease)
    {
        var generation = new InstanceRef(attached.Pid, attached.Started);
        if (data.Instance is not { } instance)
            throw new IOException("The private heavy cleanup fixture requires an isolated worker.");
        RequireR3TemplateAuthority(instance, generation);
        if (_r3Group is not { } group || instance != group.Instance || generation != group.Generation || lease != group.Lease)
            throw new IOException("The private heavy cleanup create did not bind its prepared templates.");
        return group;
    }

    internal static R3TemplateGroup ConsumeR3TemplateGroup(DataRoot data, AttachedInstance attached, string lease)
    {
        var group = InspectR3TemplateGroup(data, attached, lease);
        _r3Group = null;
        return group;
    }

    internal static OutputDirectory PinR3Templates(R3TemplateGroup group) =>
        OutputDirectory.Pin(Path.GetDirectoryName(group.Templates[0].Path)!, group.DirectoryIdentity);

    internal static void RequireR3Template(OutputDirectory directory, R3Template template, OutputFileState? pinned = null)
    {
        directory.RequireCurrent();
        var leaf = Path.GetFileName(template.Path);
        if (pinned is not null && (pinned.Identity != template.File.Identity || pinned.Length != template.File.Length ||
                pinned.Sha256 != template.File.Sha256) ||
            !PathIdentity.Comparer.Equals(template.Path, Path.Combine(directory.Path, leaf)) ||
            directory.Find(leaf) != template.File.Identity || FileFingerprint.Read(template.Path) != template.File ||
            directory.Find("~$" + leaf) is not null)
            throw new IOException("The approved private heavy template identity, bytes or lock state changed.");
    }

    internal static (string Content, int Arcs) ReadR3Content(ModelDoc2 model, AgentDocumentState document,
        int expectedTeeth, int expectedCurves, int minimumArcs, CancellationToken cancel)
    {
        AgentDocuments.RequireCheckpointPart(model, document);
        var teeth = ReleasedBevelFixture.ReadPatternCount(model);
        if (teeth != expectedTeeth)
            throw new IOException(FormattableString.Invariant(
                $"The native tooth pattern of '{document.Title}' ({document.DocumentRef}) reports {teeth}, expected {expectedTeeth}."));

        var (content, profiles) = LivePartStructure.MeasureFixtureSketchProfiles(() =>
            AgentDocuments.ReadCheckpointContent(model, document.Configuration!, cancel, ownedArtifact: true));
        var (exactCurves, arcs) = CountR3SketchProfiles(profiles);
        if (exactCurves != expectedCurves || arcs < minimumArcs)
            throw new IOException($"The native {teeth}-tooth profiles of '{document.Title}' ({document.DocumentRef}) " +
                $"reported {exactCurves} equation-driven splines and {arcs} arcs. " +
                $"The pinned recipe requires {expectedCurves} equation-driven splines and at least {minimumArcs} arcs.");
        return (content, arcs);
    }

    internal static (int EquationDrivenCurves, int Arcs) CountR3SketchProfiles(
        IEnumerable<LivePartStructure.FixtureSketchProfile> profiles)
    {
        // Absorbed sketches can appear at two levels in the native traversal. Their feature ID
        // identifies the sketch within this document. Keep every segment occurrence within it.
        var equations = 0;
        var arcs = 0;
        foreach (var visits in profiles.GroupBy(profile => profile.FeatureId))
        {
            var profile = visits.First();
            if (visits.Any(visit => visit != profile))
                throw new IOException($"The native sketch '{profile.Name}' reported inconsistent profile counts across visits.");
            equations += profile.EquationDrivenCurves;
            arcs += profile.Arcs;
        }
        return (equations, arcs);
    }

    private static void RequireR3TemplateAuthority(string instance, InstanceRef generation)
    {
        if (!Regex.IsMatch(instance, @"\Ae3saveset[a-f0-9]{14}\z") ||
            !Endpoints.TryParseInstance(System.Environment.GetEnvironmentVariable("SW_AGENT_TEST_R3_HEAVY") ?? "", out var pin) ||
            pin.Pid != generation.Pid || pin.Start != generation.Start)
            throw new IOException("R3 heavy templates require an explicitly pinned disposable CAD generation.");
    }

    private static JsonObject PrepareR3HeavyTemplates(ISldWorks app, AttachedInstance attached, string fixtureInstance,
        string path, string input, FrameInputHold hold, CancellationToken cancel)
    {
        var generation = new InstanceRef(attached.Pid, attached.Started);
        RequireR3TemplateAuthority(fixtureInstance, generation);
        var parent = Path.Combine(@"C:\SwAgentSpikes", fixtureInstance + "-output");
        if (!PathIdentity.Comparer.Equals(path, Path.Combine(parent, "r3-heavy-templates")) ||
            _r3Group is not null)
            throw new IOException("Use the vacant private R3 template directory.");
        var sources = JsonSerializer.Deserialize<R3Source[]>(input, JsonSerializerOptions.Web);
        if (sources is not { Length: 4 } ||
            sources.Any(source => source?.DocumentRef is not { Length: 41 } reference ||
                !reference.StartsWith("document:", StringComparison.Ordinal) || !Guid.TryParseExact(reference.AsSpan(9), "N", out _)) ||
            !AgentCleanupRequest.ValidArtifactRefs(sources.Select(source => source.ArtifactRef).ToArray()) ||
            !sources.Select(source => source.Label).SequenceEqual(R3HeavyDesigns.Select(design => design.Label)) ||
            sources.Select(source => source.DocumentRef).Distinct(StringComparer.Ordinal).Count() != sources.Length ||
            sources.Select(source => source.ChangeId).Distinct(StringComparer.Ordinal).Count() != sources.Length)
            throw new IOException("Supply the exact four heavy gear source references in fixture order.");
        var initial = AgentDocuments.Inventory(app);
        if (initial.Length != sources.Length ||
            !initial.Select(item => item.DocumentRef).ToHashSet(StringComparer.Ordinal).SetEquals(sources.Select(source => source.DocumentRef)) ||
            initial.Any(item => item is not { Path.Length: 0, Visible: true, Dirty: true, Type: 1, Configuration: { Length: > 0 } }))
            throw new IOException("The private CAD inventory must contain only the four exact owned untitled gear sources.");

        RequireInventory(initial, "before binding ownership");
        var originalByReference = initial.ToDictionary(document => document.DocumentRef, StringComparer.Ordinal);
        var originOwner = sources.Select(source => AgentDocuments.R3FixtureSource(
            new AgentDocumentArtifact(source.ArtifactRef, source.ChangeId, originalByReference[source.DocumentRef])).Owner)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (originOwner.Length != 1)
            throw new IOException("The four R3 source proofs must belong to the same originating owner session.");

        RequireHold();
        using var pinned = OutputDirectory.Pin(parent, FileObjectIdentity.ReadDirectory(parent));
        using var output = pinned.CreateChild("r3-heavy-templates");
        using var ui = new UiDocumentScope();
        var templates = new List<R3Template>();
        var originals = initial.ToHashSet();
        for (var index = 0; index < sources.Length; index++)
        {
            var source = sources[index];
            var design = R3HeavyDesigns[index];
            RequireHold();
            RequireInventory(originals, $"before preparing {source.Label}");
            using var live = AgentDocuments.Resolve(app, source.DocumentRef);
            var expected = live.State;
            if (!originals.Contains(expected) || live.Model is not PartDoc part || AgentDocuments.BodyCount(part) != 1)
                throw new IOException("The intended heavy source is no longer an unchanged single solid part.");
            var ownership = new AgentDocumentArtifact(source.ArtifactRef, source.ChangeId, expected);
            var witness = AgentDocuments.R3FixtureSource(ownership);
            var sourceEvidence = ReadR3Content(live.Model, expected, design.Teeth, design.EquationDrivenCurves, design.MinimumArcs, cancel);
            using var geometry = LiveStepGeometry.Capture(part);
            var configuration = expected.Configuration!;
            var hash = AgentDocuments.ContentHash(sourceEvidence.Content);
            var leaf = source.Label + ".prtdot";
            var target = Path.Combine(output.Path, leaf);
            var file = WriteTemplate(live.Model, expected, witness.SaveCopy, witness.RequireNoMutation,
                geometry, sourceEvidence.Content, source.Label, leaf, target);
            using var template = output.OpenForBackup(leaf);
            if (template.State.Identity != file.Identity || template.State.Sha256 != file.Sha256 || file.Length <= 0 ||
                AgentDocuments.ReadCheckpointContent(live.Model, configuration, cancel, ownedArtifact: true) != sourceEvidence.Content)
                throw new IOException("The native template copy or its unchanged source could not be pinned.");
            RequireInventory(originals, $"after converting {source.Label}");

            // Verify the backup using the same documented native template allocation the grouped origin will use.
            RequireHold();
            object? candidate = null;
            AgentDocumentState? owned = null;
            try
            {
                candidate = app.NewDocument(target, 0, 0, 0);
                if (candidate is not ModelDoc2 model || model is not PartDoc)
                    throw new IOException("The pinned native part template did not create a new part.");
                var actual = AgentDocuments.Observe(app, model);
                if (actual is not { Path.Length: 0, Visible: true, Type: 1 } || actual.Configuration != configuration ||
                    originals.Any(item => item.DocumentRef == actual.DocumentRef))
                    throw new IOException("The template verification did not allocate a distinct visible untitled part.");
                RequireInventory(originals.Append(actual), $"after instantiating {source.Label}");
                owned = actual;
                var comparison = AgentDocuments.CompareCheckpointCopy(live.Model, model, expected, 1, geometry,
                    sourceEvidence.Content, ownedArtifact: true, cancel);
                if (comparison.Mismatches.Length != 0)
                    throw new IOException(AgentDocuments.CopyMismatchMessage(comparison.Mismatches));
                var actualEvidence = ReadR3Content(model, actual, design.Teeth, design.EquationDrivenCurves, design.MinimumArcs, cancel);
                if (template.ReadCurrentState() != template.State || AgentDocuments.Observe(app, model) != actual)
                    throw new IOException("Template bytes or the verification part changed during copy comparison.");
                CloseVerified(model, actual, originals.Append(actual), originals);
                if (FileFingerprint.Read(target) != file)
                    throw new IOException("The verified template changed while native allocation was tested.");
                templates.Add(new(target, file, configuration, AgentDocuments.ContentHash(actualEvidence.Content),
                    source.Label, design.Teeth, design.EquationDrivenCurves, actualEvidence.Arcs, comparison.Rebased, hash));
            }
            catch (Exception failure) when (CanInspectRetainedFixture(failure))
            {
                throw ReportFailedAllocation(candidate as ModelDoc2, owned, null, $"template '{target}'", failure);
            }
            finally { ComObjects.Release(candidate); }
        }

        // Flush the proof before retiring any source, and keep every verified backup pinned
        // until the last source has been observed absent.
        var backups = new List<OutputDirectory.OutputFile>();
        try
        {
            foreach (var template in templates)
            {
                var pinnedBackup = output.OpenForBackup(Path.GetFileName(template.Path));
                backups.Add(pinnedBackup);
                RequireR3Template(output, template);
                if (pinnedBackup.State.Identity != template.File.Identity || pinnedBackup.State.Sha256 != template.File.Sha256)
                    throw new IOException("The verified native backup changed before all sources could be retired.");
            }

            const string manifestLeaf = "verified-templates.json";
            var manifest = Path.Combine(output.Path, manifestLeaf);
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                instance = fixtureInstance,
                generation,
                sources = sources.Select(source => new AgentDocumentArtifact(source.ArtifactRef,
                    source.ChangeId, originalByReference[source.DocumentRef])),
                templates,
            }, JsonSerializerOptions.Web);
            output.RequireCurrent();
            AtomicFile.Write(manifest, manifestBytes, flushToDisk: true, overwrite: false);
            using var manifestPin = output.OpenForBackup(manifestLeaf);
            if (manifestPin.State.Sha256 != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(manifestBytes)))
                throw new IOException("The durable private native template manifest could not be verified.");
            for (var index = 0; index < sources.Length; index++)
            {
                RequireInventory(originals, $"before retiring {sources[index].Label}");
                var source = sources[index];
                var expected = originalByReference[source.DocumentRef];
                var witness = AgentDocuments.R3FixtureSource(new(source.ArtifactRef, source.ChangeId, expected));
                if (witness.Owner != originOwner[0])
                    throw new IOException("The source ownership changed before verified retirement.");
                var backup = backups[index];
                if (backup.ReadCurrentState() != backup.State)
                    throw new IOException("The verified source backup changed before disposal.");
                using var sourceDocument = AgentDocuments.Resolve(app, expected.DocumentRef);
                CloseVerified(sourceDocument.Model, expected, originals, originals.Where(item => item != expected),
                    witness.RequireNoMutation);
                originals.Remove(expected);
            }

            RequireHold();
            var group = new R3TemplateGroup(fixtureInstance, generation, Guid.NewGuid().ToString("N"), [.. templates], output.Identity);
            _r3Group = group;
            var result = JsonSerializer.SerializeToNode(group, JsonSerializerOptions.Web)!.AsObject();
            result["manifest"] = manifest;
            return result;
        }
        finally
        {
            foreach (var backup in backups)
                backup.Dispose();
        }

        FileFingerprint WriteTemplate(ModelDoc2 source, AgentDocumentState expected, Action<string, Action> saveSourceCopy,
            Action requireNoMutation, LiveStepGeometry geometry, string content, string label, string templateLeaf, string target)
        {
            // SolidWorks 2024 SP5 changes the source title when SaveAs3 targets .prtdot, even with Copy.
            // Convert a separately opened, verified .sldprt instead of allowing that transition on the source.
            var copyLeaf = label + "-conversion.sldprt";
            var copyPath = Path.Combine(output.Path, copyLeaf);
            Activate(source, expected);
            RequireInventory(originals, $"before saving the {label} conversion copy");
            RequireVacant(copyLeaf);
            RequireVacant(templateLeaf);
            requireNoMutation();
            saveSourceCopy(copyPath, () => SaveNative(source, copyPath,
                swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy));
            requireNoMutation();
            RequireInventory(originals, $"after saving the {label} conversion copy");
            var copyFile = FileFingerprint.Read(copyPath);
            FileFingerprint templateFile;
            using (var copyPin = output.PinAgainstReplacement(copyLeaf, out var copyIdentity))
            {
                if (copyIdentity != copyFile.Identity || copyFile.Length <= 0)
                    throw new IOException($"The private {label} conversion copy could not be pinned.");
                RequireHold();
                var errors = 0;
                var warnings = 0;
                object? opened = null;
                AgentDocumentState? owned = null;
                string? conversionTarget = null;
                try
                {
                    opened = app.OpenDoc6(copyPath, (int)swDocumentTypes_e.swDocPART,
                        (int)swOpenDocOptions_e.swOpenDocOptions_Silent, expected.Configuration!, ref errors, ref warnings);
                    if (opened is not ModelDoc2 copy || copy is not PartDoc)
                        throw new IOException($"SolidWorks could not open the private {label} conversion copy ({errors}/{warnings}).");
                    var state = AgentDocuments.Observe(app, copy);
                    if (state is not { Type: 1, Visible: true } || state.Configuration != expected.Configuration ||
                        !PathIdentity.Comparer.Equals(state.Path, copyPath) ||
                        originals.Any(item => item.DocumentRef == state.DocumentRef))
                        throw new IOException($"The {label} conversion did not open a distinct private native part.");
                    RequireInventory(originals.Append(state), $"after opening the {label} conversion copy");
                    owned = state;
                    if (errors != 0 || warnings != 0)
                        throw new IOException($"SolidWorks reported an error or warning opening the private {label} conversion copy ({errors}/{warnings}).");
                    var comparison = AgentDocuments.CompareCheckpointCopy(source, copy, expected, 1, geometry, content,
                        ownedArtifact: true, cancel);
                    if (comparison.Mismatches.Length != 0)
                        throw new IOException(AgentDocuments.CopyMismatchMessage(comparison.Mismatches));
                    Activate(copy, state);
                    RequireInventory(originals.Append(state), $"before converting the {label} native template");
                    if (FileFingerprint.Read(copyPath) != copyFile)
                        throw new IOException($"The private {label} conversion copy changed before conversion.");
                    RequireVacant(templateLeaf);
                    conversionTarget = target;
                    SaveNative(copy, target, swSaveAsOptions_e.swSaveAsOptions_Silent);
                    output.RequireCurrent();
                    templateFile = FileFingerprint.Read(target);
                    if (templateFile.Length <= 0 || templateFile.Identity == copyIdentity)
                        throw new IOException($"The private {label} template was not saved as a distinct nonempty file.");
                    var converted = AgentDocuments.Observe(app, copy);
                    if (!IsConversionState(state, converted, target))
                        throw new IOException($"SolidWorks did not preserve the private {label} conversion document identity. " +
                            $"Before conversion: {state}. After conversion: {converted}.");
                    CloseVerified(copy, converted, originals.Append(converted), originals);
                }
                catch (Exception failure) when (CanInspectRetainedFixture(failure))
                {
                    throw ReportFailedAllocation(opened as ModelDoc2, owned, conversionTarget,
                        $"conversion backup '{copyPath}' and any generated template '{target}'", failure);
                }
                finally { ComObjects.Release(opened); }
            }
            using (var templatePin = output.PinAgainstReplacement(templateLeaf, out var templateIdentity))
            {
                if (templateIdentity != templateFile.Identity)
                    throw new IOException($"The private {label} template changed identity before it could be flushed.");
                using var file = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                if (FileObjectIdentity.ReadSingleStream(file.SafeFileHandle) != templateIdentity)
                    throw new IOException($"The private {label} template could not be flushed through its verified identity.");
                file.Flush(flushToDisk: true);
            }
            if (FileFingerprint.Read(copyPath) != copyFile || output.Find("~$" + copyLeaf) is not null)
                throw new IOException($"The private {label} conversion input changed while producing the template.");
            output.DeleteChildFile(copyLeaf, copyFile.Identity);
            return templateFile;
        }

        static bool IsConversionState(AgentDocumentState owned, AgentDocumentState observed, string target)
        {
            var alias = Path.GetFileNameWithoutExtension(observed.Title);
            return observed.DocumentRef == owned.DocumentRef && observed.Type == owned.Type &&
                observed.Configuration == owned.Configuration && observed.Visible == owned.Visible &&
                (PathIdentity.Comparer.Equals(observed.Path, target) || PathIdentity.Comparer.Equals(observed.Path, owned.Path)) &&
                (PathIdentity.Comparer.Equals(alias, Path.GetFileNameWithoutExtension(target)) ||
                    PathIdentity.Comparer.Equals(alias, Path.GetFileNameWithoutExtension(owned.Title)));
        }

        static bool CanInspectRetainedFixture(Exception failure) =>
            failure is not OperationCanceledException && !ComErrors.IsDisconnect(failure) && !ComErrors.IsServerFault(failure);

        IOException ReportFailedAllocation(ModelDoc2? model, AgentDocumentState? owned, string? conversionTarget,
            string retainedFiles, Exception failure)
        {
            var recovery = "Any unverified live allocation was left open.";
            if (model is not null && owned is not null)
            {
                var description = $"'{owned.Title}' ({owned.DocumentRef})";
                try
                {
                    RequireHold();
                    var observed = AgentDocuments.Inventory(app).SingleOrDefault(item => item.DocumentRef == owned.DocumentRef);
                    if (observed is null)
                        RequireInventory(originals, $"while checking whether {description} already closed");
                    else if (observed == owned || conversionTarget is not null && IsConversionState(owned, observed, conversionTarget))
                        CloseVerified(model, observed, originals.Append(observed), originals);
                    else
                        throw new IOException($"Its observed live state changed to {observed}.");
                    recovery = $"{description} is verified closed.";
                }
                catch (Exception cleanupFailure) when (CanInspectRetainedFixture(cleanupFailure))
                {
                    recovery = $"Retirement of {description} could not be verified: {cleanupFailure.Message}";
                }
            }
            return new IOException($"{failure.Message} {recovery} Inspect any files left at {retainedFiles}.", failure);
        }

        void Activate(ModelDoc2 model, AgentDocumentState expected)
        {
            RequireHold();
            var identity = ui.Identify(model);
            var error = 0;
            var activated = app.ActivateDoc3(expected.Title, false,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
            try
            {
                if (error != 0 || ui.Active(app) != identity)
                    throw new IOException($"The exact fixture document '{expected.Title}' could not be activated without rebuilding.");
            }
            finally { ComObjects.Release(activated); }
        }

        void SaveNative(ModelDoc2 model, string target, swSaveAsOptions_e options)
        {
            RequireHold();
            model.ClearSelection2(true);
            var errors = 0;
            var warnings = 0;
            var extension = model.Extension;
            try
            {
                RequireHold();
                if (!extension.SaveAs3(target, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)options,
                    null, null, ref errors, ref warnings) || errors != 0 || warnings != 0)
                    throw new IOException($"The private native save to '{target}' failed ({errors}/{warnings}).");
            }
            finally { ComObjects.Release(extension); }
        }

        void RequireVacant(string leaf)
        {
            if (output.Find(leaf) is not null || output.Find("~$" + leaf) is not null)
                throw new IOException($"The private target or lock path for '{leaf}' already exists.");
        }

        void CloseVerified(ModelDoc2 model, AgentDocumentState exact, IEnumerable<AgentDocumentState> before,
            IEnumerable<AgentDocumentState> after, Action? requireNoMutation = null)
        {
            RequireHold();
            RequireInventory(before, $"before scanning references to '{exact.Title}'");
            AgentDocuments.RequireNoIncomingReferences(app, model, ui, [], cancel);
            AgentDocuments.RequireUniqueCloseAlias(RequireInventory(before, $"before closing '{exact.Title}'"), exact);
            if (AgentDocuments.Observe(app, model) != exact)
                throw new IOException("The exact disposable document changed immediately before retirement.");
            RequireHold();
            requireNoMutation?.Invoke();
            app.QuitDoc(exact.Title);
            RequireInventory(after, $"after closing '{exact.Title}'");
        }

        AgentDocumentState[] RequireInventory(IEnumerable<AgentDocumentState> expected, string stage)
        {
            var actual = AgentDocuments.Inventory(app);
            var count = app.GetDocumentCount();
            var wanted = expected.ToHashSet();
            var observed = actual.ToHashSet();
            if (actual.Length != count || actual.Length != wanted.Count || !observed.SetEquals(wanted))
                throw new IOException($"The exact isolated R3 template source inventory changed {stage}. " +
                    $"Native count: {count}; observed count: {actual.Length}; expected count: {wanted.Count}. " +
                    $"Expected states absent: {string.Join("; ", wanted.Except(observed))}. " +
                    $"Unexpected states observed: {string.Join("; ", observed.Except(wanted))}.");
            return actual;
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!hold.IsHolding)
                throw new IOException("The private template operation no longer holds input.");
        }
    }
}

internal static partial class AgentDocuments
{
    internal static (string Owner, Action<string, Action> SaveCopy, Action RequireNoMutation) R3FixtureSource(AgentDocumentArtifact expected)
    {
        var witness = _registry?.Artifacts.GetValueOrDefault(expected.ArtifactRef);
        if (witness?.Artifact != expected || witness.OwnerSessionId is not { Length: > 0 } owner ||
            witness.CleanupProofRefusal is not null)
            throw new IOException("The private R3 source did not match a proven artifact and its originating change.");
        witness.RequireNoMutationBeforeClose();
        return (owner, witness.WithCheckpointCopy, witness.RequireNoMutationBeforeClose);
    }
}
#endif
