using System.IO;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// The bridge's icon, Tray/SwAgent.ico (drawn by tools/make-bridge-icon.ps1 from Tray/SwAgent.svg), embedded for the tray
/// and set as the executable's icon too.
/// </summary>
internal static class TrayIconImage
{
    /// <summary>The embedded resource's name.</summary>
    public const string ResourceName = "SwAgent.Bridge.SwAgent.ico";

    /// <summary>Opens the .ico file as it was built in.</summary>
    /// <returns>The stream; the caller disposes it.</returns>
    public static Stream Open() =>
        typeof(TrayIconImage).Assembly.GetManifestResourceStream(ResourceName)
        ?? throw new InvalidOperationException($"The icon resource {ResourceName} is missing from {typeof(TrayIconImage).Assembly.GetName().Name}.");

    /// <summary>The icon at the size asked for (the frame Windows picks for it).</summary>
    /// <param name="size">The size, the tray's small icon size for the notification area.</param>
    /// <returns>The icon; the caller disposes it.</returns>
    public static Icon Load(Size size)
    {
        using var stream = Open();
        return new Icon(stream, size);
    }
}
