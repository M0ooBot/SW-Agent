using System.Reflection;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The <c>Kit</c> version this bridge was built with (<c>SwAgentKitVersion</c>, <c>Directory.Build.props</c>), carried as
/// assembly metadata: the worker's <c>Kit</c> is the same build. A package whose <c>minKit</c> is newer is refused
/// (SPEC/03 §13.3 step 4). A Debug bridge may be started with another (<c>--test-kit-version</c>, SPEC/03 §18.2).
/// </summary>
internal static class BuiltKit
{
    /// <summary>The assembly metadata key the build writes the Kit version under.</summary>
    public const string MetadataKey = "SwAgent.KitVersion";

    private static readonly Lazy<SemanticVersion> Built = new(() =>
    {
        var value = typeof(BuiltKit).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == MetadataKey)?.Value;
        return SemanticVersion.TryParse(value, out var version)
            ? version!
            : throw new InvalidOperationException($"The bridge was built without a valid Kit version (assembly metadata {MetadataKey} is '{value}').");
    });

    /// <summary>The Kit version.</summary>
    public static SemanticVersion Version => Built.Value;
}
