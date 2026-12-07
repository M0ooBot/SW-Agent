using System.Collections.Frozen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The calls through which a live assembly edit's snippet can reach a component's own document or edit a part from the assembly
/// (issue #64 and its reviews, SPEC/11 §6.4 item 6). Like the other script contract checks it sees what the snippet names, not what
/// reflection does; the restore after the act stays the backstop.
/// <list type="bullet">
/// <item><see cref="Find"/>, the narrow scan: calls that hand back another document (a component's model, the open-document list, a
/// document by name, activating or opening one). In Guarded a hit makes the act reload every clean loaded part after the snippet.</item>
/// <item><see cref="FindBroad"/>, the broad scan: those, plus every other way the review found to reach or change a part from the
/// assembly (walking the open documents, the active document, a model window's document, a dimension or feature named through a
/// component, a feature definition modified in a component's context). A hit makes the act copy every loaded part with unsaved
/// changes before the snippet, in every mode.</item>
/// </list>
/// </summary>
internal static class ComponentDocumentAccess
{
    /// <summary>The members that hand back another document (the narrow scan).</summary>
    internal static readonly FrozenSet<string> Members = new[]
    {
        "GetModelDoc", "GetModelDoc2", "IGetModelDoc", "GetDocuments", "IGetDocuments", "GetFirstDocument", "IGetFirstDocument2",
        "GetOpenDocumentByName", "GetOpenDocument", "EnumDocuments2",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The members that also reach or change another document (the broad scan adds them).</summary>
    internal static readonly FrozenSet<string> BroadMembers = new[]
    {
        "GetNext", "ActiveDoc", "IActiveDoc", "IActiveDoc2", "ModelDoc", "IModelDoc", "FeatureByName", "IFeatureByName",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The prefixes of member families that hand back another document: <c>ActivateDoc</c>, <c>ActivateDoc3</c>…, <c>OpenDoc6</c>….</summary>
    internal static readonly string[] Prefixes = ["ActivateDoc", "OpenDoc"];

    /// <summary>The narrow scan: the members a snippet names that hand back another document, distinct and in source order.</summary>
    /// <param name="code">The snippet's code.</param>
    /// <returns>The members.</returns>
    internal static string[] Find(string? code) => Scan(code, broad: false);

    /// <summary>
    /// The broad scan: <see cref="Find"/>'s members, the <see cref="BroadMembers"/>, a <c>Parameter</c> or <c>IParameter</c> call whose
    /// name is not a literal or names a component (two or more <c>@</c>), and a <c>ModifyDefinition</c> call with a component argument
    /// (a third argument that is not the literal <c>null</c>).
    /// </summary>
    /// <param name="code">The snippet's code.</param>
    /// <returns>The members, distinct and in source order.</returns>
    internal static string[] FindBroad(string? code) => Scan(code, broad: true);

    private static string[] Scan(string? code, bool broad)
    {
        if (string.IsNullOrWhiteSpace(code))
            return [];
        var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Script));
        var found = new List<string>();
        foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
        {
            var text = name.Identifier.ValueText;
            if (Members.Contains(text) || Prefixes.Any(prefix => text.StartsWith(prefix, StringComparison.Ordinal)) ||
                broad && (BroadMembers.Contains(text) || ReachesThroughArguments(name, text)))
                found.Add(text);
        }
        return [.. found.Distinct(StringComparer.Ordinal)];
    }

    // Parameter("D1@Boss-Extrude1@block-1.Part") names a component's dimension from the assembly; ModifyDefinition(def, assembly,
    // component) edits a feature in a component's context.
    private static bool ReachesThroughArguments(SimpleNameSyntax name, string text)
    {
        if (text is not ("Parameter" or "IParameter" or "ModifyDefinition") ||
            name.Parent is not (MemberAccessExpressionSyntax or InvocationExpressionSyntax) ||
            name.FirstAncestorOrSelf<InvocationExpressionSyntax>() is not { } call || !ReferenceEquals(Callee(call), name))
            return false;
        var arguments = call.ArgumentList.Arguments;
        if (text == "ModifyDefinition")
            return arguments.Count >= 3 && !arguments[2].Expression.IsKind(SyntaxKind.NullLiteralExpression);
        return arguments.Count == 0 || arguments[0].Expression is not LiteralExpressionSyntax literal ||
            literal.Token.ValueText.Count(character => character == '@') >= 2;
    }

    private static SimpleNameSyntax? Callee(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Name,
        SimpleNameSyntax simple => simple,
        _ => null,
    };
}
