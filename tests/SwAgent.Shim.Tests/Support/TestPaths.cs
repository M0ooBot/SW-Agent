using System.Reflection;

namespace SwAgent.Shim.Tests.Support;

/// <summary>Where the tests find the repository's shared files.</summary>
internal static class TestPaths
{
    /// <summary>The repository root (from the build, as assembly metadata).</summary>
    public static string RepoRoot { get; } = typeof(TestPaths).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "RepoRoot").Value!;
}
