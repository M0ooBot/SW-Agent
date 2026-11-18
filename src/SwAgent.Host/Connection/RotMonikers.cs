using System.Globalization;

namespace SwAgent.Host.Connection;

/// <summary>
/// SolidWorks' per-process Running Object Table moniker, <c>SolidWorks_PID_&lt;pid&gt;</c> (GOTCHAS §1:
/// the same across versions, unlike the ProgID). An item moniker may display with a leading
/// <c>!</c>; both forms are accepted (which one SolidWorks uses is logged at attach).
/// </summary>
internal static class RotMonikers
{
    /// <summary>The moniker name before the process id.</summary>
    public const string Prefix = "SolidWorks_PID_";

    /// <summary>The moniker name for a process id.</summary>
    /// <param name="pid">The process id.</param>
    /// <returns><c>SolidWorks_PID_&lt;pid&gt;</c>.</returns>
    public static string NameOf(int pid) => Prefix + pid.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads the process id from a moniker display name.</summary>
    /// <param name="displayName">The display name, as the ROT gives it.</param>
    /// <param name="pid">The process id, when it is a SolidWorks moniker.</param>
    /// <returns>True for <c>SolidWorks_PID_&lt;digits&gt;</c> (case ignored, optional leading <c>!</c>) with a positive id.</returns>
    public static bool TryParsePid(string? displayName, out int pid)
    {
        pid = 0;
        if (displayName is null)
            return false;
        var name = displayName.AsSpan();
        if (name.StartsWith("!", StringComparison.Ordinal))
            name = name[1..];
        if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var digits = name[Prefix.Length..];
        if (digits.IsEmpty || digits.ContainsAnyExceptInRange('0', '9'))
            return false;
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0;
    }
}
