using System.Runtime.Versioning;
using System.Security.Principal;

namespace SwAgent.Core.Ipc;

/// <summary>The user the process runs as, which names the agent pipe and the bridge mutex (DESIGN.md §6.2).</summary>
public static class CurrentUser
{
    /// <summary>The SID of the user in the process token, for example <c>S-1-5-21-…</c>.</summary>
    /// <returns>The SID string.</returns>
    /// <exception cref="InvalidOperationException">The token names no user.</exception>
    [SupportedOSPlatform("windows")]
    public static string Sid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("The process token names no user SID.");
    }
}
