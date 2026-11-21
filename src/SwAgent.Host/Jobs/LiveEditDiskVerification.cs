using System.ComponentModel;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Reports exact protected files without assigning an initiator to filesystem evidence.</summary>
internal static class LiveEditDiskVerification
{
    internal sealed class ChangedException(string[] paths)
        : IOException($"The in-memory operation's protected saved file changed: {string.Join(", ", paths)}.");

    internal sealed class CoverageException()
        : IOException("Continuous saved-file observation ended without a verified change.");

    internal static bool IsMissing(Exception error) => error is FileNotFoundException or DirectoryNotFoundException or
        Win32Exception { NativeErrorCode: 2 or 3 };

    internal static void RequireUnchanged(IEnumerable<string> changed, IReadOnlyList<FileObservationFinding> observed,
        Action<JobFinding> report)
    {
        var paths = changed.Concat(observed.Where(item => item.Kind == FileObservationFindingKind.MetadataChanged)
            .Select(item => item.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var path in paths)
            report(new("protectedFileChanged", path, "The saved target changed during an in-memory operation. The initiator is unknown."));
        if (paths.Length != 0)
            throw new ChangedException(paths);
        foreach (var item in observed)
            report(new("coverageLost", item.Path, item.Evidence));
        if (observed.Count != 0)
            throw new CoverageException();
    }
}
