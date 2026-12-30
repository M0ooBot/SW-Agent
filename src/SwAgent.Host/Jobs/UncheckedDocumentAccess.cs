using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The members through which a read-only script can read a document SW-Agent did not check (SPEC/11 §6.1 item 8): the active document,
/// which is whatever window the user has in front, and calls that open, create, reload or activate a document or run code that can.
/// A script that names one is never reported as verified. It is a shorter list than <see cref="ComponentDocumentAccess"/>: looking a
/// declared document up by name and walking a document's features are ordinary reads. Like that list it sees what the script names,
/// not what reflection does beyond a literal <c>InvokeMember</c> name. Kit's own opens are checked and are not on it.
/// </summary>
internal static partial class UncheckedDocumentAccess
{
    // Whole names, checked against the SolidWorks interop assembly, so that Kit.Read.OpenDocuments and the like never match.
    // An I prefix is the same member's early-bound twin.
    [GeneratedRegex(@"\AI?(?:" +
        // The active document and switching to one.
        @"ActiveDoc\d*|ActivateDoc\d*|Activate|" +
        // Opening a file, or reloading or replacing an open one.
        @"OpenDoc\d*|OpenDocSilent|OpenModelConfiguration|OpenCompFile|SelectiveOpen|LoadFile\d*|LoadModel|CloseAndReopen\d*|" +
        @"ReloadOrReplace|ReloadWithReferences|FileReload|ComponentReload\d*|" +
        // Creating a document.
        @"NewDocument\d*|NewPart|NewAssembly|NewDrawing\d*|InsertNewPart\d*|InsertNewAssembly|InsertNewVirtualPart|MirrorPart\d*|" +
        // Running a macro or command, which can do any of the above.
        @"RunMacro\d*|RunAttachedMacro|RunCommand\d*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Listed();

    /// <summary>
    /// The listed members a script names: in a member access, a conditional access or a property pattern, or as the literal name
    /// given to <c>InvokeMember</c>, <c>GetProperty</c> or <c>GetMethod</c>, written there or as a string constant the script
    /// declares. Comments, other strings and the script's own variables and functions do not count.
    /// </summary>
    /// <param name="code">The script's code.</param>
    /// <returns>The members, distinct and in source order.</returns>
    internal static string[] Find(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return [];
        var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Latest, kind: SourceCodeKind.Script));
        var root = tree.GetRoot();
        var constants = StringConstants(root);
        var found = new List<string>();
        foreach (var node in root.DescendantNodes())
        {
            var name = node switch
            {
                SimpleNameSyntax member when IsMemberName(member) => member.Identifier.ValueText,
                InvocationExpressionSyntax call => LateBound(call, constants),
                _ => null,
            };
            if (name is not null && Listed().IsMatch(name))
                found.Add(name);
        }
        return [.. found.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Whether a member name is one of the listed ones that opens, reloads or creates a document, or can by running a macro
    /// or command: all of them but those that only name or switch the active document.</summary>
    internal static bool CanOpen(string name) => Listed().IsMatch(name) && !SwitchesOnly().IsMatch(name);

    [GeneratedRegex(@"\AI?(?:ActiveDoc\d*|ActivateDoc\d*|Activate)\z", RegexOptions.CultureInvariant)]
    private static partial Regex SwitchesOnly();

    /// <summary>The refusal, on SolidWorks 2024, of an extension read whose package can open a document.</summary>
    internal static string ExtensionRefusal(IReadOnlyList<string> members) =>
        $"The extension's code names {string.Join(", ", members)}, which can open a file. On SolidWorks 2024 SW-Agent cannot watch a file " +
        "that is opened and closed during a read, so this read cannot be verified. The read did not run. Read the files with SW-Agent's " +
        "own read tools instead (sw_query, sw_feature_tree, sw_references), or attach a newer SolidWorks. Only the extension's author " +
        "can change what its code names.";

    /// <summary>
    /// Whether the worker runs a read observed: as asked, or for <c>auto</c> (the Auto mode's default) when the script names a member
    /// or a target needs observing. A verified request that names one is then refused.
    /// </summary>
    /// <param name="requested">What the bridge asked for.</param>
    /// <param name="code">The script's code.</param>
    /// <param name="targetsNeedIt">Whether the targets alone need an observed read (SPEC/11 §6.1 item 1); asked only when the code does not decide.</param>
    internal static bool Observes(ReadVerification requested, string code, Func<bool> targetsNeedIt) =>
        requested == ReadVerification.Observed || requested == ReadVerification.Auto && (Find(code).Length > 0 || targetsNeedIt());

    /// <summary>The refusal of a verified read that names one of the members: the rule, what was named, why, and what to do instead.</summary>
    /// <param name="members">What <see cref="Find"/> returned; not empty.</param>
    internal static string Refusal(IReadOnlyList<string> members) =>
        $"The script names {string.Join(", ", members)}, so this read cannot be verified: another window could be active when it runs, " +
        "or the file it opens was never checked. The script did not run. Declare the document as a target and use the declared one: " +
        "ctx.Document when exactly one target is declared, otherwise ctx.Sw.GetOpenDocumentByName with that target's path.";

    /// <summary>The finding kind of <see cref="AutoNote"/>.</summary>
    internal const string AutoNoteKind = "observedByRule";

    /// <summary>What the result of a read says when Auto ran it observed because of the members: the rule, the names and the verified way.</summary>
    /// <param name="members">What <see cref="Find"/> returned; not empty.</param>
    internal static string AutoNote(IReadOnlyList<string> members) =>
        $"{SafetyRules.ProofReadUncheckedDocument}: Auto ran this read observed, not verified, because the script names " +
        $"{string.Join(", ", members)}: the document read may be whichever window was active, or a file SW-Agent never checked. For a " +
        "verified read, declare the document as a target and use ctx.Document (one target) or ctx.Sw.GetOpenDocumentByName with its path.";

    /// <summary>What the worker log says of a hit: the rule and the member names, never the code.</summary>
    internal static string LogLine(IReadOnlyList<string> members) =>
        $"{SafetyRules.ProofReadUncheckedDocument}: {string.Join(", ", members)}";

    private static bool IsMemberName(SimpleNameSyntax name) => name.Parent switch
    {
        MemberAccessExpressionSyntax access => access.Name == name,
        MemberBindingExpressionSyntax binding => binding.Name == name,
        // { ActiveDoc: var doc } and { Sw.ActiveDoc: var doc }.
        NameColonSyntax { Parent: SubpatternSyntax } => true,
        ExpressionColonSyntax => true,
        _ => false,
    };

    private static string? LateBound(InvocationExpressionSyntax call, ILookup<string, string> constants)
    {
        var invoked = call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            _ => null,
        };
        if (invoked is not ("InvokeMember" or "GetProperty" or "GetMethod"))
            return null;
        var name = call.ArgumentList.Arguments.FirstOrDefault()?.Expression switch
        {
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
            // Two blocks may declare the same name: any listed value counts.
            IdentifierNameSyntax constant => constants[constant.Identifier.ValueText].Select(Bare).FirstOrDefault(Listed().IsMatch),
            _ => null,
        };
        return name is null ? null : Bare(name);

        // GetMethod can name a property by its accessor.
        static string Bare(string name) => name.StartsWith("get_", StringComparison.Ordinal) ? name[4..] : name;
    }

    // const string locals and fields set to a literal.
    private static ILookup<string, string> StringConstants(SyntaxNode root) => root.DescendantNodes()
        .Select(node => node switch
        {
            LocalDeclarationStatementSyntax { IsConst: true } local => local.Declaration,
            FieldDeclarationSyntax field when field.Modifiers.Any(SyntaxKind.ConstKeyword) => field.Declaration,
            _ => null,
        })
        .OfType<VariableDeclarationSyntax>()
        .SelectMany(declaration => declaration.Variables)
        .Where(variable => variable.Initializer?.Value is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
        .ToLookup(variable => variable.Identifier.ValueText, variable => ((LiteralExpressionSyntax)variable.Initializer!.Value).Token.ValueText,
            StringComparer.Ordinal);
}
