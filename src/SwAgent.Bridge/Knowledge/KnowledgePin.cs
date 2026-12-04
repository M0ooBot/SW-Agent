using System.Reflection;
using System.Text.RegularExpressions;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The pinned SW-Macro-Database release (SPEC/03 §13.5): <c>knowledge.pin</c> at the repository root holds one line,
/// <c>&lt;tag&gt; &lt;digest&gt;</c>, such as <c>v2.0.0 sha256:&lt;64 hex&gt;</c>: the release tag and the SHA-256 of its asset
/// <c>sw-macro-database-&lt;version&gt;.zip</c>. Compiled into the bridge as assembly metadata (<see cref="Compiled"/>). The
/// pinned package is the floor: the bridge installs it when it has nothing newer, and never rolls back below it.
/// </summary>
/// <param name="Tag">The release tag, <c>v</c> and the version.</param>
/// <param name="Version">The package version the tag names.</param>
/// <param name="Sha256">The asset's SHA-256, 64 lower-case hex digits.</param>
internal sealed partial record KnowledgePin(string Tag, SemanticVersion Version, string Sha256)
{
    /// <summary>The assembly metadata key the build writes the pin under.</summary>
    public const string MetadataKey = "SwAgent.KnowledgePin";

    /// <summary>The digest prefix GitHub writes, and the pin too.</summary>
    public const string DigestPrefix = "sha256:";

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Hex64();

    /// <summary>The pin this bridge was built with.</summary>
    /// <exception cref="InvalidOperationException">The bridge was built without a valid pin.</exception>
    public static KnowledgePin Compiled => CompiledPin.Value;

    private static readonly Lazy<KnowledgePin> CompiledPin = new(() => Read(typeof(KnowledgePin).Assembly));

    /// <summary>The digest as written in the pin and by GitHub: <c>sha256:</c> and the hex digits.</summary>
    public string Digest => DigestPrefix + Sha256;

    /// <summary>The release asset's file name: <c>sw-macro-database-&lt;version&gt;.zip</c> (SPEC/03 §8.2).</summary>
    public string AssetName => AssetNameFor(Version);

    /// <summary>The asset name of a package version.</summary>
    /// <param name="version">The version.</param>
    /// <returns><c>sw-macro-database-&lt;version&gt;.zip</c>.</returns>
    public static string AssetNameFor(SemanticVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return $"sw-macro-database-{version.Text}.zip";
    }

    /// <summary>Whether text is a SHA-256 written as <c>sha256:</c> and 64 lower-case hex digits, as GitHub writes an asset's digest.</summary>
    /// <param name="digest">The text.</param>
    /// <param name="sha256">The hex digits, or null.</param>
    /// <returns>Whether it is one.</returns>
    public static bool TryParseDigest(string? digest, out string? sha256)
    {
        sha256 = digest is not null && digest.StartsWith(DigestPrefix, StringComparison.Ordinal) && Hex64().IsMatch(digest[DigestPrefix.Length..])
            ? digest[DigestPrefix.Length..]
            : null;
        return sha256 is not null;
    }

    /// <summary>Whether text is a release tag: <c>v</c> and a SemVer version.</summary>
    /// <param name="tag">The text.</param>
    /// <param name="version">The version, or null.</param>
    /// <returns>Whether it is one.</returns>
    public static bool TryParseTag(string? tag, out SemanticVersion? version)
    {
        version = null;
        return tag is { Length: > 1 } && tag[0] == 'v' && SemanticVersion.TryParse(tag[1..], out version);
    }

    /// <summary>Reads a pin line.</summary>
    /// <param name="text">The line, <c>&lt;tag&gt; &lt;digest&gt;</c>, without its line end.</param>
    /// <returns>The pin.</returns>
    /// <exception cref="FormatException">It is not one.</exception>
    public static KnowledgePin Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parts = text.Split(' ');
        if (parts.Length != 2)
            throw new FormatException($"A knowledge pin is '<tag> <digest>', one space between (got '{text}').");
        if (!TryParseTag(parts[0], out var version))
            throw new FormatException($"The pin's tag '{parts[0]}' is not 'v' and a SemVer version.");
        if (!TryParseDigest(parts[1], out var sha256))
            throw new FormatException($"The pin's digest '{parts[1]}' is not 'sha256:' and 64 lower-case hex digits.");
        return new KnowledgePin(parts[0], version!, sha256!);
    }

    /// <inheritdoc/>
    public override string ToString() => Tag + " " + Digest;

    private static KnowledgePin Read(Assembly assembly)
    {
        var value = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == MetadataKey)?.Value;
        try
        {
            return Parse(value ?? "");
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"The bridge was built without a valid knowledge pin (assembly metadata {MetadataKey} is '{value}'): {ex.Message}", ex);
        }
    }
}
