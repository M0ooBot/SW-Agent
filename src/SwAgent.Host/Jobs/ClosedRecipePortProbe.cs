#if HOLD_OFF_PROBE && CLOSED_RECIPE_PORT_CANDIDATE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class ClosedRecipePortProbe
{
    private const string Root = @"C:\SwAgentSpikes\fixtures";
    private static readonly string[] UpgradeSeedNames = ["knob-1.sldprt", "knob-2.sldprt"];

    internal static JsonObject Run(ISldWorks app, JsonElement args, CancellationToken cancel)
    {
        if (app.GetDocumentCount() != 0)
            throw new IOException("This recipe fixture requires the disposable SolidWorks instance to be empty.");
        return args.GetProperty("action").GetString() switch
        {
            "prepareUpgrade" => PrepareUpgrade(app, cancel),
            "measureUpgrade" => Measure(app, args, cancel),
            _ => throw new ArgumentException("Unknown closed recipe fixture action."),
        };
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
