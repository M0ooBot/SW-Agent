using System.Diagnostics;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core;
using SwAgent.Core.Processes;

namespace SwAgent.Smoke;

/// <summary>Phase C's pinned schema-2 knowledge checks through the actual bridge and shim.</summary>
internal static class KnowledgeSmoke
{
    public static string FindPinnedZip(string? path)
    {
        var pin = KnowledgePin.Compiled;
        path ??= Environment.GetEnvironmentVariable("SWAGENT_KNOWLEDGE_ZIP");
        if (string.IsNullOrWhiteSpace(path))
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "artifacts", "knowledge", pin.AssetName);
                if (File.Exists(candidate))
                {
                    path = candidate;
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"The pinned asset {pin.AssetName} is missing. Pass --knowledge-zip with the fixture ZIP from artifacts\\knowledge.");
        if (PackageVerifier.Sha256File(path) != pin.Sha256)
            throw new IOException($"{path} does not match the SHA-256 pinned for {pin.Tag}.");
        return Path.GetFullPath(path);
    }

    public static async Task RunAsync(int swPid, string pinZip, Checks checks)
    {
        var instance = "smoke-c-" + Guid.NewGuid().ToString("N")[..8];
        var pin = KnowledgePin.Compiled;
        var installed = await InstallAsync(instance, pinZip).ConfigureAwait(false);
        checks.Check("the checked pin installs through the Debug bridge CLI", installed.ExitCode == 0, installed.Output);
        if (installed.ExitCode != 0)
            return;

        await using var bridge = await SmokeBridge.StartAsync(swPid, instance).ConfigureAwait(false);
        await bridge.WaitUntilReadyAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        await using var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
        var (status, statusError) = await shim.CallAsync("sw_status", new { detail = "full" }).ConfigureAwait(false);
        checks.Check("sw_status reports the attached worker and pinned knowledge",
            !statusError && (string?)status["connection"] == "attached" && (string?)status["versions"]?["package"] == pin.Version.Text,
            (string?)status["summary"] ?? status.ToJsonString());

        var root = DataRoot.ForCurrentUser(instance);
        var package = KnowledgePackage.Load(root.SkillsVersionDir(pin.Version.Text));
        var fixture = JsonNode.Parse(File.ReadAllText(package.SkillFilePath("search-tests.json")))!;
        var questions = fixture["questions"]!.AsArray();
        checks.Check("pinned knowledge contains the search acceptance questions", questions.Count > 0, $"{questions.Count} questions");
        foreach (var question in questions)
        {
            var query = (string)question!["question"]!;
            var expected = (string)question["expect"]!;
            var (matches, error) = await shim.CallAsync("db_search", new { query, k = 5 }).ConfigureAwait(false);
            var ids = matches["rows"]?.AsArray().Select(row => (string?)row![0]).ToArray() ?? [];
            checks.Check("db_search finds " + expected, !error && ids.Contains(expected, StringComparer.Ordinal),
                $"{query}: {(error ? matches.ToJsonString() : string.Join(", ", ids))}");
        }

        if (questions.FirstOrDefault()?["expect"] is { } id)
        {
            var entryId = id.GetValue<string>();
            var (entry, error) = await shim.CallAsync("db_entry", new { id = entryId, section = "full" }).ConfigureAwait(false);
            checks.Check("db_entry returns the schema-2 entry", !error && (string?)entry["id"] == entryId && entry["markdown"] is not null,
                (string?)entry["summary"] ?? entry.ToJsonString());
        }
        await CheckRowsAsync(shim, checks, "api_status", new { member = "IModelDocExtension.SelectByID2" }).ConfigureAwait(false);
        await CheckRowsAsync(shim, checks, "gotchas_for", new { topic = "always" }).ConfigureAwait(false);
        await CheckRowsAsync(shim, checks, "scripts_list", null).ConfigureAwait(false);
    }

    private static async Task CheckRowsAsync(SmokeShim shim, Checks checks, string tool, object? args)
    {
        var (result, error) = await shim.CallAsync(tool, args).ConfigureAwait(false);
        checks.Check(tool + " returns knowledge rows", !error && result["rows"] is JsonArray { Count: > 0 },
            (string?)result["summary"] ?? result.ToJsonString());
    }

    internal static async Task<(int ExitCode, string Output)> InstallAsync(string instance, string zip)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "--install-knowledge-zip", zip, "--instance", instance },
        };
        using var job = new KillOnCloseJob();
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {exe}.");
        try
        {
            job.Assign(process);
        }
        catch
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
        var stderr = process.StandardError.ReadToEndAsync(limit.Token);
        await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        var output = (await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false)).Trim();
        return (process.ExitCode, output);
    }
}
