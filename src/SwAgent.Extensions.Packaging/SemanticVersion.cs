using System.Text.RegularExpressions;

namespace SwAgent.Extensions.Packaging;

/// <summary>
/// A SemVer 2.0 version (https://semver.org), without a leading <c>v</c>: package versions, release tags after their
/// <c>v</c>, <c>minKit</c> and the Kit version (SPEC/03 §8.2, §13.2). Ordered by SemVer precedence: build metadata is
/// ignored, a pre-release is below its release, pre-release identifiers compare numerically when both are numbers.
/// <see cref="Text"/> keeps the version as written, so two versions of equal precedence (differing only in build
/// metadata) are still told apart where the text matters (folder names, <c>skipped</c>).
/// </summary>
internal sealed partial class SemanticVersion
{
    private readonly string[] _preRelease;

    private SemanticVersion(string text, string major, string minor, string patch, string[] preRelease)
    {
        Text = text;
        Major = major;
        Minor = minor;
        Patch = patch;
        _preRelease = preRelease;
    }

    /// <summary>The version as written.</summary>
    public string Text { get; }

    private string Major { get; }

    private string Minor { get; }

    private string Patch { get; }

    [GeneratedRegex(@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-((?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>Reads a version.</summary>
    /// <param name="text">The text, such as <c>2.1.0</c> or <c>2.1.0-rc.1+abc</c>.</param>
    /// <param name="version">The version, or null.</param>
    /// <returns>Whether the text is a SemVer 2.0 version.</returns>
    public static bool TryParse(string? text, out SemanticVersion? version)
    {
        version = null;
        if (text is null || text.Length > 128)
            return false;
        var match = Pattern().Match(text);
        if (!match.Success)
            return false;
        var preRelease = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : [];
        version = new SemanticVersion(text, match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value, preRelease);
        return true;
    }

    /// <summary>Reads a version that must be one.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The version.</returns>
    /// <exception cref="FormatException">It is not a SemVer 2.0 version.</exception>
    public static SemanticVersion Parse(string text) =>
        TryParse(text, out var version) ? version! : throw new FormatException($"'{text}' is not a SemVer 2.0 version.");

    /// <summary>Whether this version has higher precedence than another.</summary>
    /// <param name="other">The other version.</param>
    /// <returns>True when newer.</returns>
    public bool IsNewerThan(SemanticVersion other) => ComparePrecedence(other) > 0;

    /// <summary>Orders two versions by SemVer precedence.</summary>
    /// <param name="other">The other version.</param>
    /// <returns>Negative when this one is older, zero when of equal precedence, positive when newer.</returns>
    public int ComparePrecedence(SemanticVersion other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var core = CompareNumbers(Major, other.Major);
        if (core == 0)
            core = CompareNumbers(Minor, other.Minor);
        if (core == 0)
            core = CompareNumbers(Patch, other.Patch);
        if (core != 0)
            return core;
        // A pre-release has lower precedence than the release.
        if (_preRelease.Length == 0 || other._preRelease.Length == 0)
            return other._preRelease.Length.CompareTo(_preRelease.Length) switch { > 0 => 1, < 0 => -1, _ => 0 };
        for (var i = 0; i < Math.Min(_preRelease.Length, other._preRelease.Length); i++)
        {
            var (a, b) = (_preRelease[i], other._preRelease[i]);
            var (aNumber, bNumber) = (IsNumber(a), IsNumber(b));
            var order = (aNumber, bNumber) switch
            {
                (true, true) => CompareNumbers(a, b),
                (true, false) => -1, // numeric identifiers have lower precedence
                (false, true) => 1,
                _ => Math.Sign(string.CompareOrdinal(a, b)),
            };
            if (order != 0)
                return order;
        }
        return _preRelease.Length.CompareTo(other._preRelease.Length);
    }

    /// <inheritdoc/>
    public override string ToString() => Text;

    // Digit strings without leading zeros (the pattern refuses them): the longer is the larger, then ordinal.
    private static int CompareNumbers(string a, string b) =>
        a.Length != b.Length ? a.Length.CompareTo(b.Length) : Math.Sign(string.CompareOrdinal(a, b));

    private static bool IsNumber(string identifier) => identifier.All(char.IsAsciiDigit);
}
