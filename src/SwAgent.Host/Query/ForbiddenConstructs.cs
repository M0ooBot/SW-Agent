using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SwAgent.Host.Query;

/// <summary>
/// The constructs a query is refused for before the allowlist walk (SPEC/01 §8.2): <c>extern</c>,
/// any attribute (so no <c>[DllImport]</c> local function), <c>unsafe</c>, <c>fixed</c>,
/// <c>stackalloc</c>, function pointers, <c>__arglist</c>, <c>__makeref</c>, <c>__reftype</c>,
/// <c>__refvalue</c>, <c>dynamic</c>, <c>typeof</c>, <c>nameof</c> on anything but the query's
/// own locals, and <c>System.Linq.Expressions</c>. Also refused, as DESIGN.md §11.1 excludes tasks
/// and threads: <c>async</c>, <c>await</c> and <c>lock</c>; and naming
/// <see cref="CompilerOnlyType"/>, which only the compiler may use (for <c>$"…"</c>). Each is
/// reported by that name.
/// </summary>
/// <remarks>Iterative walks only, so deeply nested code cannot overflow the worker's stack here.</remarks>
internal static class ForbiddenConstructs
{
    /// <summary>The namespace whose types make a lambda an expression tree.</summary>
    internal const string ExpressionsNamespace = "System.Linq.Expressions";

    private const string CompilerOnlyNamespace = "System.Runtime.CompilerServices";
    private const string CompilerOnlyName = "DefaultInterpolatedStringHandler";

    /// <summary>
    /// The handler the compiler builds a <c>$"…"</c> string with. A copyable ref struct over an
    /// <c>ArrayPool</c> buffer: a copy returns the same buffer to the pool twice and corrupts every
    /// later formatted string in the worker. A query may never name it, so no variable, parameter
    /// or copy of one can exist; the compiler's own use of it is let through by the walker.
    /// </summary>
    internal const string CompilerOnlyType = CompilerOnlyNamespace + "." + CompilerOnlyName;

    /// <summary>Finds the constructs the syntax alone shows.</summary>
    /// <param name="body">The body of the wrapper's <c>Run()</c>.</param>
    /// <param name="problems">Where each one found is added.</param>
    internal static void FindSyntactic(BlockSyntax body, ProblemList problems)
    {
        foreach (var item in body.DescendantNodesAndTokens())
        {
            var name = item.Kind() switch
            {
                SyntaxKind.ExternKeyword => "extern",
                SyntaxKind.AttributeList => "attribute",
                SyntaxKind.UnsafeKeyword => "unsafe",
                SyntaxKind.FixedKeyword => "fixed",
                SyntaxKind.StackAllocKeyword => "stackalloc",
                SyntaxKind.FunctionPointerType => "function pointer",
                SyntaxKind.ArgListKeyword => "__arglist",
                SyntaxKind.MakeRefKeyword => "__makeref",
                SyntaxKind.RefTypeKeyword => "__reftype",
                SyntaxKind.RefValueKeyword => "__refvalue",
                SyntaxKind.TypeOfExpression => "typeof",
                SyntaxKind.AsyncKeyword => "async",
                SyntaxKind.AwaitExpression => "await",
                SyntaxKind.LockStatement => "lock",
                _ => null,
            };
            if (name is not null)
                problems.AddConstruct(name, item.GetLocation()!);
        }
    }

    /// <summary>
    /// Finds the constructs that need binding to see: <c>dynamic</c> (a type, not a name),
    /// <c>nameof</c> on a symbol that is not the query's own local, and any use of
    /// <c>System.Linq.Expressions</c>, including a lambda converted to an expression tree.
    /// Works on code with compile errors too, so these are reported first.
    /// </summary>
    /// <param name="body">The body of the wrapper's <c>Run()</c>.</param>
    /// <param name="model">The semantic model of the wrapper.</param>
    /// <param name="problems">Where each one found is added.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    internal static void FindSemantic(BlockSyntax body, SemanticModel model, ProblemList problems, CancellationToken cancellationToken)
    {
        foreach (var node in body.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (node)
            {
                case IdentifierNameSyntax { Identifier.ValueText: "dynamic" } dynamicName when IsDynamic(dynamicName, model, cancellationToken):
                    problems.AddConstruct("dynamic", node.GetLocation());
                    break;
                case SimpleNameSyntax name when Bound(model.GetSymbolInfo(name, cancellationToken)) is { } symbol && InExpressionsNamespace(symbol):
                    problems.AddConstruct(ExpressionsNamespace, node.GetLocation());
                    break;
                case SimpleNameSyntax name when IsCompilerOnly(model.GetSymbolInfo(name, cancellationToken).Symbol):
                    // Also catches "var" when it stands for the type.
                    problems.AddConstruct(CompilerOnlyType, node.GetLocation(), CompilerOnlyType + " is used only by the compiler, for $\"…\" strings; a query may not name it");
                    break;
                case AnonymousFunctionExpressionSyntax function
                    when InExpressionsNamespace(model.GetTypeInfo(function, cancellationToken).ConvertedType):
                    problems.AddConstruct(ExpressionsNamespace, node.GetLocation(), "a lambda converted to an expression tree (System.Linq.Expressions) is not allowed in a query");
                    break;
                case InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } invocation
                    when model.GetOperation(invocation, cancellationToken) is INameOfOperation nameOf:
                    CheckNameOf(nameOf, model, problems, cancellationToken);
                    break;
            }
        }
    }

    /// <summary>Whether a symbol or type belongs to <c>System.Linq.Expressions</c> (or a namespace in it).</summary>
    /// <param name="symbol">A namespace, type or member; null is not.</param>
    /// <returns>Whether it does.</returns>
    internal static bool InExpressionsNamespace(ISymbol? symbol)
    {
        var ns = symbol as INamespaceSymbol ?? symbol?.ContainingNamespace;
        for (; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
        {
            if (ns.ToDisplayString() == ExpressionsNamespace)
                return true;
        }
        return symbol is INamedTypeSymbol { IsGenericType: true } generic && generic.TypeArguments.Any(InExpressionsNamespace)
            || symbol is IArrayTypeSymbol array && InExpressionsNamespace(array.ElementType);
    }

    /// <summary>Whether a type is <see cref="CompilerOnlyType"/>.</summary>
    /// <param name="symbol">A symbol; null is not.</param>
    /// <returns>Whether it is.</returns>
    internal static bool IsCompilerOnly(ISymbol? symbol) =>
        // A display string can expand an arbitrarily large inferred type during the syntax walk.
        symbol is INamedTypeSymbol { Name: CompilerOnlyName, Arity: 0, ContainingType: null } type
        && type.ContainingNamespace.ToDisplayString() == CompilerOnlyNamespace;

    private static bool IsDynamic(IdentifierNameSyntax name, SemanticModel model, CancellationToken cancellationToken) =>
        (model.GetSymbolInfo(name, cancellationToken).Symbol as ITypeSymbol ?? model.GetTypeInfo(name, cancellationToken).Type)
            is { TypeKind: TypeKind.Dynamic };

    private static void CheckNameOf(INameOfOperation nameOf, SemanticModel model, ProblemList problems, CancellationToken cancellationToken)
    {
        var symbol = Bound(model.GetSymbolInfo(nameOf.Argument.Syntax, cancellationToken));
        if (symbol is null or ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or IMethodSymbol { MethodKind: MethodKind.LocalFunction })
            return; // the query's own names (an unbound name is a compile error, reported as such)
        problems.AddConstruct(
            "nameof",
            nameOf.Syntax.GetLocation(),
            $"nameof({nameOf.Argument.Syntax}) is not allowed in a query: nameof may name only the query's own locals");
    }

    private static ISymbol? Bound(SymbolInfo info) => info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
}
