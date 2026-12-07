using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The evidence that a part's saved file is the version SolidWorks has loaded, which the live assembly edit needs before it reloads a
/// part it must restore (issue #64, third review, finding A; SPEC/11 §6.4 item 6; AgentWriteAct.RestoreBlocker).
/// </summary>
internal static class ProtectedPartReload
{
    private const int SharingViolation = unchecked((int)0x80070020);

    // The longest a save may take between SolidWorks stamping the save time and the file's last write, and the clock's rounding.
    private static readonly TimeSpan SaveWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Rounding = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether a part SolidWorks has loaded writable has a saved file that refuses a deny-write open, recorded at preflight (fourth review,
    /// finding 2). A part loaded read-only is never probed: a sharing violation would come from another holder (a colleague's SolidWorks,
    /// a sync tool), not from this SolidWorks, and would prove nothing about the version loaded here.
    /// </summary>
    /// <param name="loadedReadOnly">Whether SolidWorks has the part loaded read-only.</param>
    /// <param name="path">The saved file.</param>
    /// <param name="probe">The probe; <see cref="HoldsAgainstWriters(string)"/> by default.</param>
    /// <returns>Whether the part counts as held.</returns>
    internal static bool HeldAtPlan(bool loadedReadOnly, string path, Func<string, bool>? probe = null) =>
        !loadedReadOnly && (probe ?? HoldsAgainstWriters)(path);

    /// <summary>
    /// Whether a part's saved file refuses a deny-write open, so whoever has it open (SolidWorks, for a part it loaded writable: spike 3)
    /// holds it against other writers. A read-only load, and a file share or drive that does not enforce share modes, open fine. The
    /// probe breaks a handle-caching oplock on the file (a sharing violation does: Win32 test
    /// <c>A_deny_write_probe_breaks_the_observers_oplock</c>), so it runs at preflight, before the act arms its observers.
    /// </summary>
    /// <param name="path">The saved file.</param>
    /// <returns>Whether the open met a sharing violation.</returns>
    internal static bool HoldsAgainstWriters(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.None);
            return false;
        }
        catch (IOException error) when (error.HResult == SharingViolation) { return true; }
#pragma warning disable CA1031 // Any other failure proves nothing, so the part is not held.
        catch (Exception) { return false; }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Why the save time SolidWorks recorded for a loaded part does not show its saved file is the version loaded, or null when it does.
    /// A load made writable after another version of the file was saved (spike 5 D4) fails this. SolidWorks stamps the save time in local
    /// time to the second just before it writes the file, so the file's last write must fall in a short window after it. The save date
    /// (<c>swSumInfoSaveDate</c>, "2026-12-06 9:33:41 PM" live) is read first, then its long form (<c>swSumInfoSaveDate2</c>, "December 6,
    /// 2026 9:33:41 PM" live: also locale text, not a number). A save time neither parses as is a blocker (fourth review, finding 1).
    /// </summary>
    /// <param name="model">The loaded part.</param>
    /// <param name="path">Its saved file.</param>
    /// <returns>Why not, in words, or null.</returns>
    internal static string? SaveTimeMismatch(ModelDoc2 model, string path) =>
        SaveTimeMismatch([model.SummaryInfo[(int)swSummInfoField_e.swSumInfoSaveDate], model.SummaryInfo[(int)swSummInfoField_e.swSumInfoSaveDate2]],
            File.GetLastWriteTime(path), CultureInfo.CurrentCulture);

    /// <summary>The comparison behind <see cref="SaveTimeMismatch(ModelDoc2, string)"/>.</summary>
    /// <param name="recorded">The save time SolidWorks recorded, in the forms it gives, the first that parses used.</param>
    /// <param name="written">The file's last write, local.</param>
    /// <param name="culture">The culture SolidWorks formats dates in (the user's).</param>
    /// <returns>Why not, in words, or null.</returns>
    internal static string? SaveTimeMismatch(IReadOnlyList<string?> recorded, DateTime written, IFormatProvider culture)
    {
        foreach (var text in recorded)
            if (!string.IsNullOrWhiteSpace(text) && DateTime.TryParse(text, culture, DateTimeStyles.AssumeLocal, out var saved))
                return written >= saved - Rounding && written <= saved + SaveWindow ? null :
                    string.Create(CultureInfo.InvariantCulture,
                        $"the save time SolidWorks recorded for it ({saved:yyyy-MM-dd HH:mm:ss}) does not match its saved file ({written:yyyy-MM-dd HH:mm:ss})");
        return $"SolidWorks gave no save time SW-Agent can read for it ({string.Join(", ", recorded.Select(text => $"'{text}'"))})";
    }
}
