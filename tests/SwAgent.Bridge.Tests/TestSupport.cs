using System.Reflection;
using Microsoft.Data.Sqlite;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core;
using SwAgent.Tests.Shared;

namespace SwAgent.Bridge.Tests;

/// <summary>Paths the tests read.</summary>
internal static class TestPaths
{
    /// <summary>The version of the test package the bridge tests install (the version their <c>KnowledgeService</c> reads).</summary>
    public const string FixtureVersion = "0.0.0+fixture";

    /// <summary>The repository root the tests were built from.</summary>
    public static string RepoRoot { get; } = typeof(TestPaths).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "RepoRoot").Value!;
}

/// <summary>Test packages installed into data roots.</summary>
internal static class TestPackages
{
    /// <summary>
    /// Writes a package (by default <see cref="TestPackageBuilder.Standard"/> at
    /// <see cref="TestPaths.FixtureVersion"/>) as the current installed package of the data root, in
    /// <c>skills\&lt;its version&gt;\</c>, with a current.json naming it.
    /// </summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="builder">The package; null for the standard one.</param>
    /// <returns>The package folder.</returns>
    public static string Install(DataRoot dataRoot, TestPackageBuilder? builder = null)
    {
        builder ??= TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        var folder = builder.WriteFolder(dataRoot.SkillsVersionDir(builder.Version));
        new CurrentState(builder.Version, null, []).Write(dataRoot.CurrentJsonPath);
        return folder;
    }

    /// <summary>A knowledge service switched to the package installed in <c>skills\&lt;version&gt;\</c>.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="version">The installed version.</param>
    /// <returns>The service.</returns>
    public static KnowledgeService Service(DataRoot dataRoot, string version = TestPaths.FixtureVersion)
    {
        var service = new KnowledgeService(dataRoot, drives: null);
        service.Switch(KnowledgePackage.Load(dataRoot.SkillsVersionDir(version)));
        return service;
    }
}

/// <summary>A fresh temporary folder, deleted (with any SQLite pools let go first) on dispose.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "swagent-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        // A process a test started from this folder (an extension front end, a fake worker) is reported exited before Windows lets
        // go of its folder: its killed job's other processes and its working directory are released a moment later. Deleting the
        // folder then fails with "being used by another process", so it is tried again for a few seconds.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 50)
            {
                Thread.Sleep(100);
            }
        }
    }
}
