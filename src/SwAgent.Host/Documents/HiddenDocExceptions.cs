namespace SwAgent.Host.Documents;

internal sealed class UserBusyException(string evidence)
    : InvalidOperationException($"SolidWorks is busy: {evidence}. Finish or close it, then retry.");

/// <summary>
/// A document with the same file name as the one to open hidden is open. SolidWorks holds one
/// document per file name (GOTCHAS §99): opening would hand back, and closing could close, that
/// other document, so nothing is opened. Reported as <c>invalid_argument</c>.
/// </summary>
internal sealed class DocumentNameConflictException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="path">The document to open.</param>
    /// <param name="open">The open document of that name (its path, or its title when never saved).</param>
    /// <param name="workersOwn">Whether the open one is a document the worker itself could not close earlier.</param>
    public DocumentNameConflictException(string path, string open, bool workersOwn)
        : base($"'{path}' cannot be read now: SolidWorks has '{open}' open, and it holds only one document per file name. " +
               (workersOwn
                   ? "That one was opened hidden by an earlier read and would not close; restart SolidWorks to clear it."
                   : "Read that one, or ask the user to close it."))
    {
        Path = path;
        Open = open;
    }

    /// <summary>The document to open.</summary>
    public string Path { get; }

    /// <summary>The open document of that name.</summary>
    public string Open { get; }
}

/// <summary>
/// The read itself succeeded, but documents it opened hidden would not close: SolidWorks is left
/// with them open, invisible. They are recorded as the worker's own and closed by a later read or
/// a replay if they can be. The read fails, since results carry no warnings (DESIGN.md §10.1).
/// Documents a visible document holds are not among them: they are that document's (the user's).
/// </summary>
internal sealed class HiddenDocumentsLeftOpenException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="path">The document that was read.</param>
    /// <param name="leftOpen">The documents left open.</param>
    public HiddenDocumentsLeftOpenException(string path, IReadOnlyList<string> leftOpen)
        : base($"Reading '{path}' left {leftOpen.Count} document(s) it opened hidden that are still open (would not close): " +
               $"{string.Join(", ", leftOpen.Select(System.IO.Path.GetFileName))}. " +
               "The worker tries again before its next hidden open; restarting SolidWorks clears them.")
    {
        LeftOpen = leftOpen;
    }

    /// <summary>The documents left open.</summary>
    public IReadOnlyList<string> LeftOpen { get; }
}

/// <summary>
/// SolidWorks' <c>DocumentVisible</c> default for some document types could not be set back after a
/// hidden open: until it is, documents the user opens of that type come up without a window. The
/// journal and the worker keep the old values; the worker sets them back before its next hidden
/// open. The read fails saying so, whatever else happened.
/// </summary>
internal sealed class VisibilityNotRestoredException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="path">The document that was being read.</param>
    /// <param name="cause">Why the restore failed.</param>
    /// <param name="alsoFailed">What else failed in the same read, if anything.</param>
    public VisibilityNotRestoredException(string path, Exception cause, Exception? alsoFailed)
        : base($"Reading '{path}': SolidWorks' setting that gives newly opened documents a window could not be set back " +
               $"({cause.GetType().Name} 0x{cause.HResult:X8}: {cause.Message}); documents opened in SolidWorks may come up without a window until it is. " +
               "The worker sets it back before its next hidden read and when it next attaches; restarting SolidWorks clears it." +
               (alsoFailed is null ? string.Empty : $" The read had also failed: {alsoFailed.GetType().Name}: {alsoFailed.Message}"),
               cause)
    {
    }
}
