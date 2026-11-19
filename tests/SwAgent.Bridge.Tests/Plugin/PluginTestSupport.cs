using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Plugin;
using SwAgent.Core;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Plugin;

/// <summary>A data root in a temporary folder with a plugin generator over the sources published beside the tests' bridge.</summary>
internal sealed class PluginScratch : IDisposable
{
    /// <summary>The bridge version the tests generate with: a 40-hex commit in its build metadata.</summary>
    public const string BridgeVersion = "0.1.0+8de34d4b9c0a1f2e3d4c5b6a7980f1e2d3c4b5a6";

    /// <summary>The WSL data root the tests' <c>generate.json</c> names: a <c>'</c> in it, which the deny hook writes <c>'\''</c>.</summary>
    public const string WslDataRoot = "/mnt/c/Users/O'Brien/AppData/Local/SwAgentData";

    private readonly TempFolder _temp = new();

    public PluginScratch(string? instance = null)
    {
        DataRoot = new DataRoot(Path.Combine(_temp.Path, "SwAgentData" + InstanceName.Suffix(instance)), instance);
        Directory.CreateDirectory(DataRoot.Root);
        Log = new Support.MemoryLog();
        Generator = new PluginGenerator(PluginGenerator.ThisBridgeSources, BridgeVersion, Log, TimeSpan.FromMilliseconds(1));
    }

    public DataRoot DataRoot { get; }

    public Support.MemoryLog Log { get; }

    public PluginGenerator Generator { get; set; }

    public string Temp => _temp.Path;

    public string Side(string side) => Path.Combine(DataRoot.PluginDir, side);

    /// <summary>Writes <c>plugin\generate.json</c>.</summary>
    public void WriteSides(bool windows = true, string? wslDataRoot = WslDataRoot)
    {
        Directory.CreateDirectory(DataRoot.PluginDir);
        var json = new JsonObject
        {
            ["windows"] = windows,
            ["wsl"] = wslDataRoot is null ? null : new JsonObject { ["dataRoot"] = wslDataRoot },
        };
        File.WriteAllText(PluginSides.PathFor(DataRoot), json.ToJsonString());
    }

    /// <summary>Installs a package (the standard test package by default) into the data root and loads it.</summary>
    public KnowledgePackage Package(TestPackageBuilder? builder = null)
    {
        builder ??= TestPackageBuilder.Standard("2.0.0");
        return KnowledgePackage.Load(builder.WriteFolder(DataRoot.SkillsVersionDir(builder.Version)));
    }

    /// <summary>Generates and asserts that every configured side was generated.</summary>
    public PluginGenerationResult Generate(KnowledgePackage? package)
    {
        var result = Generator.GenerateSides(DataRoot, package);
        Assert.True(result.AllGenerated, string.Join("; ", result.Sides.Select(s => $"{s.Side} {s.Outcome}: {s.Detail}")));
        return result;
    }

    public void Dispose() => _temp.Dispose();
}

/// <summary>
/// The golden outputs under tests/SwAgent.Bridge.Tests/Plugin/golden/ (SPEC/03 §15): SW-Agent's own
/// files of a generated side, byte for byte, with the data root written <c>&lt;DATA_ROOT&gt;</c>. The
/// package's skill folders are not in them (they are checked as copies of the package). With
/// <c>SWAGENT_UPDATE_GOLDEN=1</c> a test rewrites its golden folder instead of comparing.
/// </summary>
internal static class Golden
{
    public static string Root => Path.Combine(TestPaths.RepoRoot, "tests", "SwAgent.Bridge.Tests", "Plugin", "golden");

    /// <summary>Whether a generated file is SW-Agent's own (not copied from the package).</summary>
    public static bool IsOwnFile(string relative) =>
        !PluginGenerator.PackageSkillFolders.Any(folder => relative.StartsWith("sw-agent/" + folder, StringComparison.Ordinal));

    /// <summary>SW-Agent's own files of a generated side, by path with <c>/</c>.</summary>
    public static SortedDictionary<string, byte[]> OwnFiles(string sideDir, DataRoot dataRoot)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(sideDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sideDir, file).Replace('\\', '/');
            if (IsOwnFile(relative))
                files.Add(relative, Normalise(File.ReadAllBytes(file), dataRoot));
        }
        return files;
    }

    /// <summary>Compares a generated side with its golden folder, or rewrites the folder under <c>SWAGENT_UPDATE_GOLDEN=1</c>.</summary>
    public static void Check(string name, string sideDir, DataRoot dataRoot)
    {
        var actual = OwnFiles(sideDir, dataRoot);
        var goldenDir = Path.Combine(Root, name);
        if (Environment.GetEnvironmentVariable("SWAGENT_UPDATE_GOLDEN") == "1")
        {
            if (Directory.Exists(goldenDir))
                Directory.Delete(goldenDir, recursive: true);
            foreach (var (path, bytes) in actual)
            {
                var full = Path.Combine(goldenDir, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, bytes);
            }
            return;
        }
        Assert.True(Directory.Exists(goldenDir), $"No golden output at {goldenDir} (SWAGENT_UPDATE_GOLDEN=1 writes it).");
        var golden = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(goldenDir, "*", SearchOption.AllDirectories))
            golden.Add(Path.GetRelativePath(goldenDir, file).Replace('\\', '/'), File.ReadAllBytes(file));
        Assert.Equal(golden.Keys, actual.Keys);
        foreach (var (path, bytes) in golden)
            Assert.True(bytes.AsSpan().SequenceEqual(actual[path]), $"{name}/{path} differs from its golden file:\n{Encoding.UTF8.GetString(actual[path])}");
    }

    /// <summary>The data root as JSON writes it (backslashes doubled) becomes <c>&lt;DATA_ROOT&gt;</c>.</summary>
    private static byte[] Normalise(byte[] bytes, DataRoot dataRoot)
    {
        var text = Encoding.UTF8.GetString(bytes);
        var escaped = dataRoot.Root.Replace("\\", "\\\\", StringComparison.Ordinal);
        return text.Contains(escaped, StringComparison.Ordinal)
            ? Encoding.UTF8.GetBytes(text.Replace(escaped, "<DATA_ROOT>", StringComparison.Ordinal))
            : bytes;
    }
}

/// <summary>Claude Code's CLI, when it is installed on this machine.</summary>
internal static class ClaudeCli
{
    private static readonly string[] Names = ["claude.exe", "claude.cmd"];

    /// <summary>
    /// <c>claude</c> on PATH, else <c>%USERPROFILE%\.local\bin\claude.exe</c> (where its installer puts it,
    /// as tools/dev-install.ps1 looks); null when neither exists.
    /// </summary>
    public static string? Find()
    {
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(dir => Names.Select(name => Path.Combine(dir, name)))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Runs <c>claude plugin validate &lt;path&gt;</c> with a scratch configuration folder.</summary>
    public static (int ExitCode, string Output) Validate(string claude, string path, string configDir)
    {
        var start = new ProcessStartInfo(claude)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("plugin");
        start.ArgumentList.Add("validate");
        start.ArgumentList.Add(path);
        // A scratch configuration: the test never reads or writes the user's Claude Code settings.
        start.Environment["CLAUDE_CONFIG_DIR"] = configDir;
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"claude plugin validate {path} did not finish in 2 minutes.");
        }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }
}
