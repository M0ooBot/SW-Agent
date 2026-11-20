using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SwAgent.Host.Query;

/// <summary>
/// The shape check and the generated wrapper (SPEC/01 §8.2, DESIGN.md §11.1). The agent's code is
/// parsed on its own, first as one expression, then as a method body; it is refused unless one of
/// the two parses with no errors, so it cannot close <c>Run()</c> and declare types or members of
/// its own. It is then placed in <c>static object Run()</c> of a generated class, and the parsed
/// wrapper is checked again to have exactly that structure.
/// </summary>
/// <remarks>
/// A <c>#line 1 "query"</c> directive precedes the agent's code in the wrapper, so diagnostics and
/// the portable PDB (hence run-time stack frames) count lines in the agent's code.
/// </remarks>
internal sealed class QuerySource
{
    /// <summary>The file name the agent's code is mapped to (with <c>#line</c>).</summary>
    internal const string MappedPath = "query";

    /// <summary>The generated class.</summary>
    internal const string ClassName = "SwAgentQuery";

    /// <summary>The generated method that holds the agent's code.</summary>
    internal const string MethodName = "Run";

    private static readonly string[] Usings =
    [
        "using System;",
        "using System.Linq;",
        "using System.Collections.Generic;",
        "using SwAgent;",
        "using static SwAgent.Kit;",
        "using static SwAgent.Kit.Read;",
    ];

    internal static readonly string Identity = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        Encoding.UTF8.GetBytes(Build("", isExpression: false).Text + Build("", isExpression: true).Text)));

    private readonly int _closeBrace;
    private readonly int _closeParen;
    private readonly CompileContract _contract;

    private QuerySource(string text, bool isExpression, int closeBrace, int closeParen, CompileContract contract = CompileContract.Query)
    {
        Text = text;
        IsExpression = isExpression;
        _closeBrace = closeBrace;
        _closeParen = closeParen;
        _contract = contract;
    }

    /// <summary>The wrapper's full source text.</summary>
    internal string Text { get; }

    /// <summary>Whether the agent's code is one expression (wrapped as <c>return (…);</c>).</summary>
    internal bool IsExpression { get; }

    /// <summary>
    /// Checks the shape of the agent's code and builds the wrapper around it.
    /// </summary>
    /// <param name="code">The agent's code.</param>
    /// <param name="options">The parse options of the query compilation.</param>
    /// <param name="limits">The bracket, interpolation and nesting limits (<see cref="QueryLimits"/>).</param>
    /// <param name="source">The wrapper, when the shape is right.</param>
    /// <param name="error">Why the shape is wrong, otherwise.</param>
    /// <param name="contract">The active query or script contract.</param>
    /// <returns>Whether the shape is right.</returns>
    internal static bool TryCreate(
        string code,
        CSharpParseOptions options,
        QueryLimits limits,
        [NotNullWhen(true)] out QuerySource? source,
        [NotNullWhen(false)] out QueryError? error,
        CompileContract contract = CompileContract.Query)
    {
        source = null;
        if (LexicalLimitExceeded(code, options, limits) is { } reason)
        {
            error = QueryError.Compile(reason);
            return false;
        }
        var lineCount = code.Split('\n').Length;

        // Script code is always a void method body.
        var expression = contract == CompileContract.Query ? SyntaxFactory.ParseExpression(code, options: options) : null;
        if (expression is not null && !HasErrors(expression.GetDiagnostics()))
            return Accept(code, expression, isExpression: true, limits, out source, out error);

        // Statements: parsed on their own as the body of a block. "{\n" adds one line, so line L of
        // the block (0-based) is line L of the code (1-based).
        var statement = SyntaxFactory.ParseStatement("{\n" + code + "\n}", options: options);
        var statementErrors = statement.GetDiagnostics().Where(IsError).ToList();
        if (statementErrors.Count > 0)
        {
            // Code with no ';' and no '{' was most likely meant as one expression: its errors read better.
            var errors = expression is null || code.Contains(';', StringComparison.Ordinal) || code.Contains('{', StringComparison.Ordinal)
                ? statementErrors.Select(d => Problem(d, lineOffset: 0, lineCount))
                : expression.GetDiagnostics().Where(IsError).Select(d => Problem(d, lineOffset: 1, lineCount));
            error = QueryError.Shape(errors, contract);
            return false;
        }

        if (statement is not BlockSyntax block)
        {
            error = QueryError.Shape([new QueryProblem("shape", "the code is not a method body", null, null)]);
            return false;
        }

        // A block cannot declare types, but say so plainly if a parser change ever lets one through.
        if (block.DescendantNodes().Any(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or BaseNamespaceDeclarationSyntax))
        {
            error = QueryError.Shape([new QueryProblem("shape", "a query cannot declare types", null, null)]);
            return false;
        }

        if (block.Statements.Count == 0)
        {
            error = QueryError.Shape([new QueryProblem("shape", "the query has no code", null, null)]);
            return false;
        }

        // A single expression statement ("Read.OpenDocuments();") is one expression with a stray ';'.
        // The ';' is blanked rather than removed, so lines and columns stay where the agent wrote them.
        if (contract == CompileContract.Query && block.Statements is [ExpressionStatementSyntax only])
        {
            var semicolon = only.SemicolonToken.SpanStart - 2; // minus the "{\n" prefix
            return Accept(string.Concat(code.AsSpan(0, semicolon), " ", code.AsSpan(semicolon + 1)), block, isExpression: true, limits, out source, out error);
        }

        return Accept(code, block, isExpression: false, limits, out source, out error, contract);
    }

    /// <summary>Builds the wrapper for code whose shape is right, unless it is nested too deeply.</summary>
    private static bool Accept(string code, SyntaxNode parsed, bool isExpression, QueryLimits limits, out QuerySource? source, out QueryError? error, CompileContract contract = CompileContract.Query)
    {
        source = null;
        if (NestingDepth(parsed, limits.MaxNestingDepth) > limits.MaxNestingDepth)
        {
            error = QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                $"the query is nested more than {limits.MaxNestingDepth:N0} syntax levels deep; simplify it"));
            return false;
        }
        if (LambdaArgumentNesting(parsed) > limits.MaxLambdaNesting)
        {
            error = QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                $"lambdas passed as call arguments are nested more than {limits.MaxLambdaNesting} deep; simplify it (for example, assign an inner lambda to a local of a delegate type such as Func<int, int> first)"));
            return false;
        }
        if (BindingCost(parsed, limits.MaxBindingCost) is var cost && cost > limits.MaxBindingCost)
        {
            error = QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                $"the query's nested lambdas and query expressions are too costly to compile (a weighted count of more than {limits.MaxBindingCost:N0}); simplify it, for example by assigning inner lambdas to locals of a delegate type, or splitting nested queries into steps"));
            return false;
        }
        if (ConstantStrings.LongestEstimate(parsed, limits.MaxStringConstantLength) > limits.MaxStringConstantLength)
        {
            error = QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                $"a constant string in the query would be longer than {limits.MaxStringConstantLength:N0} characters; build long strings at run time instead"));
            return false;
        }
        if (contract == CompileContract.Script)
        {
            // A trusted script may use the full API, but the declared entry point and nested
            // C# functions are synchronous. Keep the template's line mapping authoritative.
            var invalid = parsed.DescendantTokens(descendIntoTrivia: true).FirstOrDefault(token =>
                token.IsKind(SyntaxKind.AsyncKeyword) || token.IsKind(SyntaxKind.AwaitKeyword)
                || token.Parent is LineDirectiveTriviaSyntax or LineSpanDirectiveTriviaSyntax);
            if (invalid.RawKind != 0)
            {
                var position = invalid.GetLocation().GetLineSpan().StartLinePosition;
                error = QueryError.Shape([new QueryProblem("script_body",
                    "Scripts must be synchronous and cannot use #line directives.",
                    position.Line, position.Character + 1)], contract);
                return false;
            }

            var template = ScriptContract.Template.Value;
            source = new QuerySource(template.Prefix + code + template.Suffix, false,
                template.Prefix.Length + code.Length + template.CloseBraceOffset, -1, contract);
        }
        else
        {
            source = Build(code, isExpression);
        }
        error = null;
        return true;
    }

    /// <summary>
    /// Checks the limits that must hold before the parser runs (its cost grows faster than the
    /// code's length with some nestings), on tokens, which the lexer makes in linear time:
    /// bracket depth, and interpolated strings nested in one another (an interpolated string is
    /// one token here, so the depth inside it is found by <see cref="InterpolatedStringScanner"/>).
    /// </summary>
    /// <returns>Why the code exceeds a limit, or null.</returns>
    private static string? LexicalLimitExceeded(string code, CSharpParseOptions options, QueryLimits limits)
    {
        var depth = 0;
        foreach (var token in SyntaxFactory.ParseTokens(code, options: options))
        {
            switch (token.Kind())
            {
                case SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken or SyntaxKind.OpenBraceToken:
                    if (++depth > limits.MaxBracketDepth)
                        return TooDeep();
                    break;
                case SyntaxKind.CloseParenToken or SyntaxKind.CloseBracketToken or SyntaxKind.CloseBraceToken:
                    depth = Math.Max(0, depth - 1);
                    break;
                default:
                    if (!token.Kind().ToString().Contains("Interpolated", StringComparison.Ordinal))
                        break;
                    var text = token.Text;
                    if (NestedInterpolations(text) > limits.MaxNestedInterpolations)
                    {
                        return string.Create(CultureInfo.InvariantCulture,
                            $"an interpolated string holds more than {limits.MaxNestedInterpolations} interpolated strings; simplify it");
                    }
                    if (depth + InterpolatedStringScanner.Depth(text) > limits.MaxBracketDepth)
                        return TooDeep();
                    break;
            }
        }
        return null;

        string TooDeep() => string.Create(CultureInfo.InvariantCulture, $"the query nests brackets more than {limits.MaxBracketDepth} deep; simplify it");
    }

    /// <summary>
    /// How many interpolated strings start inside an interpolated string's text: every <c>$"</c>
    /// or <c>$@"</c> after its own start (conservatively, also any inside a nested literal).
    /// </summary>
    private static int NestedInterpolations(string text)
    {
        var nested = 0;
        for (var i = text.IndexOf('$', StringComparison.Ordinal) + 1; i < text.Length - 1; i++)
        {
            if (text[i] != '$')
                continue;
            if (text[i + 1] == '"' || text[i + 1] == '@' && i + 2 < text.Length && text[i + 2] == '"')
                nested++;
        }
        return nested;
    }

    /// <summary>The deepest nesting of lambdas passed as call arguments (<see cref="IsCallArgument"/>), counted without recursion.</summary>
    private static int LambdaArgumentNesting(SyntaxNode root)
    {
        var deepest = 0;
        var pending = new Stack<(SyntaxNode Node, int Depth)>();
        pending.Push((root, 0));
        while (pending.Count > 0)
        {
            var (node, depth) = pending.Pop();
            if (node is AnonymousFunctionExpressionSyntax && IsCallArgument(node))
                deepest = Math.Max(deepest, ++depth);
            foreach (var child in node.ChildNodes())
                pending.Push((child, depth));
        }
        return deepest;
    }

    /// <summary>
    /// The weighted binding cost of the query's nesting (<see cref="QueryLimits.MaxBindingCost"/>),
    /// counted without recursion up to just past <paramref name="limit"/>: each lambda passed as a
    /// call argument and each query expression counts the product of the factors of those around
    /// it, a lambda adding a factor of 10 and a query expression a factor of 2 for what it holds.
    /// </summary>
    private static long BindingCost(SyntaxNode root, long limit)
    {
        // Every value saturates at just past the limit, which Validate keeps far from overflow.
        var cap = limit + 1;
        long total = 0;
        var pending = new Stack<(SyntaxNode Node, long Factor)>();
        pending.Push((root, 1));
        while (pending.Count > 0)
        {
            var (node, factor) = pending.Pop();
            var inner = factor;
            if (node is AnonymousFunctionExpressionSyntax && IsCallArgument(node))
            {
                total = Math.Min(cap, total + factor);
                inner = Times(factor, 10, cap);
            }
            else if (node is QueryExpressionSyntax)
            {
                total = Math.Min(cap, total + factor);
                inner = Times(factor, 2, cap);
            }
            if (total > limit)
                return total;
            foreach (var child in node.ChildNodes())
                pending.Push((child, inner));
        }
        return total;

        static long Times(long factor, long multiplier, long cap) => factor > cap / multiplier ? cap : Math.Min(cap, factor * multiplier);
    }

    /// <summary>
    /// Whether a lambda is passed as a call argument: it reaches an argument through any
    /// expressions around it (parentheses, casts, <c>?:</c>, switch arms, <c>checked</c>, <c>!</c>, …);
    /// the climb stops, and it is not, at a statement, a variable initializer, or the body of an
    /// enclosing lambda or local function: those bind once.
    /// </summary>
    private static bool IsCallArgument(SyntaxNode node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            switch (parent)
            {
                case ArgumentSyntax:
                    return true;
                case StatementSyntax or EqualsValueClauseSyntax or AnonymousFunctionExpressionSyntax
                    or ArrowExpressionClauseSyntax or MemberDeclarationSyntax:
                    return false;
            }
        }
        return false;
    }

    /// <summary>The depth of a syntax tree, counted without recursion, up to just past <paramref name="limit"/>.</summary>
    private static int NestingDepth(SyntaxNode root, int limit)
    {
        var deepest = 0;
        var pending = new Stack<(SyntaxNode Node, int Depth)>();
        pending.Push((root, 1));
        while (pending.Count > 0)
        {
            var (node, depth) = pending.Pop();
            deepest = Math.Max(deepest, depth);
            if (deepest > limit)
                break;
            foreach (var child in node.ChildNodes())
                pending.Push((child, depth + 1));
        }
        return deepest;
    }

    /// <summary>
    /// Checks that the parsed wrapper has exactly the generated structure: no parse errors, one
    /// class with one method, whose body ends where the generator closed it (and, for an
    /// expression, holds only <c>return (…);</c>). Guards against code that parsed on its own but
    /// changes meaning once placed in the wrapper.
    /// </summary>
    /// <param name="tree">The parsed <see cref="Text"/>.</param>
    /// <param name="body">The body of <c>Run()</c>, when intact.</param>
    /// <returns>Whether the structure is intact.</returns>
    internal bool IsIntact(SyntaxTree tree, [NotNullWhen(true)] out BlockSyntax? body)
    {
        body = null;
        var root = (CompilationUnitSyntax)tree.GetRoot();
        if (HasErrors(root.GetDiagnostics()) || root.Externs.Count != 0 || root.AttributeLists.Count != 0 || root.Usings.Count != (_contract == CompileContract.Script ? 7 : Usings.Length))
            return false;
        if (root.Members is not [ClassDeclarationSyntax { Members: [MethodDeclarationSyntax { Body: { } run } method] } cls])
            return false;
        if (cls.Identifier.ValueText != (_contract == CompileContract.Script ? ScriptContract.ClassName : ClassName) || method.Identifier.ValueText != MethodName || run.CloseBraceToken.SpanStart != _closeBrace)
            return false;
        if (IsExpression && !(run.Statements is [ReturnStatementSyntax { Expression: ParenthesizedExpressionSyntax wrapped }]
                && wrapped.CloseParenToken.SpanStart == _closeParen))
            return false;
        body = run;
        return true;
    }

    /// <summary>Where a diagnostic or a node lies in the agent's code.</summary>
    /// <param name="location">A location in the wrapper.</param>
    /// <param name="contract">The active query or script contract.</param>
    /// <returns>1-based line and column in the agent's code; nulls when the location is outside it.</returns>
    internal static (int? Line, int? Column) Locate(Location location, CompileContract contract = CompileContract.Query)
    {
        if (!location.IsInSource)
            return (null, null);
        var span = location.GetMappedLineSpan();
        return span.HasMappedPath && span.Path == (contract == CompileContract.Script ? ScriptContract.MappedPath : MappedPath)
            ? (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1)
            : (null, null);
    }

    private static QuerySource Build(string code, bool isExpression)
    {
        // '\n' throughout, whatever the agent's line endings, so offsets are predictable.
        var text = new StringBuilder();
        foreach (var line in Usings)
            text.Append(line).Append('\n');
        text.Append('\n')
            .Append("public static class ").Append(ClassName).Append('\n')
            .Append("{\n")
            .Append("    public static object ").Append(MethodName).Append("()\n")
            .Append("    {\n");
        if (isExpression)
            text.Append("        return (\n");
        text.Append("#line 1 \"").Append(MappedPath).Append("\"\n")
            .Append(code).Append('\n')
            .Append("#line default\n");
        var closeParen = -1;
        if (isExpression)
        {
            text.Append("        ");
            closeParen = text.Length;
            text.Append(");\n");
        }
        text.Append("    ");
        var closeBrace = text.Length;
        text.Append("}\n")
            .Append("}\n");
        return new QuerySource(text.ToString(), isExpression, closeBrace, closeParen);
    }

    private static QueryProblem Problem(Diagnostic diagnostic, int lineOffset, int lineCount)
    {
        var position = diagnostic.Location.GetLineSpan().StartLinePosition;
        var line = position.Line + lineOffset;
        var inCode = line >= 1 && line <= lineCount;
        return new QueryProblem(
            diagnostic.Id,
            diagnostic.Id + ": " + diagnostic.GetMessage(CultureInfo.InvariantCulture),
            inCode ? line : null,
            inCode ? position.Character + 1 : null);
    }

    private static bool IsError(Diagnostic diagnostic) => diagnostic.Severity == DiagnosticSeverity.Error;

    private static bool HasErrors(IEnumerable<Diagnostic> diagnostics) => diagnostics.Any(IsError);
}