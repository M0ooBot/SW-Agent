using System.Collections.Frozen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The calls a live edit of a hidden part may not make (SPEC/11 §6.4, issue #12 incident 2). A part an open assembly loads hidden
/// has no window of its own, and SolidWorks' sketch and in-context editors assume one: <c>EditSketch</c> on a hidden reference
/// crashed SolidWorks in <c>slduiu.dll</c>. Such an edit is restricted to Kit.Batch, dimension and feature-definition APIs, so a
/// snippet that names a sketch-edit or in-context-edit member is refused before approval. Like the other script contract checks it
/// sees what the snippet names, not what reflection does.
/// </summary>
internal static class HiddenModelEdits
{
    /// <summary>The members that open a sketch or an in-context editor.</summary>
    internal static readonly FrozenSet<string> Members = new[]
    {
        "EditSketch", "EditSketchOrSingleSketchFeature", "InsertSketch", "InsertSketch2", "Insert3DSketch", "Insert3DSketch2",
        "InsertSketchForEdit", "SketchManager", "ChangeSketchPlane", "EditPart", "EditPart2", "EditAssembly",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The sketch-edit and in-context-edit members a snippet names, distinct and in source order.</summary>
    /// <param name="code">The snippet's code.</param>
    /// <returns>The members.</returns>
    internal static string[] Find(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return [];
        var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Script));
        return [.. tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>()
            .Select(name => name.Identifier.ValueText).Where(Members.Contains).Distinct(StringComparer.Ordinal)];
    }
}
