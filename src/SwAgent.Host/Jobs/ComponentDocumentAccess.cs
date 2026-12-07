using System.Collections.Frozen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The calls through which a live assembly edit's snippet can reach a component's own document (issue #64 and its review, SPEC/11 §6.4
/// item 6): a component's model, the open-document list, a document by name, activating or opening one. When a snippet names one and a
/// part the assembly loads has unsaved changes, the route keeps a live copy of each such part before the snippet runs, because a part
/// with unsaved changes cannot be reloaded to its state before the edit. Like the other script contract checks it sees what the snippet
/// names, not what reflection does; the restore after the act stays the backstop.
/// </summary>
internal static class ComponentDocumentAccess
{
    /// <summary>The members that hand back another document.</summary>
    internal static readonly FrozenSet<string> Members = new[]
    {
        "GetModelDoc", "GetModelDoc2", "IGetModelDoc", "GetDocuments", "IGetDocuments", "GetFirstDocument", "GetOpenDocumentByName",
        "GetOpenDocument",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The prefixes of member families that do the same: <c>ActivateDoc</c>, <c>ActivateDoc2</c>…, <c>OpenDoc6</c>, <c>OpenDoc7</c>….</summary>
    internal static readonly string[] Prefixes = ["ActivateDoc", "OpenDoc"];

    /// <summary>The members a snippet names that can reach a component's document, distinct and in source order.</summary>
    /// <param name="code">The snippet's code.</param>
    /// <returns>The members.</returns>
    internal static string[] Find(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return [];
        var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Script));
        return [.. tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Select(name => name.Identifier.ValueText)
            .Where(name => Members.Contains(name) || Prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)];
    }
}
