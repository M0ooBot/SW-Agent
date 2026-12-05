#if DEBUG
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class AgentAcceptanceFixture
{
    private static R3TemplateGroup? _r3Group;

    internal sealed record R3Template(string Path, FileFingerprint File, string Configuration, string ContentSha256, string Label);
    internal sealed record R3TemplateGroup(string Instance, InstanceRef Generation, string Lease, R3Template[] Templates);
    private sealed record R3Source(string DocumentRef, string Label);

    private static readonly string[] R3HeavyLabels = ["Bevel20", "Bevel35", "Crown40", "Crown55"];

    internal static R3TemplateGroup OpenR3TemplateGroup(string instance, InstanceRef generation, string lease)
    {
        RequireR3TemplateAuthority(instance, generation);
        if (_r3Group is not { } group || instance != group.Instance || generation != group.Generation || lease != group.Lease)
            throw new IOException("The private heavy cleanup create did not bind its prepared templates.");
        _r3Group = null;
        return group;
    }

    internal static string R3ExactHash(ModelDoc2 model, string configuration, CancellationToken cancel) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            AgentDocuments.ReadCheckpointContent(model, configuration, cancel, ownedArtifact: true))));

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
        if (sources is not { Length: 4 } || !sources.Select(source => source.Label).SequenceEqual(R3HeavyLabels) ||
            sources.Select(source => source.DocumentRef).Distinct(StringComparer.Ordinal).Count() != sources.Length)
            throw new IOException("Supply the exact four heavy gear source references in fixture order.");
        var initial = AgentDocuments.Inventory(app);
        if (initial.Length != sources.Length ||
            !initial.Select(item => item.DocumentRef).ToHashSet(StringComparer.Ordinal).SetEquals(sources.Select(source => source.DocumentRef)) ||
            initial.Any(item => item is not { Path.Length: 0, Visible: true, Dirty: true, Type: 1, Configuration: { Length: > 0 } } ||
                !AgentDocuments.IsOriginatingDocument(item.DocumentRef)))
            throw new IOException("The private CAD inventory must contain only the four exact owned untitled gear sources.");

        RequireHold();
        using var pinned = OutputDirectory.Pin(parent, FileObjectIdentity.ReadDirectory(parent));
        using var output = pinned.CreateChild("r3-heavy-templates");
        using var ui = new UiDocumentScope();
        using var reads = new AssemblyReads();
        var templates = new List<R3Template>();
        var originals = initial.ToHashSet();
        foreach (var source in sources)
        {
            RequireInventory(originals);
            using var live = AgentDocuments.Resolve(app, source.DocumentRef);
            var expected = live.State;
            if (!originals.Contains(expected) || live.Model is not PartDoc part || AgentDocuments.BodyCount(part) != 1)
                throw new IOException("The intended heavy source is no longer an unchanged single solid part.");
            AgentDocuments.RequireCheckpointPart(live.Model, expected);
            using var geometry = LiveStepGeometry.Capture(part);
            var configuration = expected.Configuration!;
            var hash = R3ExactHash(live.Model, configuration, cancel);
            var nativeSource = ui.Identify(live.Model);
            var activationError = 0;
            _ = reads.Keep(app.ActivateDoc3(expected.Title, false,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationError));
            if (activationError != 0 || ui.Active(app) != nativeSource)
                throw new IOException("The exact fixture source could not be activated without rebuilding.");
            RequireInventory(originals);
            var leaf = source.Label + ".prtdot";
            var target = Path.Combine(output.Path, leaf);
            if (output.Find(leaf) is not null || output.Find("~$" + leaf) is not null)
                throw new IOException("The private part-template target or lock path already exists.");
            live.Model.ClearSelection2(true);
            var errors = 0;
            var warnings = 0;
            var extension = reads.Keep(live.Model.Extension);
            const int options = (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy);
            RequireHold();
            if (!extension.SaveAs3(target, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, options, null, null, ref errors, ref warnings) ||
                errors != 0 || warnings != 0)
                throw new IOException($"The disposable {source.Label} native template copy failed ({errors}/{warnings}).");
            output.RequireCurrent();
            using var template = output.OpenForBackup(leaf);
            var file = FileFingerprint.Read(target);
            if (template.State.Identity != file.Identity || template.State.Sha256 != file.Sha256 || file.Length <= 0 ||
                R3ExactHash(live.Model, configuration, cancel) != hash)
                throw new IOException("The native template copy or its unchanged source could not be pinned.");
            RequireInventory(originals);

            // Verify the backup using the same documented native template allocation the grouped origin will use.
            RequireHold();
            if (reads.Keep(app.NewDocument(target, 0, 0, 0) as ModelDoc2) is not { } model || model is not PartDoc copy)
                throw new IOException("The pinned native part template did not create a new part.");
            var actual = AgentDocuments.Observe(app, model);
            if (actual is not { Path.Length: 0, Visible: true } || actual.Configuration != configuration ||
                originals.Any(item => item.DocumentRef == actual.DocumentRef) ||
                R3ExactHash(model, configuration, cancel) != hash || !geometry.Matches(copy, allowBooleanProof: true))
                throw new IOException("The new native template instance did not match the exact heavy source and solid geometry.");
            RequireInventory(originals.Append(actual));
            AgentDocuments.RequireUniqueCloseAlias(AgentDocuments.Inventory(app), actual);
            RequireHold();
            app.QuitDoc(actual.Title);
            RequireInventory(originals);
            if (FileFingerprint.Read(target) != file)
                throw new IOException("The verified template changed while native allocation was tested.");
            templates.Add(new(target, file, configuration, hash, source.Label));
        }

        // Every source has a separately verified native backup when the disposable originals are discarded.
        foreach (var source in sources)
        {
            RequireInventory(originals);
            var expected = originals.Single(item => item.DocumentRef == source.DocumentRef);
            var template = templates.Single(item => item.Label == source.Label);
            if (FileFingerprint.Read(template.Path) != template.File)
                throw new IOException("The verified source backup changed before disposal.");
            AgentDocuments.RequireUniqueCloseAlias(AgentDocuments.Inventory(app), expected);
            RequireHold();
            app.QuitDoc(expected.Title);
            originals.Remove(expected);
            RequireInventory(originals);
        }
        var group = new R3TemplateGroup(fixtureInstance, generation, Guid.NewGuid().ToString("N"), [.. templates]);
        _r3Group = group;
        return JsonSerializer.SerializeToNode(group, JsonSerializerOptions.Web)!.AsObject();

        void RequireInventory(IEnumerable<AgentDocumentState> expected)
        {
            RequireHold();
            var actual = AgentDocuments.Inventory(app);
            if (actual.Length != app.GetDocumentCount() || !actual.ToHashSet().SetEquals(expected))
                throw new IOException("The exact isolated R3 template source inventory changed.");
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!hold.IsHolding)
                throw new IOException("The private template operation no longer holds input.");
        }
    }
}
#endif
