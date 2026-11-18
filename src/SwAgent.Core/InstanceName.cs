namespace SwAgent.Core;

/// <summary>
/// Test instance names (<c>--instance &lt;name&gt;</c>, Debug builds only; SPEC/01 §2). An instance
/// suffixes the bridge mutex, the agent pipe and the data root, so a test bridge never talks to an
/// installed one. Names are 1–32 characters of lower-case ASCII letters, digits and '-', starting
/// with a letter or digit. Lower case only: the pipe and folder names ignore case but the mutex name
/// does not, so "Smoke" and "smoke" would share a pipe and data root under two mutexes.
/// </summary>
public static class InstanceName
{
    private const int MaxLength = 32;

    /// <summary>Whether a name is a valid instance name.</summary>
    /// <param name="name">The name.</param>
    /// <returns>True when valid.</returns>
    public static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxLength || name[0] == '-')
            return false;
        foreach (var c in name)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
                return false;
        }
        return true;
    }

    /// <summary>The suffix for names derived from an instance: empty for none, else <c>-&lt;name&gt;</c>.</summary>
    /// <param name="instance">The instance name, or null.</param>
    /// <returns>The suffix.</returns>
    /// <exception cref="ArgumentException">The name is not valid.</exception>
    public static string Suffix(string? instance)
    {
        if (instance is null)
            return string.Empty;
        if (!IsValid(instance))
            throw new ArgumentException($"'{instance}' is not a valid instance name (1-32 lower-case letters, digits or '-').", nameof(instance));
        return "-" + instance;
    }
}
