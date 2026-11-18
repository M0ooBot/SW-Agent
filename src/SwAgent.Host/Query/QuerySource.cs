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

    private readonly int _closeBrace;
    private readonly int _closeParen;

    private QuerySource(string text, bool isExpression, int closeBrace, int closeParen)
    {
        Text = text;
        IsExpression = isExpression;
        _closeBrace = closeBrace;
        _closeParen = closeParen;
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
    /// <param name="source">The wrapper, when the shape is right.</param>
    /// <param name="error">Why the shape is wrong, otherwise.</param>
    /// <returns>Whether the shape is right.</returns>
    internal static bool TryCreate(
        string code,
        CSharpParseOptions options,
        [NotNullWhen(true)] out QuerySource? source,
        [NotNullWhen(false)] out QueryError? error)
    {
        source = null;
        var lineCount = code.Split('\n').Length;

        // One expression: parsed on its own, with the whole text consumed.
        var expression = SyntaxFactory.ParseExpression(code, options: options);
        if (!HasErrors(expression.GetDiagnostics()))
        {
            source = Build(code, isExpression: true);
            error = null;
            return true;
        }

        // Statements: parsed on their own as the body of a block. "{\n" adds one line, so line L of
        // the block (0-based) is line L of the code (1-based).
        var statement = SyntaxFactory.ParseStatement("{\n" + code + "\n}", options: options);
        var statementErrors = statement.GetDiagnostics().Where(IsError).ToList();
        if (statementErrors.Count > 0)
        {
            // Code with no ';' and no '{' was most likely meant as one expression: its errors read better.
            var errors = code.Contains(';', StringComparison.Ordinal) || code.Contains('{', StringComparison.Ordinal)
                ? statementErrors.Select(d => Problem(d, lineOffset: 0, lineCount))
                : expression.GetDiagnostics().Where(IsError).Select(d => Problem(d, lineOffset: 1, lineCount));
            error = QueryError.Shape(errors);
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
        if (block.Statements is [ExpressionStatementSyntax only])
        {
            var semicolon = only.SemicolonToken.SpanStart - 2; // minus the "{\n" prefix
            source = Build(string.Concat(code.AsSpan(0, semicolon), " ", code.AsSpan(semicolon + 1)), isExpression: true);
            error = null;
            return true;
        }

        source = Build(code, isExpression: false);
        error = null;
        return true;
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
        if (HasErrors(root.GetDiagnostics()) || root.Externs.Count != 0 || root.AttributeLists.Count != 0 || root.Usings.Count != Usings.Length)
            return false;
        if (root.Members is not [ClassDeclarationSyntax { Members: [MethodDeclarationSyntax { Body: { } run } method] } cls])
            return false;
        if (cls.Identifier.ValueText != ClassName || method.Identifier.ValueText != MethodName || run.CloseBraceToken.SpanStart != _closeBrace)
            return false;
        if (IsExpression && !(run.Statements is [ReturnStatementSyntax { Expression: ParenthesizedExpressionSyntax wrapped }]
                && wrapped.CloseParenToken.SpanStart == _closeParen))
            return false;
        body = run;
        return true;
    }

    /// <summary>Where a diagnostic or a node lies in the agent's code.</summary>
    /// <param name="location">A location in the wrapper.</param>
    /// <returns>1-based line and column in the agent's code; nulls when the location is outside it.</returns>
    internal static (int? Line, int? Column) Locate(Location location)
    {
        if (!location.IsInSource)
            return (null, null);
        var span = location.GetMappedLineSpan();
        return span.HasMappedPath && span.Path == MappedPath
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
