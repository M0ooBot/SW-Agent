using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Smoke;

/// <summary>Runs exact installed E1 recipes against private worker fixtures without requesting write approval.</summary>
internal static class WriteRecipeSmoke
{
    private const string Select = "reading-04-read-the-selection";
    private const string Export = "files-04-export-a-body-to-step";
    private static readonly string[] Subjects =
    [
        "curves-07-rename-a-feature",
        "curves-08-rebuild-once",
        "curves-11-feature-tree-folders",
        "features-04-read-a-features-dimensions",
        Export,
        Select,
    ];
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var process, var start, var fixture, var database, var zip, var version, var digest, var output] ||
            !int.TryParse(process, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
            !DateTimeOffset.TryParseExact(start, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var started))
        {
            Console.Error.WriteLine("Use write-recipe-evidence with an empty dedicated SolidWorks generation, prepared Spike 02 source, database checkout, candidate package and new evidence directory.");
            return 2;
        }

        try
        {
            Require(!Path.Exists(output), "Use a new evidence directory.");
            Require(PackageVerifier.Sha256File(zip).Equals(digest, StringComparison.OrdinalIgnoreCase), "The candidate ZIP digest differs.");
            var instance = "smoke-write-" + Guid.NewGuid().ToString("N")[..12];
            var (exit, install) = await KnowledgeSmoke.InstallAsync(instance, zip).ConfigureAwait(false);
            Require(exit == 0, "Installing the isolated candidate failed: " + install);
            var data = DataRoot.ForCurrentUser(instance);
            var package = KnowledgePackage.Load(data.SkillsVersionDir(version));
            Require(package.Version == version, "The installed package version differs.");
            var recipes = Recipes(package, database);

            var generation = FormattableString.Invariant($"{pid}@{started.UtcTicks}");
            await using var bridge = await SmokeBridge.LaunchAsync(instance, ["--test-allow", generation, "--test-jobs"]).ConfigureAwait(false);
            await using var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
            var status = await WaitReady(shim, pid).ConfigureAwait(false);
            Require(DateTimeOffset.Parse((string)status["solidWorks"]!["started"]!, CultureInfo.InvariantCulture) == started &&
                (string?)status["versions"]?["package"] == version && (bool?)status["versions"]?["packageInstalled"] == true &&
                ((string?)status["versions"]?["kit"]) == File.ReadAllText(Path.Combine(database, "kit.version")).Trim(),
                "Unexpected SolidWorks generation, candidate package or Kit.");
            var revision = (string)status["solidWorks"]!["revision"]!;
            await Test(shim, "undoProbe", new { action = "prepare", fixtureRun = fixture, pid }).ConfigureAwait(false);

            var results = new JsonArray();
            foreach (var recipe in recipes)
            {
                var observed = recipe.Id == Select
                    ? await RunSelection(shim, recipe.Source).ConfigureAwait(false)
                    : await Test(shim, "closedStepProbe", new { recipeId = recipe.Id, recipeSource = recipe.Source }).ConfigureAwait(false);
                if (recipe.Id == Export)
                    CheckExport(observed);
                else if (recipe.Id != Select)
                    CheckNative(observed);
                results.Add(new JsonObject { ["id"] = recipe.Id, ["recipeSha256"] = recipe.Sha256, ["observation"] = observed });
                Console.WriteLine($"PASS {recipe.Id} SHA-256 {recipe.Sha256}");
            }
            var inventory = await Call(shim, "sw_query", new { code = "OpenDocuments().Count" }).ConfigureAwait(false);
            Require((int?)inventory["value"] == 0, "Recipe smoke left a document open.");

            Directory.CreateDirectory(output);
            await File.WriteAllTextAsync(Path.Combine(output, "results.json"), new JsonObject
            {
                ["revision"] = revision,
                ["kitVersion"] = status["versions"]!["kit"]!.DeepClone(),
                ["packageVersion"] = version,
                ["zipSha256"] = digest.ToLowerInvariant(),
                ["manifestSha256"] = package.PackageJsonSha256,
                ["recipes"] = results,
            }.ToJsonString(new() { WriteIndented = true })).ConfigureAwait(false);
            return 0;
        }
#pragma warning disable CA1031 // A failed acceptance run must exit without producing a passing evidence report.
        catch (Exception error)
#pragma warning restore CA1031
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task<JsonObject> WaitReady(SmokeShim shim, int pid)
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while (true)
        {
            var status = await Call(shim, "sw_status", new { detail = "full" }).ConfigureAwait(false);
            if ((string?)status["connection"] == "attached" && (int?)status["solidWorks"]?["pid"] == pid &&
                (int?)status["openDocuments"] == 0)
                return status;
            await Task.Delay(200, wait.Token).ConfigureAwait(false);
        }
    }

    private static Recipe[] Recipes(KnowledgePackage package, string database)
    {
        var installedManifest = SameBytes(package.SkillFilePath("manifest.json"), Path.Combine(database, "manifest.json"));
        var entries = JsonNode.Parse(installedManifest)!["entries"]!.AsArray();
        return Subjects.Select(id =>
        {
            var entry = entries.Single(row => (string?)row?["id"] == id)!;
            var path = (string?)entry["recipe"]?["path"];
            Require(path is not null && PackagePath.Problem(path) is null, "The candidate lacks a valid recipe path for " + id);
            var bytes = SameBytes(package.SkillFilePath(path!), Path.Combine(database, path!));
            return new Recipe(id, Utf8.GetString(bytes), PackageVerifier.Sha256(bytes));
        }).ToArray();
    }

    private static byte[] SameBytes(string installed, string source)
    {
        var bytes = File.ReadAllBytes(installed);
        Require(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(source)), "Installed bytes differ from " + Path.GetFileName(source));
        return bytes;
    }

    private static async Task<JsonNode> RunSelection(SmokeShim shim, string source)
    {
        const string fixture = "dimension";
        var baseline = await Test(shim, "undoProbe", new { action = "open", fixture }).ConfigureAwait(false);
        try
        {
            var path = (string)baseline["path"]!;
            const string planeName = "Right Plane";
            const int mark = 17;
            var parameters = new { titleSubstring = Path.GetFileNameWithoutExtension(path), planeName, mark };
            const string observe = """
                var doc = Kit.Docs.FindOpenDocument(ctx.Params.GetString("titleSubstring"));
                var selection = (SelectionMgr)doc!.SelectionManager;
                ctx.SetResult(selection.GetSelectedObjectCount2(-1));
                """;
            async Task<JsonNode> Snippet(string code) =>
                (await Call(shim, "sw_run_snippet", new
                {
                    code, purpose = "Verify the selection recipe on a disposable part.", effects = "read-only",
                    targets = new[] { path }, @params = parameters,
                }).ConfigureAwait(false))["value"]!.DeepClone();

            var before = await Snippet(observe).ConfigureAwait(false);
            var selected = await Snippet(source).ConfigureAwait(false);
            var after = await Snippet(observe).ConfigureAwait(false);
            Require((int?)before == 0 && (int?)selected["count"] == 1 && (string?)selected["selectedType"] == "swSelDATUMPLANES" &&
                (int?)after == 0 && JsonNode.DeepEquals(baseline, await Test(shim, "undoProbe", new { action = "sample", fixture }).ConfigureAwait(false)),
                "The marked selection or restoration differed.");
            return new JsonObject
            {
                ["plane"] = planeName, ["mark"] = mark, ["beforeCount"] = before, ["selected"] = selected, ["afterCount"] = after,
                ["documentPreserved"] = true,
            };
        }
        finally
        {
            await Test(shim, "undoProbe", new { action = "close", fixture }).ConfigureAwait(false);
        }
    }

    private static void CheckNative(JsonNode result)
    {
        Require((string?)result["write"]?["stage"] == "verified" &&
            (string?)result["originalSha256"] != (string?)result["changedSha256"] &&
            (string?)result["originalSha256"] == (string?)result["restoredSha256"],
            "The native fixture's publication or byte-exact restoration differed.");
    }

    private static void CheckExport(JsonNode result)
    {
        var report = result["write"]!;
        var path = (string)report["destination"]!;
        Require((int?)result["preferenceBefore"] == 203 && (int?)result["preferenceAfter"] == 203 &&
            (string?)report["stage"] == "verified" &&
            File.ReadLines(path).Take(30).Any(line => line.Contains("AUTOMOTIVE_DESIGN", StringComparison.Ordinal)) &&
            File.ReadLines(path).Any(line => line.Contains("MANIFOLD_SOLID_BREP", StringComparison.Ordinal)),
            "The AP214 export or restoration of the original AP203 preference differed.");
    }

    private static async Task<JsonNode> Test(SmokeShim shim, string what, object args) =>
        (await Call(shim, "test_job", new { what, args, timeoutSeconds = 120 }).ConfigureAwait(false))["value"]!.DeepClone();

    private static async Task<JsonObject> Call(SmokeShim shim, string tool, object args)
    {
        var (result, error) = await shim.CallToEndAsync(tool, args, Timeout).ConfigureAwait(false);
        Require(!error && (bool?)result["ok"] == true && (bool?)result["pending"] != true, $"{tool} failed: {result}");
        return result;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record Recipe(string Id, string Source, string Sha256);
}
