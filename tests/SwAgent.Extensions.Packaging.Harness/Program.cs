using System.Diagnostics;
using System.Text.Json;
using SwAgent.Extensions.Packaging;

if (args is ["--report", var zipPath, var extractTo])
{
    var report = ExtensionPackage.Verify(zipPath, new VerifyOptions(extractTo));
    var frameworks = ((string?)AppContext.GetData("APP_CONTEXT_DEPS_FILES") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(Path.GetFileName).ToArray();
    Console.WriteLine(JsonSerializer.Serialize(new { Report = report, Frameworks = frameworks }));
    return 0;
}

if (args.Length != 2)
    throw new ArgumentException("Supply the Gear Generator preview ZIP and its committed workbook fixture.");

var workbook = Path.GetFullPath(args[1]);
var windowsWorkbook = OperatingSystem.IsWindows() ? workbook :
    workbook.StartsWith("/mnt/c/", StringComparison.Ordinal)
        ? @"C:\" + workbook[7..].Replace('/', '\\')
        : throw new ArgumentException("Put the WSL workbook under /mnt/c.");
Require(windowsWorkbook.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase) && File.Exists(workbook),
    "Supply a readable workbook fixture on C:.");
var wslWorkbook = "/mnt/c/" + windowsWorkbook[3..].Replace('\\', '/');
var parent = OperatingSystem.IsWindows() ? Path.GetTempPath() : Path.GetDirectoryName(workbook)!;
var tree = Path.Combine(parent, $"gear-package-test-{Guid.NewGuid():N}");

try
{
    var package = ExtensionPackage.Verify(args[0], new VerifyOptions(tree));
    Require(package.Accepted, string.Join(Environment.NewLine, package.Problems.Select(problem => problem.Message)));
    Require(package.Id == "gear-generator" && package.Version == "0.4.0-dev.1" && package.ExtensionApi == 1,
        "The archive is not the Gear Generator 0.4.0 preview.");
    var samples = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["gear_describe"] = """{"module":1.5,"teeth":20,"faceWidthMm":10}""",
        ["gear_solve_pair"] = """{"centreDistanceMm":60,"ratio":3}""",
        ["gear_box_check"] = "{}",
        ["gear_kinematics"] = "{}",
        ["gear_box"] = """{"action":"get"}""",
    };
    Require(samples.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(package.Tools.Select(tool => tool.Name)),
        "The package contains an unexpected catalogue.");
    foreach (var sample in samples)
        Require(ExtensionPackage.PrepareArguments(package, sample.Key, JsonElement.Parse(sample.Value),
            PackagingCaller.Windows).Accepted, $"The known sample for {sample.Key} failed its package schema.");

    var legacyGrant = JsonSerializer.SerializeToElement(new { action = "grant", grant = new string('0', 64) });
    var rejected = ExtensionPackage.PrepareArguments(package, "gear_box", legacyGrant, PackagingCaller.Windows);
    Require(!rejected.Accepted && rejected.Problems.Any(problem => problem.Code == "schema_mismatch"),
        "The verifier accepted the legacy grant.");
    var native = PrepareWorkbook(PackagingCaller.Windows, windowsWorkbook);
    var wsl = PrepareWorkbook(PackagingCaller.Wsl("Ubuntu"), wslWorkbook);
    Require(JsonElement.DeepEquals(native, wsl), "Equivalent Windows and WSL arguments reached different payloads.");

    var meta = new Dictionary<string, object>(StringComparer.Ordinal)
    {
        ["sw-agent/call"] = new
        {
            sessionLabel = "s-000000000001",
            client = "SW-Agent package qualification",
            caller = new { kind = "wsl", distro = "Ubuntu" },
            extension = new { id = package.Id, version = package.Version },
            deadline = DateTimeOffset.UtcNow.AddMinutes(2),
        },
    };
    object Call(JsonElement arguments) => new { name = "gear_box", arguments, _meta = meta };
    var messages = new[]
    {
        Rpc(1, "initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
            clientInfo = new { name = "SW-Agent package qualification", version = "1" } }),
        new { jsonrpc = "2.0", method = "notifications/initialized" },
        Rpc(2, "tools/list"),
        Rpc(3, "tools/call", Call(wsl)),
        Rpc(4, "tools/call", Call(legacyGrant)),
    };
    var replies = await SendAsync(package.FrontEndCommand, package.ExtractedRoot, messages).ConfigureAwait(false);
    var declared = JsonElement.Parse(File.ReadAllText(Path.Combine(package.ExtractedRoot, "tools.json")));
    Require(JsonElement.DeepEquals(declared, replies[2].GetProperty("result")),
        "The actual packaged front end advertised a different tool catalogue.");
    var result = replies[3].GetProperty("result").GetProperty("structuredContent");
    Require(result.GetProperty("ok").GetBoolean() && MatchesWorkbook(result.GetProperty("source").GetProperty("swPath")),
        "The actual packaged front end did not read the normalized workbook.");
    Require(replies[4].GetProperty("error").GetProperty("code").GetInt32() == -32602,
        "The actual packaged front end accepted the legacy grant.");
    Console.WriteLine($"Gear Generator {package.Version}: five schemas, Windows and WSL workbook normalization, " +
        "packaged frontend catalogue and workbook read, and legacy grant refusals passed.");
    return 0;

    JsonElement PrepareWorkbook(PackagingCaller caller, string path)
    {
        var input = JsonSerializer.SerializeToElement(new { action = "fromWorkbook", path });
        var prepared = ExtensionPackage.PrepareArguments(package, "gear_box", input, caller);
        Require(prepared.Accepted && prepared.Arguments is { } payload && MatchesWorkbook(payload.GetProperty("path")),
            $"The verifier rejected or incorrectly translated the workbook path {path}.");
        return prepared.Arguments!.Value;
    }

    bool MatchesWorkbook(JsonElement actual) =>
        string.Equals(windowsWorkbook, actual.GetString(), StringComparison.OrdinalIgnoreCase);
}
finally
{
    if (Directory.Exists(tree))
        Directory.Delete(tree, recursive: true);
}

static object Rpc(int id, string method, object? parameters = null) =>
    new { jsonrpc = "2.0", id, method, @params = parameters };

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static async Task<Dictionary<int, JsonElement>> SendAsync(IReadOnlyList<string> command, string root, object[] messages)
{
    var info = new ProcessStartInfo(command[0])
    {
        WorkingDirectory = root,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    foreach (var argument in command.Skip(1))
        info.ArgumentList.Add(argument);
    using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the packaged frontend.");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
    var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
    try
    {
        foreach (var message in messages)
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), deadline.Token)
                .ConfigureAwait(false);
        process.StandardInput.Close();
        await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        Require(process.ExitCode == 0,
            $"The packaged frontend exited with code {process.ExitCode}. {await stderr.ConfigureAwait(false)}");
        return (await stdout.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonElement.Parse(line)).ToDictionary(reply => reply.GetProperty("id").GetInt32());
    }
    finally
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
    }
}
