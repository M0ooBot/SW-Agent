using System.Text.RegularExpressions;

namespace SwAgent.Host.Jobs;

/// <summary>Recognizes the supported self-contained AP214 single-BREP subset before calling SolidWorks.</summary>
internal static partial class StepPartInput
{
    private const string Ap214Schema = @"'AUTOMOTIVE_DESIGN(?:\s+\{\s*1\s+0\s+10303\s+214(?:\s+[0-9]+)+\s*\})?'";
    private const long MaxBytes = 64 * 1024 * 1024;
    private static readonly HashSet<string> Allowed = new("""
        ADVANCED_BREP_SHAPE_REPRESENTATION ADVANCED_FACE APPLICATION_CONTEXT APPLICATION_PROTOCOL_DEFINITION
        AXIS2_PLACEMENT_3D CARTESIAN_POINT CIRCLE CLOSED_SHELL COLOUR_RGB CYLINDRICAL_SURFACE DIRECTION
        EDGE_CURVE EDGE_LOOP FACE_BOUND FACE_OUTER_BOUND FILL_AREA_STYLE FILL_AREA_STYLE_COLOUR
        GEOMETRIC_REPRESENTATION_CONTEXT GLOBAL_UNCERTAINTY_ASSIGNED_CONTEXT GLOBAL_UNIT_ASSIGNED_CONTEXT
        LENGTH_MEASURE LENGTH_UNIT LINE MANIFOLD_SOLID_BREP MECHANICAL_DESIGN_GEOMETRIC_PRESENTATION_REPRESENTATION
        NAMED_UNIT ORIENTED_EDGE PLANE PLANE_ANGLE_UNIT PRESENTATION_LAYER_ASSIGNMENT PRESENTATION_STYLE_ASSIGNMENT
        PRODUCT PRODUCT_CONTEXT PRODUCT_DEFINITION PRODUCT_DEFINITION_CONTEXT PRODUCT_DEFINITION_FORMATION
        PRODUCT_DEFINITION_FORMATION_WITH_SPECIFIED_SOURCE PRODUCT_DEFINITION_SHAPE PRODUCT_RELATED_PRODUCT_CATEGORY
        REPRESENTATION_CONTEXT SHAPE_DEFINITION_REPRESENTATION SI_UNIT SOLID_ANGLE_UNIT STYLED_ITEM
        SURFACE_SIDE_STYLE SURFACE_STYLE_FILL_AREA SURFACE_STYLE_USAGE UNCERTAINTY_MEASURE_WITH_UNIT VECTOR VERTEX_POINT
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    internal static void RequireStandalone(string path, CancellationToken cancel)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxBytes)
            throw new IOException($"The STEP input exceeds the {MaxBytes / 1024 / 1024} MiB inspection limit.");
        using var reader = new StreamReader(stream);
        var contents = reader.ReadToEnd();
        cancel.ThrowIfCancellationRequested();
        var normalized = CommentsAndText().Replace(contents, match =>
            SchemaIdentifier().IsMatch(match.Value) ? match.Value : " ");
        var exchange = Exchange().Match(normalized);
        if (!exchange.Success)
            throw new IOException("Guarded import requires a plain AP214 STEP exchange with one DATA section and no external references.");
        var data = exchange.Groups["data"].Value;
        if (data.Any(character => !char.IsAscii(character) || char.IsAsciiLetterLower(character)))
            throw new IOException("Guarded STEP import requires uppercase ASCII entity syntax.");
        if (AssemblyOrExternalReference().IsMatch(data))
            throw new IOException("Guarded STEP import refuses assembly relationships and external references.");
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match word in Identifiers().Matches(data))
        {
            cancel.ThrowIfCancellationRequested();
            if (!Allowed.Contains(word.Value))
                throw new IOException($"Guarded import does not support STEP entity '{word.Value}'. Assemblies and external references are refused.");
            counts[word.Value] = counts.GetValueOrDefault(word.Value) + 1;
        }
        foreach (var required in new[] { "PRODUCT", "PRODUCT_DEFINITION", "MANIFOLD_SOLID_BREP", "CLOSED_SHELL", "ADVANCED_BREP_SHAPE_REPRESENTATION" })
            if (counts.GetValueOrDefault(required) != 1)
                throw new IOException($"Guarded STEP import requires exactly one {required}.");
    }

    [GeneratedRegex("/\\*[\\s\\S]*?\\*/|'(?:[^']|'')*'")]
    private static partial Regex CommentsAndText();

    [GeneratedRegex(@"\A\s*ISO-10303-21\s*;\s*HEADER\s*;\s*FILE_DESCRIPTION\s*\([^;]+;\s*FILE_NAME\s*\([^;]+;\s*FILE_SCHEMA\s*\(\s*\(\s*" + Ap214Schema + @"\s*\)\s*\)\s*;\s*ENDSEC\s*;\s*DATA\s*;(?<data>[^'""/@]*)ENDSEC\s*;\s*END-ISO-10303-21\s*;\s*\z", RegexOptions.None, 5000)]
    private static partial Regex Exchange();

    [GeneratedRegex(@"\A" + Ap214Schema + @"\z")]
    private static partial Regex SchemaIdentifier();

    [GeneratedRegex(@"\b(?:NEXT_ASSEMBLY_USAGE_OCCURRENCE|ASSEMBLY_COMPONENT_USAGE|EXTERNALLY_DEFINED[A-Z_]*|DOCUMENT_FILE)\s*\(")]
    private static partial Regex AssemblyOrExternalReference();

    [GeneratedRegex(@"(?<![A-Z0-9_+\-.])([A-Z][A-Z0-9_]*)(?=\s*\()")]
    private static partial Regex Identifiers();
}
