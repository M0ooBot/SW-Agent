using System.Reflection;
using Microsoft.Data.Sqlite;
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
    /// <see cref="TestPaths.FixtureVersion"/>) as an installed package of the data root, in
    /// <c>skills\&lt;its version&gt;\</c>.
    /// </summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="builder">The package; null for the standard one.</param>
    /// <returns>The package folder.</returns>
    public static string Install(DataRoot dataRoot, TestPackageBuilder? builder = null)
    {
        builder ??= TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        return builder.WriteFolder(dataRoot.SkillsVersionDir(builder.Version));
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
        if (Directory.Exists(Path))
            Directory.Delete(Path, recursive: true);
    }
}
