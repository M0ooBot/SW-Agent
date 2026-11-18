using SolidWorks.Interop.swconst;

namespace SwAgent.Host.Documents;

/// <summary>
/// <c>OpenDoc6</c>'s failure bitmask (<see cref="swFileLoadError_e"/>) in words. A bare number tells
/// the agent nothing, and the most common value, <c>swFutureVersion</c>, has a cause it can act on
/// (ported from SW File Manager's <c>HiddenDoc</c>).
/// </summary>
internal static class LoadErrors
{
    private static readonly (swFileLoadError_e Flag, string Text)[] Reasons =
    [
        (swFileLoadError_e.swFutureVersion, "saved by a newer SolidWorks than the one running"),
        (swFileLoadError_e.swFileNotFoundError, "file not found"),
        (swFileLoadError_e.swInvalidFileTypeError, "not a SolidWorks document"),
        (swFileLoadError_e.swSharingViolationWarn, "in use by another program"),
        (swFileLoadError_e.swFileRequiresRepairError, "the file needs repair"),
        (swFileLoadError_e.swFileCriticalDataRepairError, "the file has critical data damage"),
        (swFileLoadError_e.swFileWithSameTitleAlreadyOpen, "a document with the same file name is already open"),
        (swFileLoadError_e.swApplicationBusy, "SolidWorks was busy"),
        (swFileLoadError_e.swLowResourcesError, "SolidWorks ran low on resources"),
        (swFileLoadError_e.swGenericError, "SolidWorks reported a generic error"),
    ];

    /// <summary>The reasons a load error code names, joined; or the bare code when it names none.</summary>
    /// <param name="code">The error code <c>OpenDoc6</c> returned.</param>
    /// <returns>The description.</returns>
    public static string Describe(int code)
    {
        var reasons = Reasons.Where(r => (code & (int)r.Flag) != 0).Select(r => r.Text).ToList();
        return reasons.Count > 0 ? string.Join("; ", reasons) : $"SolidWorks could not open it (error {code})";
    }
}

/// <summary>SolidWorks could not open a document (<c>OpenDoc6</c> returned nothing).</summary>
internal sealed class DocumentOpenException : IOException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="path">The document.</param>
    /// <param name="loadError">The <c>swFileLoadError_e</c> bitmask.</param>
    /// <param name="reason">The bitmask in words.</param>
    public DocumentOpenException(string path, int loadError, string reason)
        : base($"SolidWorks could not open '{path}': {reason} (load error {loadError}).")
    {
        Path = path;
        LoadError = loadError;
    }

    /// <summary>The document.</summary>
    public string Path { get; }

    /// <summary>The <c>swFileLoadError_e</c> bitmask.</summary>
    public int LoadError { get; }
}
