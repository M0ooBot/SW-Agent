using System.Reflection;
using System.Text.RegularExpressions;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The SW-Macro-Database commit Phase A uses: <c>knowledge.pin</c> at the repository root (one line,
/// 40 hex digits), compiled into the bridge as assembly metadata (SPEC/01 §3, §9). The dev install
/// extracts the package built from it to <c>&lt;data root&gt;\skills\0.0.0+&lt;short sha&gt;\</c>, where
/// the short sha is the first <see cref="ShortShaLength"/> hex digits
/// (<c>tools/build-knowledge-package.ps1</c> uses the same rule).
/// </summary>
internal static partial class KnowledgePin
{
    /// <summary>The assembly metadata key the build writes the pin under.</summary>
    public const string MetadataKey = "SwAgent.KnowledgePin";

    /// <summary>How many hex digits of the commit the package version carries.</summary>
    public const int ShortShaLength = 7;

    [GeneratedRegex(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommitId();

    /// <summary>The pinned commit id.</summary>
    /// <exception cref="InvalidOperationException">The bridge was built without a valid pin.</exception>
    public static string Commit { get; } = ReadCommit(typeof(KnowledgePin).Assembly);

    /// <summary>The version of the package built from the pinned commit, such as <c>0.0.0+ddb14e8</c>.</summary>
    public static string PackageVersion => VersionFor(Commit);

    /// <summary>The package version for a commit: <c>0.0.0+</c> and its first seven hex digits.</summary>
    /// <param name="commit">A 40-hex-digit commit id.</param>
    /// <returns>The version.</returns>
    public static string VersionFor(string commit)
    {
        if (!IsCommitId(commit))
            throw new ArgumentException($"'{commit}' is not a 40-hex-digit commit id.", nameof(commit));
        return "0.0.0+" + commit[..ShortShaLength];
    }

    /// <summary>Whether text is a full lower-case commit id.</summary>
    /// <param name="text">The text.</param>
    /// <returns>True for 40 lower-case hex digits.</returns>
    public static bool IsCommitId(string? text) => text is not null && CommitId().IsMatch(text);

    private static string ReadCommit(Assembly assembly)
    {
        var value = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == MetadataKey)?.Value;
        return IsCommitId(value)
            ? value!
            : throw new InvalidOperationException($"The bridge was built without a valid knowledge pin (assembly metadata {MetadataKey} is '{value}').");
    }
}
