#if DEBUG
using SwAgent.Core;
#endif

namespace SwAgent.Host.Verification;

/// <summary>The readers of SPEC/12 that read the same compared values with fewer calls. Each keeps the reader it can replace.</summary>
[Flags]
internal enum CheaperRead
{
    None = 0,

    /// <summary>One lookup table per assembly read for the source documents of the mate ends.</summary>
    MateTable = 1,

    /// <summary>Lines, arcs and user points of a protected part's sketch from SolidWorks' arrays.</summary>
    SketchArrays = 2,

    /// <summary>The top level of a capture's feature tree from the feature list.</summary>
    FeatureList = 4,

    /// <summary>One tree walk for both halves of a part's checkpoint content.</summary>
    OneWalk = 8,
}

/// <summary>
/// Which cheaper readers are in use: by default those of <see cref="Passed"/>. A Debug test instance names another set, or
/// none, with <see cref="FileName"/> in its data root.
/// </summary>
internal static class CheaperReads
{
    internal const string FileName = "cheaper-reads.txt";

    /// <summary>The readers whose <c>cheapReads</c> comparison passed live on SolidWorks 2024 and 2026 (SPEC/12).</summary>
    internal const CheaperRead Passed = CheaperRead.OneWalk | CheaperRead.SketchArrays | CheaperRead.FeatureList;

#if DEBUG
    private static volatile int _configured = (int)Passed;

    private static CheaperRead Configured => (CheaperRead)_configured;
#else
    // Only a Debug test instance can choose another set.
    private static CheaperRead Configured => Passed;
#endif

    [ThreadStatic] private static CheaperRead? _forced;

    internal static bool Uses(CheaperRead read) => ((_forced ?? Configured) & read) != 0;

    /// <summary>Exactly these readers on this thread until disposed, for a comparison or a test.</summary>
    internal static IDisposable Use(CheaperRead reads) => new Forced(reads);

#if DEBUG
    /// <summary>
    /// Takes the setting of a test instance: the readers to use, exactly, separated by commas or spaces (<c>mate-table</c>,
    /// <c>sketch-arrays</c>, <c>feature-list</c>, <c>one-walk</c>), or <c>none</c>. No file or a normal install is
    /// <see cref="Passed"/>; a file that cannot be read is none, since someone set out to change the default.
    /// </summary>
    internal static void Load(DataRoot data, Action<string, string> log)
    {
        var chosen = Passed;
        var path = Path.Combine(data.Root, FileName);
        try
        {
            if (data.Instance is not null && File.Exists(path))
                chosen = Parse(File.ReadAllText(path), name => log("job.cheaperReads", $"{path}: unknown name '{name}'."));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            chosen = CheaperRead.None;
            log("job.cheaperReads", $"{path} could not be read, so nothing is on: {error.Message}");
        }
        if (_configured != (int)chosen)
            log("job.cheaperReads", $"Cheaper readers in use: {chosen}.");
        _configured = (int)chosen;
    }

    internal static CheaperRead Parse(string text, Action<string> unknown)
    {
        var chosen = CheaperRead.None;
        foreach (var name in text.Split([',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var read = name.ToUpperInvariant() switch
            {
                "MATE-TABLE" => CheaperRead.MateTable,
                "SKETCH-ARRAYS" => CheaperRead.SketchArrays,
                "FEATURE-LIST" => CheaperRead.FeatureList,
                "ONE-WALK" => CheaperRead.OneWalk,
                _ => CheaperRead.None,
            };
            if (read == CheaperRead.None && !name.Equals("none", StringComparison.OrdinalIgnoreCase))
                unknown(name);
            chosen |= read;
        }
        return chosen;
    }
#endif

    private sealed class Forced : IDisposable
    {
        private readonly CheaperRead? _previous = _forced;

        internal Forced(CheaperRead reads) => _forced = reads;

        public void Dispose() => _forced = _previous;
    }
}
