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
    /// Why the save time SolidWorks recorded for a loaded part does not match its saved file, or null when it does or when SolidWorks
    /// exposes no save time it can read. A load made writable after another version of the file was saved (spike 5 D4) fails this.
    /// SolidWorks stamps the save time in local time to the second just before it writes the file, so the file's last write must fall
    /// in a short window after it.
    /// </summary>
    /// <param name="model">The loaded part.</param>
    /// <param name="path">Its saved file.</param>
    /// <returns>The mismatch, in words, or null.</returns>
    internal static string? SaveTimeMismatch(ModelDoc2 model, string path)
    {
        var recorded = model.SummaryInfo[(int)swSummInfoField_e.swSumInfoSaveDate];
        if (!DateTime.TryParse(recorded, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var saved))
            return null;
        return SaveTimeMismatch(saved, File.GetLastWriteTime(path));
    }

    /// <summary>The comparison behind <see cref="SaveTimeMismatch(ModelDoc2, string)"/>.</summary>
    /// <param name="saved">The save time SolidWorks recorded, local.</param>
    /// <param name="written">The file's last write, local.</param>
    /// <returns>The mismatch, in words, or null.</returns>
    internal static string? SaveTimeMismatch(DateTime saved, DateTime written) =>
        written >= saved - Rounding && written <= saved + SaveWindow ? null :
        string.Create(CultureInfo.InvariantCulture,
            $"the save time SolidWorks recorded for it ({saved:yyyy-MM-dd HH:mm:ss}) does not match its saved file ({written:yyyy-MM-dd HH:mm:ss})");
}
