using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Smoke;

/// <summary>Runs the exact checked-out Phase D recipes and the locally installed measurement script.</summary>
internal static class RecipeEvidenceSmoke
{
    private static readonly string[] Subjects =
    [
        "connect-07-find-open-document",
        "connect-08-find-feature-by-name",
        "reading-09-bounding-box",
        "reading-10-mass-properties-as-an-oracle",
    ];
    private const string Measure = "measure-part";
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private static readonly JsonSerializerOptions RecordOptions = new() { WriteIndented = true };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string[] Axes = ["X", "Y", "Z"];

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var processId, var start, var library, var distro, var database, var zip, var version, var digest, var evidence]
            || !int.TryParse(processId, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            || pid <= 0 || !DateTimeOffset.TryParseExact(start, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var started))
        {
            Console.Error.WriteLine("recipe-evidence needs the dedicated SolidWorks PID and its round-trip start time, material library, WSL distro, database checkout, candidate ZIP, version, ZIP SHA-256, and a new evidence directory.");
            return 2;
        }

        try
        {
            evidence = Path.GetFullPath(evidence);
            Require(!Path.Exists(evidence), "Choose a new evidence output directory.");
            Require(PackageVerifier.Sha256File(zip).Equals(digest, StringComparison.OrdinalIgnoreCase), "The candidate ZIP SHA-256 differs.");
            string manifestDigest;
            using (var archive = ZipFile.OpenRead(zip))
            using (var manifest = (archive.GetEntry("package.json")
                ?? throw new InvalidOperationException("The candidate ZIP has no package.json.")).Open())
                manifestDigest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(manifest));
            var instance = "smoke-recipes-" + Guid.NewGuid().ToString("N")[..12];
            var (exit, output) = await KnowledgeSmoke.InstallAsync(instance, zip).ConfigureAwait(false);
            Require(exit == 0, "The isolated bridge CLI could not install the candidate: " + output);
            var root = DataRoot.ForCurrentUser(instance);
            var package = KnowledgePackage.Load(root.SkillsVersionDir(version));
            Require(package.Version == version && package.PackageJsonSha256 == manifestDigest,
                "The installed candidate version or package manifest digest differs.");
            var recipes = CheckPackage(package, database);

            var generation = string.Create(CultureInfo.InvariantCulture, $"{pid}@{started.UtcTicks}");
            await using var bridge = await SmokeBridge.LaunchAsync(instance, ["--test-allow", generation, "--test-jobs"]).ConfigureAwait(false);
            await using var windows = await bridge.OpenShimAsync().ConfigureAwait(false);
            await using var wsl = await SmokeShim.StartAsync(instance, distro).ConfigureAwait(false);
            using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            while ((string?)(await Call(windows, "sw_status", new { detail = "full" }).ConfigureAwait(false))["connection"] != "attached")
                await Task.Delay(200, wait.Token).ConfigureAwait(false);

            foreach (var (shim, kind) in new[] { (windows, "windows"), (wsl, "wsl") })
            {
                var status = await Call(shim, "sw_status", new { detail = "full" }).ConfigureAwait(false);
                Require((string?)status["connection"] == "attached" && (int?)status["solidWorks"]?["pid"] == pid &&
                    DateTimeOffset.Parse((string)status["solidWorks"]!["started"]!, CultureInfo.InvariantCulture) == started &&
                    (string?)status["versions"]?["package"] == version && (bool?)status["versions"]?["packageInstalled"] == true &&
                    (string?)status["caller"]?["kind"] == kind, "Unexpected worker generation, installed package or caller.");
            }
            foreach (var (name, field) in new[] { ("MassPropertiesInfo", "CenterOfMassMetres"), ("BoundingBoxInfo", "Approximate") })
            {
                var help = await Call(windows, "kit_help", new { name }).ConfigureAwait(false);
                Require(((string?)help["text"])?.Contains(field, StringComparison.Ordinal) == true, $"Kit help omitted {name}.{field}.");
            }

            async Task<JsonNode> Fixture(string action) =>
                (await Call(windows, "test_job", new { what = "measurementFixture", args = new { action, pid, started = start, library } })
                    .ConfigureAwait(false))["value"] ?? throw new InvalidOperationException("The fixture job returned no value.");
            var inventory = await Fixture("inventory").ConfigureAwait(false);
            Require((int?)inventory["openDocuments"] == 0, "The dedicated SolidWorks session must have zero open documents.");
            var revision = (string)inventory["revision"]!;
            Require(Version.TryParse(revision, out var parsed) && parsed.Revision == -1 && parsed.Build >= 0 && parsed.Major is >= 20 and <= 99,
                "SolidWorks did not report a three-component revision.");
            var recorded = new Dictionary<string, string>(StringComparer.Ordinal);
            var path = (string)(await Fixture("prepare").ConfigureAwait(false))["path"]!;
            var target = new { part = path };
            try
            {
                var baseline = await Fixture("sample").ConfigureAwait(false);
                Require((int?)baseline["selectionCount"] == 0 && (bool?)baseline["visible"] == true && (bool?)baseline["dirty"] == false,
                    "The fixture must start visible and clean with no selection.");
                var direct = await Call(windows, "sw_query", new { code = "OpenDocuments().Count" }).ConfigureAwait(false);
                Require((int?)direct["value"] == 1, "The ordinary read did not see the fixture.");
                CheckMeasure(await Script(windows, target).ConfigureAwait(false), path);
                Require(JsonNode.DeepEquals(baseline, await Fixture("sample").ConfigureAwait(false)), "The unselected run changed the fixture.");
                var selected = await Fixture("select").ConfigureAwait(false);
                Require((bool?)selected["selectedSmaller"] == true && (int?)selected["selectionCount"] == 1 &&
                    (bool?)selected["dirty"] == false && (bool?)selected["visible"] == true, "The smaller body must be the sole selection.");

                var title = Path.GetFileNameWithoutExtension(path);
                foreach (var recipe in recipes)
                {
                    async Task<JsonNode> RunRecipe(object parameters)
                    {
                        var result = await Call(windows, "sw_run_snippet", new
                        {
                            code = recipe.Code,
                            purpose = "Verify the exact recipe on the disposable two-solid reference part.",
                            targets = new[] { path },
                            effects = "read-only",
                            @params = parameters,
                        }).ConfigureAwait(false);
                        Require((bool?)result["contributable"] == true && result["findings"] is null or JsonArray { Count: 0 },
                            "The verified recipe returned unexpected findings.");
                        return result["value"] ?? throw new InvalidOperationException("Recipe omitted its value.");
                    }

                    var query = title.ToUpperInvariant();
                    switch (recipe.Id)
                    {
                        case "connect-07-find-open-document":
                            var doc = await RunRecipe(new { titleSubstring = query }).ConfigureAwait(false);
                            Require(query != title && (bool?)doc["found"] == true && ((string)doc["title"]!).Contains(title, StringComparison.Ordinal)
                                && (bool?)(await RunRecipe(new { titleSubstring = "absent-title-in-fixture" }).ConfigureAwait(false))["found"] == false,
                                "The case-insensitive title match or missing-title case differs.");
                            recorded.Add(recipe.Id, "An uppercase title substring matched the open part's lowercase title. An absent title substring returned found=false.");
                            break;
                        case "connect-08-find-feature-by-name":
                            var feature = await RunRecipe(new { titleSubstring = query, featureName = "Right Plane" }).ConfigureAwait(false);
                            Require((bool?)feature["found"] == true && (string?)feature["name"] == "Right Plane" && (string?)feature["type"] == "RefPlane"
                                && (bool?)(await RunRecipe(new { titleSubstring = query, featureName = "Right" }).ConfigureAwait(false))["found"] == false,
                                "The exact plane match or missing-feature case differs.");
                            recorded.Add(recipe.Id, "Right Plane matched by exact name and returned RefPlane. The incomplete feature name Right returned found=false.");
                            break;
                        case "reading-09-bounding-box":
                            recorded.Add(recipe.Id, CheckBox(Single(await RunRecipe(new { }).ConfigureAwait(false)), path)
                                + " The smaller body remained selected.");
                            break;
                        case "reading-10-mass-properties-as-an-oracle":
                            recorded.Add(recipe.Id, CheckMass(Single(await RunRecipe(new { }).ConfigureAwait(false)), path)
                                + " The smaller body remained selected.");
                            break;
                    }
                    Require(JsonNode.DeepEquals(selected, await Fixture("sample").ConfigureAwait(false)), "The recipe changed the fixture or its selection.");
                    Console.WriteLine($"PASS exact recipe {recipe.Id} SHA-256 {recipe.Sha256}");
                }

                var measured = CheckMeasure(await Script(windows, target).ConfigureAwait(false), path);
                var wslPath = "/mnt/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');
                CheckMeasure(await Script(wsl, new { part = wslPath }).ConfigureAwait(false), wslPath);
                foreach (var id in new[] { "split-configurations", "upgrade-file-version" })
                    await Refused(windows, id, new { }, "invalid_argument", "No write executor supports packaged script").ConfigureAwait(false);
                Require(JsonNode.DeepEquals(selected, await Fixture("sample").ConfigureAwait(false)), "The installed-script cases changed the selected fixture.");
                recorded.Add(Measure, measured +
                    " Installed execution returned both measurements via Windows and WSL paths and preserved the smaller-body selection.");
            }
            finally
            {
                Require(JsonNode.DeepEquals(inventory, await Fixture("close").ConfigureAwait(false)), "Closing the disposable fixture did not restore the inventory.");
            }

            await Refused(windows, Measure, target, "preflight_failed", "Continuous observation").ConfigureAwait(false);
            Require(JsonNode.DeepEquals(inventory, await Fixture("inventory").ConfigureAwait(false)), "Closed-target refusal changed the SolidWorks inventory.");
            recorded[Measure] += " The closed part returned preflight_failed for continuous observation coverage and released no value.";

            Console.WriteLine($"PASS installed package {version}, ZIP SHA-256 {digest.ToLowerInvariant()}, manifest SHA-256 {package.PackageJsonSha256}, measure-part SHA-256 {package.Scripts.Single(script => script.Id == Measure).Sha256}");
            WriteEvidence(evidence, revision, parsed!.Major, recorded);
            return 0;
        }
#pragma warning disable CA1031 // The command reports any failure and must never write a passing record for it.
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
#pragma warning restore CA1031
    }

    private static Recipe[] CheckPackage(KnowledgePackage package, string database)
    {
        var installedManifest = package.SkillFilePath("manifest.json");
        CheckBytes(installedManifest, Path.Combine(database, "manifest.json"));
        var manifest = JsonNode.Parse(File.ReadAllText(installedManifest))!;
        var recipes = Subjects.Select(id =>
        {
            var row = manifest["entries"]!.AsArray().SingleOrDefault(entry => (string?)entry?["id"] == id);
            var relative = (string?)row?["recipe"]?["path"];
            Require(relative is not null && PackagePath.Problem(relative) is null, $"The installed manifest has no valid recipe for {id}.");
            var bytes = CheckBytes(package.SkillFilePath(relative!), Path.Combine(database, relative!));
            return new Recipe(id, StrictUtf8.GetString(bytes), PackageVerifier.Sha256(bytes));
        }).ToArray();

        var script = package.Scripts.Single(it => it.Id == Measure);
        Require(script.Effects == "read-only" && script.OpenTargets, "The installed measurement script's effect or openTargets flag differs.");
        var prefix = $"scripts/{Measure}";
        var metadata = CheckBytes(Path.Combine(package.Root, prefix, "script.json"), Path.Combine(database, prefix, "script.json"));
        var code = CheckBytes(Path.Combine(package.Root, prefix, "script.csx"), Path.Combine(database, prefix, "script.csx"));
        Require(PackageVerifier.Sha256([.. metadata, .. code]) == script.Sha256, "The installed measurement script digest differs.");
        return recipes;
    }

    private static byte[] CheckBytes(string installed, string source)
    {
        var bytes = File.ReadAllBytes(installed);
        Require(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(source)), $"Installed bytes differ from checkout file {Path.GetFileName(source)}.");
        return bytes;
    }

    private static async Task<JsonObject> Call(SmokeShim shim, string tool, object args)
    {
        var (result, error) = await shim.CallToEndAsync(tool, args, Timeout).ConfigureAwait(false);
        Require(!error && (bool?)result["ok"] == true && (bool?)result["pending"] != true, $"{tool} failed: {result}");
        return result;
    }

    private static async Task<JsonNode> Script(SmokeShim shim, object parameters)
    {
        var result = await Call(shim, "sw_run_script", new { id = Measure, @params = parameters }).ConfigureAwait(false);
        Require(result["findings"] is null || result["findings"] is JsonArray findings && findings.All(row => (string?)row?["kind"] == "scriptSkipped"),
            $"The open-target run returned unexpected findings: {result}");
        return result["value"] ?? throw new InvalidOperationException("The measurement script returned no value.");
    }

    private static async Task Refused(SmokeShim shim, string id, object parameters, string code, string message)
    {
        var (result, _) = await shim.CallToEndAsync("sw_run_script", new { id, @params = parameters }, Timeout).ConfigureAwait(false);
        Require((bool?)result["ok"] == false && result["value"] is null && (string?)result["error"]?["code"] == code &&
            ((string?)result["error"]?["message"])?.Contains(message, StringComparison.Ordinal) == true, $"Unexpected response to {id}: {result}");
    }

    private static JsonNode Single(JsonNode value) => value.AsArray().Single()!;

    private static string CheckMeasure(JsonNode value, string path)
    {
        Require(value is JsonObject { Count: 2 }, "Unexpected measurement output shape.");
        return CheckMass(value["massProperties"]!, path) + " " + CheckBox(value["boundingBox"]!, path);
    }

    private static string CheckBox(JsonNode value, string path)
    {
        CheckCommon(value, path);
        Require((bool?)value["Approximate"] == true, "The bounding box must be marked approximate.");
        var low = CheckPoint(value["MinMetres"]!, [0, 0, 0], .00075);
        var high = CheckPoint(value["MaxMetres"]!, [.06, .02, .01], .00075);
        return $"The Default configuration's approximate whole-part box ran from {low} to {high} m (0.00075 m tolerance per axis).";
    }

    private static string CheckMass(JsonNode value, string path)
    {
        CheckCommon(value, path);
        var mass = Number(value["MassKg"], .0702, .0702 * .001);
        var volume = Number(value["VolumeM3"], .000009, .000009 * .001);
        var center = CheckPoint(value["CenterOfMassMetres"]!, [.023888889, .009444444, .005], .000001);
        return string.Create(CultureInfo.InvariantCulture,
            $"The Default configuration's two solids at 7800 kg/m³ measured {mass:G9} kg, {volume:G9} m³ and center {center} m (0.1% mass and volume, 0.000001 m per center axis).");
    }

    private static void CheckCommon(JsonNode value, string path) =>
        Require((string?)value["Path"] == path && (string?)value["Configuration"] == "Default", "Measurement path or configuration differs.");

    private static string CheckPoint(JsonNode value, double[] expected, double tolerance) =>
        "(" + string.Join(", ", Axes.Select((axis, i) =>
            Number(value[axis], expected[i], tolerance).ToString("G9", CultureInfo.InvariantCulture))) + ")";

    private static double Number(JsonNode? value, double expected, double tolerance)
    {
        Require(value is JsonValue number && number.TryGetValue<double>(out var measured) && Math.Abs(measured - expected) <= tolerance,
            string.Create(CultureInfo.InvariantCulture, $"Measurement {value} differs from {expected} by more than {tolerance}."));
        return value!.GetValue<double>();
    }

    private static void WriteEvidence(string destination, string revision, int major, Dictionary<string, string> observations)
    {
        Require(observations.Count == Subjects.Length + 1, "The run does not have every evidence observation.");
        var date = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var staged = destination + "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staged);
        foreach (var (subject, observed) in observations)
        {
            var id = string.Create(CultureInfo.InvariantCulture, $"{date}-{subject}-cs-{major}");
            var record = new { id, subject, language = "csharp", swRevision = revision, major, date, method = "smoke", result = "pass", scope = "full", observed };
            File.WriteAllText(Path.Combine(staged, id + ".json"),
                JsonSerializer.Serialize(record, RecordOptions).ReplaceLineEndings("\n") + "\n");
        }
        Directory.Move(staged, destination);
    }

    private static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    private sealed record Recipe(string Id, string Code, string Sha256);
}
