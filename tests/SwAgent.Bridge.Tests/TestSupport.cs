using System.Reflection;
using Microsoft.Data.Sqlite;

namespace SwAgent.Bridge.Tests;

/// <summary>Paths the tests read.</summary>
internal static class TestPaths
{
    /// <summary>The fixture package's version (its package.json).</summary>
    public const string FixtureVersion = "0.0.0+fixture";

    /// <summary>The repository root the tests were built from.</summary>
    public static string RepoRoot { get; } = typeof(TestPaths).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "RepoRoot").Value!;

    /// <summary>The hand-made fixture package, as copied next to the test assembly.</summary>
    public static string FixturePackage { get; } = Path.Combine(AppContext.BaseDirectory, "Knowledge", "Fixtures", "package");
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

    /// <summary>Copies a folder tree.</summary>
    /// <param name="source">The folder to copy.</param>
    /// <param name="destination">Where to put the copy (created).</param>
    public static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(System.IO.Path.Combine(destination, System.IO.Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, System.IO.Path.Combine(destination, System.IO.Path.GetRelativePath(source, file)));
    }
}
