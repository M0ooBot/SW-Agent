using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// What a part holds that the tested STEP export scope excludes (SPEC/11 §6.3 item 1): design tables, equations and external
/// references. The preflight reads it, read-only, in every mode, so a Guarded refusal comes before the approval window and Ask
/// and Auto can record a waiver instead.
/// </summary>
/// <param name="DesignTable">Whether the part has a design table.</param>
/// <param name="Equations">The equation count, or null when SolidWorks did not report one.</param>
/// <param name="ExternalReferences">The number of external file references.</param>
internal sealed record StepExportScope(bool DesignTable, int? Equations, int ExternalReferences)
{
    /// <summary>Whether the part is outside the tested scope for equations or design tables.</summary>
    internal bool OutsideEquationScope => DesignTable || Equations is not 0;

    /// <summary>Reads the scope of a model SolidWorks already holds.</summary>
    /// <param name="model">The part.</param>
    /// <returns>The scope.</returns>
    internal static StepExportScope Read(ModelDoc2 model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var extension = model.Extension;
        var equations = model.GetEquationMgr();
        try { return new(extension.HasDesignTable(), equations?.GetCount(), extension.ListExternalFileReferencesCount()); }
        finally
        {
            ComObjects.Release(equations);
            ComObjects.Release(extension);
        }
    }

    /// <summary>
    /// Refuses, or records the waiver of, <see cref="SafetyRules.ScopeStepEquations"/>: the export of a part with equations or a
    /// design table runs from the part as it rebuilds, and the waiver names the equation count.
    /// </summary>
    /// <param name="target">The target, for the message.</param>
    /// <param name="waivers">The preflight's waivers.</param>
    internal void RequireEquationScope(string target, WaiverCollector waivers)
    {
        if (!OutsideEquationScope)
            return;
        var what = (DesignTable, Equations) switch
        {
            (true, 0) => "a design table",
            (true, null) => "a design table and an unavailable equation count",
            (true, var count) => string.Create(CultureInfo.InvariantCulture, $"a design table and {count} equations"),
            (false, null) => "an unavailable equation count",
            (false, var count) => string.Create(CultureInfo.InvariantCulture, $"{count} equation{(count == 1 ? "" : "s")}"),
        };
        if (!waivers.TryWaive(SafetyRules.ScopeStepEquations, [target],
                $"'{target}' has {what}. The STEP file holds the geometry as the part rebuilds when it is exported."))
            throw SafetyRules.Attach(new IOException(DesignTable
                    ? $"{AgentWritePlan.Export}: Parts with design tables are outside the tested STEP scope. '{target}' has {what}."
                    : $"{AgentWritePlan.Export}: Parts with equations or an unavailable equation count are outside the tested STEP scope. '{target}' has {what}."),
                SafetyRules.ScopeStepEquations);
    }
}

/// <summary>Reads the STEP scope of a closed part in preflight, without saving or changing anything.</summary>
internal interface IStepScopeProbe
{
    /// <summary>The scope of the saved part whose bytes preflight fingerprinted.</summary>
    /// <param name="path">The closed part.</param>
    /// <param name="state">The fingerprint preflight read.</param>
    /// <param name="cancel">Stops the probe.</param>
    /// <returns>The scope.</returns>
    StepExportScope Read(string path, WriteFileState state, CancellationToken cancel);
}

/// <summary>
/// The worker's closed-part STEP scope probe: a journaled hidden read-only open (<see cref="HiddenDoc{TDoc}"/>). The answer is a
/// function of the file's bytes, so it is kept per fingerprint: the act-time recheck of an unchanged file reuses it instead of
/// opening the part again, and a changed file is opened afresh (and then fails the recheck as scope drift).
/// </summary>
/// <param name="hidden">The worker's hidden-open owner.</param>
internal sealed class HiddenStepScopeProbe(HiddenDoc<ModelDoc2> hidden) : IStepScopeProbe
{
    private const int MaxRemembered = 256;
    private static readonly ConcurrentDictionary<(string Path, WriteFileState State), StepExportScope> Remembered = new();

    /// <inheritdoc/>
    public StepExportScope Read(string path, WriteFileState state, CancellationToken cancel)
    {
        var key = (path.ToUpperInvariant(), state);
        if (Remembered.TryGetValue(key, out var known))
            return known;
        var scope = hidden.With(path, model => model is PartDoc ? StepExportScope.Read(model)
            : throw new IOException($"'{path}' did not open as a part."), cancel);
        if (LivePartWritePreflight.ReadFile(path) != state)
            throw new IOException($"The closed part '{path}' changed while its STEP scope was read.");
        if (Remembered.Count >= MaxRemembered)
            Remembered.Clear();
        Remembered[key] = scope;
        return scope;
    }
}

/// <summary>The solid bodies a STEP file holds, read back from its text (SPEC/11 §6.3 item 4).</summary>
internal static partial class StepBodyCount
{
    /// <summary>Counts the solid body representations (manifold solids, with or without voids) in a STEP file.</summary>
    /// <param name="path">The STEP file.</param>
    /// <returns>The count.</returns>
    internal static int Read(string path)
    {
        using var reader = new StreamReader(ClosedPartSnapshot.OpenForBackup(path));
        return Count(reader.ReadToEnd());
    }

    /// <summary>Counts the solid body representations in STEP text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The count.</returns>
    internal static int Count(string text) => SolidEntity().Count(text);

    /// <summary>The names of the PRODUCT entities in STEP text, decoded (ISO 10303-21 quotes and \X2\ escapes).</summary>
    /// <param name="text">The text.</param>
    /// <returns>The names.</returns>
    internal static string[] ProductNames(string text) =>
        [.. ProductEntity().Matches(text).Select(match => Decode(match.Groups[1].Value))];

    /// <summary>
    /// Checks a written STEP file against the part it was exported from: the solid body count and a PRODUCT named after the part's
    /// file, so a file written from another document does not pass (SPEC/11 §6.3 item 4).
    /// </summary>
    /// <param name="path">The STEP file.</param>
    /// <param name="partPath">The part file the export read (a private snapshot keeps the source's file name).</param>
    /// <param name="bodies">The part's visible solid bodies.</param>
    /// <param name="source">The source to name in a refusal.</param>
    /// <returns>The body count written.</returns>
    internal static int RequireMatch(string path, string partPath, int bodies, string source)
    {
        string text;
        using (var reader = new StreamReader(ClosedPartSnapshot.OpenForBackup(path)))
            text = reader.ReadToEnd();
        var written = Count(text);
        if (written != bodies)
            throw new IOException($"The STEP file holds {written} solid bodies, but '{source}' has {bodies}.");
        var expected = Path.GetFileNameWithoutExtension(partPath);
        var names = ProductNames(text);
        if (!names.Contains(expected, StringComparer.OrdinalIgnoreCase))
            throw new IOException($"The STEP file names {(names.Length == 0 ? "no product" : string.Join(", ", names.Select(name => $"'{name}'")))}, not '{expected}' ('{source}').");
        return written;
    }

    // ISO 10303-21 string: '' is a quote, and \X2\hhhh...\X0\ is UTF-16 in hex.
    private static string Decode(string value)
    {
        var text = value.Replace("''", "'", StringComparison.Ordinal);
        return Utf16Escape().Replace(text, match =>
        {
            var hex = match.Groups[1].Value;
            var chars = new char[hex.Length / 4];
            for (var index = 0; index < chars.Length; index++)
                chars[index] = (char)Convert.ToInt32(hex.Substring(index * 4, 4), 16);
            return new string(chars);
        });
    }

    /// <summary>The visible solid bodies of a part, which its STEP export writes.</summary>
    /// <param name="model">The part.</param>
    /// <returns>The count.</returns>
    internal static int Solids(ModelDoc2 model)
    {
        if (model is not PartDoc part)
            throw new IOException("Only a part has a STEP body count.");
        var bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, true));
        foreach (var body in bodies)
            ComObjects.Release(body);
        return bodies.Length;
    }

    [GeneratedRegex(@"=\s*(MANIFOLD_SOLID_BREP|BREP_WITH_VOIDS)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex SolidEntity();

    [GeneratedRegex(@"=\s*PRODUCT\s*\(\s*'((?:[^']|'')*)'", RegexOptions.CultureInvariant)]
    private static partial Regex ProductEntity();

    [GeneratedRegex(@"\\X2\\((?:[0-9A-Fa-f]{4})+)\\X0\\", RegexOptions.CultureInvariant)]
    private static partial Regex Utf16Escape();
}
