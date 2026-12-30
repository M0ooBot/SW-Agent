using System.Collections.Frozen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The one short list of what a live assembly edit's snippet may name without any loaded document being able to close or reload
/// (SPEC/11 §6.4 item 6). Only when every name is on it are the copies of changed windowless documents skipped. A name that is not
/// here, a call of anything but a member or a local function, reflection, <c>dynamic</c> and syntax that calls implicitly all
/// mean copy. It is not a list of dangerous calls, and it must stay an allow list: an entry is justified on every type that has
/// a member of that name and that the other entries can reach. Deleting, suppressing, replacing, loading, closing, equations and
/// configurations have no entry, nor does anything that hands out their manager. Values an assembly's existing equations act on
/// are not visible here, so an assembly with equations or a design table is never skipped. The list is safe only together with
/// the checks of the live assembly route: one assembly configuration, no sub-assemblies, and a short list of feature types.
/// </summary>
internal static class ComponentUnloadFreeCalls
{
    private const string Read = "Reads; changes nothing.";
    private const string Rename = "Reads or sets a name; renaming unloads none.";
    private const string Array = "Reads or sets a math object's numbers, which moves nothing until assigned.";
    private const string Script = "The snippet's own input and output.";
    private const string Linq = "Works on a collection the snippet already holds.";
    private const string Pick = "Changes the selection only.";
    private const string Mate = "Creates or defines a mate; a mate constrains components and unloads none.";
    private const string Move = "Places components; moving unloads none.";
    private const string Value = "Sets a dimension or property value; without equations nothing is suppressed by it.";
    private const string Draw = "Rebuilds or redraws; without equations nothing is suppressed by it.";

    /// <summary>The member names a snippet may use, each with why it cannot unload anything.</summary>
    internal static readonly FrozenDictionary<string, string> Members = new (string Name, string Reason)[]
    {
        ("Document", Script), ("Params", Script), ("SetResult", Script), ("GetString", Script), ("GetDouble", Script),
        ("GetInt", Script), ("GetBool", Script), ("GetNumber", Script), ("GetFile", Script), ("GetFolder", Script),
        ("GetComponents", Read), ("GetPathName", Read), ("GetTitle", Read), ("Name", Rename), ("Name2", Rename),
        ("GetSuppression2", Read), ("IsSuppressed", Read), ("IsFixed", Read), ("GetBox", Read), ("GetMates", Read),
        ("GetTypeName2", Read), ("GetNextFeature", Read), ("GetSpecificFeature2", Read), ("Extension", Read),
        ("SelectionManager", Read), ("GetSelectedObjectCount2", Read), ("GetMateEntity", Read), ("MateEntity", Read),
        ("GetErrorCode2", Read), ("ArrayData", Array), ("GetNames", Read), ("Get5", Read), ("Get6", Read),
        ("Cast", Linq), ("OfType", Linq), ("Single", Linq), ("SingleOrDefault", Linq), ("First", Linq), ("FirstOrDefault", Linq),
        ("Where", Linq), ("Select", Linq), ("ToArray", Linq), ("ToList", Linq), ("Count", Linq), ("Any", Linq), ("All", Linq),
        ("OrderBy", Linq), ("Length", Linq), ("Equals", Read), ("ToString", Read), ("Abs", Read), ("PI", Read), ("Sqrt", Read),
        ("Sin", Read), ("Cos", Read), ("OrdinalIgnoreCase", Read),
        ("ClearSelection2", Pick), ("SelectByID2", Pick), ("Select4", Pick), ("Select2", Pick),
        ("CreateMateData", Mate), ("CreateMate", Mate), ("AddMate5", Mate), ("EntitiesToMate", Mate), ("MateAlignment", Mate),
        ("Distance", Mate), ("Angle", Mate), ("FlipDimension", Mate), ("MaximumDistance", Mate), ("MinimumDistance", Mate),
        ("MaximumAngle", Mate), ("MinimumAngle", Mate), ("LockRotation", Mate),
        ("Transform2", Move), ("SetTransformAndSolve2", Move), ("GetMathUtility", Move), ("CreateTransform", Move), ("Sw", Move),
        ("Parameter", Value), ("SystemValue", Value), ("SetSystemValue3", Value), ("CustomPropertyManager", Value),
        ("get_CustomPropertyManager", Value), ("Add3", Value), ("Set2", Value),
        ("EditRebuild3", Draw), ("GraphicsRedraw2", Draw),
    }.ToFrozenDictionary(item => item.Name, item => item.Reason, StringComparer.Ordinal);

    // Types whose construction runs nothing but their own code.
    private static readonly FrozenSet<string> Constructed =
        new[] { "List", "Dictionary", "HashSet", "InvalidOperationException" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Whether every name the snippet uses is one that cannot unload or reload a document.</summary>
    /// <param name="code">The snippet's code.</param>
    /// <returns>False whenever that is not shown.</returns>
    internal static bool Only(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;
        var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Script));
        var root = tree.GetRoot();
        if (tree.GetDiagnostics().Any(item => item.Severity == DiagnosticSeverity.Error) || root.ContainsDirectives)
            return false;
        var nodes = root.DescendantNodes().ToArray();
        var local = nodes.OfType<LocalFunctionStatementSyntax>().Select(item => item.Identifier.ValueText)
            .Concat(nodes.OfType<MethodDeclarationSyntax>().Select(item => item.Identifier.ValueText))
            .ToHashSet(StringComparer.Ordinal);
        // Every name the snippet declares, so that a variable cannot pass for a SolidWorks constants type.
        var declared = root.DescendantTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken) && token.Parent is
                VariableDeclaratorSyntax or SingleVariableDesignationSyntax or ParameterSyntax or ForEachStatementSyntax or
                CatchDeclarationSyntax or LocalFunctionStatementSyntax or MethodDeclarationSyntax or PropertyDeclarationSyntax)
            .Select(token => token.ValueText).ToHashSet(StringComparer.Ordinal);
        return nodes.All(node => node switch
        {
            // A property or positional pattern reads members by name without a member access, and an attribute can bind native code.
            UsingDirectiveSyntax or QueryExpressionSyntax or AwaitExpressionSyntax or ImplicitObjectCreationExpressionSyntax or
                BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or RecursivePatternSyntax or ListPatternSyntax or
                AttributeListSyntax => false,
            IdentifierNameSyntax { Identifier.ValueText: "dynamic" } => false,
            MemberAccessExpressionSyntax member => Members.ContainsKey(member.Name.Identifier.ValueText) || IsConstant(member, declared),
            MemberBindingExpressionSyntax binding => Members.ContainsKey(binding.Name.Identifier.ValueText),
            InvocationExpressionSyntax { Expression: IdentifierNameSyntax called } =>
                local.Contains(called.Identifier.ValueText) || called.Identifier.ValueText == "nameof",
            InvocationExpressionSyntax call => call.Expression is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax,
            ObjectCreationExpressionSyntax created => Constructed.Contains(TypeName(created.Type)),
            _ => true,
        });
    }

    // A member of a SolidWorks constants type, or System.Math: a value that is read, never called or assigned, of a name the
    // snippet does not declare itself.
    private static bool IsConstant(MemberAccessExpressionSyntax member, HashSet<string> declared)
    {
        if (member.Expression is not IdentifierNameSyntax { Identifier.ValueText: var type } || declared.Contains(type) ||
            member.Parent is InvocationExpressionSyntax call && call.Expression == member ||
            member.Parent is AssignmentExpressionSyntax assignment && assignment.Left == member)
            return false;
        return type.StartsWith("sw", StringComparison.Ordinal) && type.EndsWith("_e", StringComparison.Ordinal) ||
            type == "System" && member.Name.Identifier.ValueText == "Math";
    }

    private static string TypeName(TypeSyntax type) => type switch
    {
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        _ => "",
    };
}
