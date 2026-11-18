namespace SwAgent.Core.Paths;

/// <summary>How canonical paths compare (DESIGN.md §9: case-insensitive).</summary>
public static class PathIdentity
{
    /// <summary>The comparer for canonical paths: ordinal, ignoring case.</summary>
    public static StringComparer Comparer { get; } = StringComparer.OrdinalIgnoreCase;
}
