using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace SwAgent.Bridge.Tray;

/// <summary>Whether Windows has the tray icon (<see cref="TrayPresence.Find"/>).</summary>
internal enum TrayPlace
{
    /// <summary>The icon's identity could not be read (a WinForms that renamed its fields): nothing is known.</summary>
    Unknown,

    /// <summary>The notification area has no such icon now: its add failed (Explorer busy), or there is no taskbar yet.</summary>
    Absent,

    /// <summary>The notification area has it, on the taskbar or under the ^ of hidden icons.</summary>
    Present,
}

/// <summary>What <see cref="TrayPresence.Find"/> found: where the icon is, and the id the shell knows it by (null when unknown).</summary>
/// <param name="Place">Where it is.</param>
/// <param name="Id">Its id, read once with its window.</param>
internal readonly record struct TrayLookup(TrayPlace Place, uint? Id);

/// <summary>
/// Reads back what Windows did with the tray icon, so the bridge log says whether it is there and where. WinForms'
/// <see cref="NotifyIcon"/> ignores what <c>Shell_NotifyIcon(NIM_ADD)</c> returns, so an add Explorer refused (busy at
/// logon, say) left no trace; <c>Shell_NotifyIconGetRect</c> with the icon's window and id answers whether the
/// notification area has it. Windows 11 puts every new icon under the taskbar's ^ (hidden icons) until the user turns
/// it on in Settings, and records that choice under <c>HKCU\Control Panel\NotifyIconSettings</c> (read only, never written).
/// </summary>
internal static class TrayPresence
{
    // WinForms keeps the icon's identity private: the hidden window that owns it and the uID it gives Shell_NotifyIcon.
    // Read by name; TrayIconTests fails when a WinForms update renames them (the log then says Unknown). Any other failure
    // here is caught by TrayShownCheck: the check is a diagnostic and never takes the tray down. The supported way out,
    // should tray.notShown ever be seen in the field, is an icon of our own (Shell_NotifyIcon with our own window and id,
    // which also gives NIM_ADD's result and a retry); WinForms offers no way to read its icon's identity.
    private static readonly FieldInfo? WindowField = typeof(NotifyIcon).GetField("_window", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? IdField = typeof(NotifyIcon).GetField("_id", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>The window and id the icon is known to the shell by, or null when they cannot be read.</summary>
    /// <param name="icon">The icon.</param>
    /// <returns>Its identity.</returns>
    internal static (nint Window, uint Id)? Identity(NotifyIcon icon)
    {
        ArgumentNullException.ThrowIfNull(icon);
        if (WindowField?.GetValue(icon) is not NativeWindow window || IdField?.GetValue(icon) is not uint id || window.Handle == 0)
            return null;
        return (window.Handle, id);
    }

    /// <summary>Whether the notification area has the icon now.</summary>
    /// <param name="icon">The icon.</param>
    /// <returns>Where it is.</returns>
    internal static TrayLookup Find(NotifyIcon icon)
    {
        if (Identity(icon) is not { } who)
            return new(TrayPlace.Unknown, null);
        return new(BridgeNative.NotifyIconRect(who.Window, who.Id) == 0 ? TrayPlace.Present : TrayPlace.Absent, who.Id);
    }

    /// <summary>
    /// Whether the user turned the icon on for the taskbar (Settings &gt; Personalization &gt; Taskbar &gt; Other system tray
    /// icons): Windows 11's record of this executable's icon, matched by path and id. Null when there is no record (Windows
    /// 10, or Explorer has not written it yet). The record is per executable and id, not per process: a product bridge and
    /// a test instance started from the same executable both have id 1 (WinForms counts ids per process) and share one
    /// record, as they share Windows' setting, so the answer is the one Explorer applies to both.
    /// </summary>
    /// <param name="exePath">The bridge's executable.</param>
    /// <param name="id">The icon's id.</param>
    /// <returns>True when shown on the taskbar, false when under the ^, null when unknown.</returns>
    internal static bool? Promoted(string exePath, uint id)
    {
        ArgumentNullException.ThrowIfNull(exePath);
        try
        {
            using var settings = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (settings is null)
                return null;
            foreach (var name in settings.GetSubKeyNames())
            {
                using var entry = settings.OpenSubKey(name);
                if (entry?.GetValue("ExecutablePath") is not string path || entry.GetValue("UID") is not int uid || unchecked((uint)uid) != id)
                    continue;
                if (string.Equals(ExpandKnownFolder(path), exePath, StringComparison.OrdinalIgnoreCase))
                    return entry.GetValue("IsPromoted") is int promoted && promoted != 0;
            }
            return null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Explorer writes a path under a known folder as <c>{folder id}\rest</c>; this gives the path back.</summary>
    /// <param name="path">The recorded path.</param>
    /// <returns>The file path, or the text as it was when it names no known folder.</returns>
    internal static string ExpandKnownFolder(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var close = path.IndexOf('}', StringComparison.Ordinal);
        if (!path.StartsWith('{') || close < 0 || !Guid.TryParse(path[..(close + 1)], out var folder))
            return path;
        return BridgeNative.KnownFolderPath(folder) is { } root ? root + path[(close + 1)..] : path;
    }
}
