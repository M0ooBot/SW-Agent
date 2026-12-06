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

    /// <summary>
    /// Checks a written STEP file against the part it was exported from (SPEC/11 §6.3 item 4): the solid body count, and the
    /// extents of the bodies' vertices, which must match the part's own within 0.01 mm. A file written from another document does
    /// not pass. (SolidWorks names the STEP PRODUCT after the output file, so the name proves nothing.) Bodies without vertices,
    /// such as a sphere, are checked by count only.
    /// </summary>
    /// <param name="path">The STEP file.</param>
    /// <param name="model">The part, after the export.</param>
    /// <param name="source">The source to name in a refusal.</param>
    /// <returns>The body count written.</returns>
    internal static int RequireMatch(string path, ModelDoc2 model, string source)
    {
        string text;
        using (var reader = new StreamReader(ClosedPartSnapshot.OpenForBackup(path)))
            text = reader.ReadToEnd();
        var bodies = Solids(model);
        var written = Count(text);
        if (written != bodies)
            throw new IOException($"The STEP file holds {written} solid bodies, but '{source}' has {bodies}.");
        if (VertexExtents(model) is { } expected && StepVertexExtents(text) is { } actual &&
            expected.Zip(actual).Any(pair => Math.Abs(pair.First - pair.Second) > 0.01))
            throw new IOException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"The STEP file's bodies span {Format(actual)} mm, but '{source}' spans {Format(expected)} mm."));
        return written;

        static string Format(double[] extents) => string.Join(" x ", extents.Select(value => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>The extents (mm, per axis) of the vertices of a part's visible solid bodies, or null when they have none.</summary>
    /// <param name="model">The part.</param>
    /// <returns>The extents.</returns>
    internal static double[]? VertexExtents(ModelDoc2 model)
    {
        if (model is not PartDoc part)
            throw new IOException("Only a part has STEP extents.");
        var points = new List<double[]>();
        var bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, true));
        try
        {
            foreach (var body in bodies.OfType<Body2>())
            {
                var vertices = ComObjects.AsArray(body.GetVertices());
                try
                {
                    foreach (var vertex in vertices.OfType<Vertex>())
                        if (vertex.GetPoint() is double[] { Length: >= 3 } point)
                            points.Add([point[0] * 1000, point[1] * 1000, point[2] * 1000]);
                }
                finally
                {
                    foreach (var vertex in vertices)
                        ComObjects.Release(vertex);
                }
            }
        }
        finally
        {
            foreach (var body in bodies)
                ComObjects.Release(body);
        }
        return Extents(points);
    }

    /// <summary>
    /// The extents (mm, per axis) of the vertex points in STEP text, in the file's length unit converted to millimetres; null when
    /// it has no vertices or its unit is not millimetre, metre or inch.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The extents.</returns>
    internal static double[]? StepVertexExtents(string text)
    {
        double? scale = text.Contains("SI_UNIT(.MILLI.,.METRE.)", StringComparison.Ordinal) ? 1
            : text.Contains("'INCH'", StringComparison.OrdinalIgnoreCase) ? 25.4
            : text.Contains("SI_UNIT($,.METRE.)", StringComparison.Ordinal) ? 1000 : null;
        if (scale is not { } factor)
            return null;
        var points = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (Match match in PointEntity().Matches(text))
        {
            var values = match.Groups[2].Value.Split(',');
            if (values.Length == 3 && values.All(value => double.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out _)))
                points[match.Groups[1].Value] = [.. values.Select(value =>
                    double.Parse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) * factor)];
        }
        return Extents([.. VertexEntity().Matches(text).Select(match => points.GetValueOrDefault(match.Groups[1].Value)).OfType<double[]>()]);
    }

    private static double[]? Extents(List<double[]> points) => points.Count == 0 ? null
        : [.. Enumerable.Range(0, 3).Select(axis => points.Max(point => point[axis]) - points.Min(point => point[axis]))];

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

    [GeneratedRegex(@"#(\d+)\s*=\s*CARTESIAN_POINT\s*\(\s*'[^']*'\s*,\s*\(([^)]*)\)\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex PointEntity();

    [GeneratedRegex(@"=\s*VERTEX_POINT\s*\(\s*'[^']*'\s*,\s*#(\d+)\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex VertexEntity();
}
