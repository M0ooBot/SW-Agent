using SwAgent.Core.Errors;
using SwAgent.Host.Query;
using Xunit;
using static SwAgent.Host.Tests.Query.Queries;

namespace SwAgent.Host.Tests.Query;

/// <summary>
/// The shape check (SPEC/01 §8.2): the code is statements or one expression, parsed on its own,
/// and cannot close Run() to declare types or members of its own.
/// </summary>
public sealed class QueryShapeTests
{
    [Fact]
    public void One_expression_is_returned()
    {
        Assert.Equal("[2, 4, 6]", Run("Enumerable.Range(1, 3).Select(i => i * 2)"));
    }

    [Fact]
    public void Statements_ending_in_return_run()
    {
        Assert.Equal("6", Run("""
            var total = 0;
            foreach (var i in new[] { 1, 2, 3 })
                total += i;
            return total;
            """));
    }

    [Fact]
    public void A_single_expression_statement_is_one_expression()
    {
        Assert.Equal("3", Run("1 + 2;"));
    }

    [Fact]
    public void An_expression_may_end_in_a_line_comment()
    {
        Assert.Equal("2", Run("1 + 1 // the sum"));
    }

    [Theory]
    [InlineData("return 1; } static class X { static X() { } } class Y { static object Z() {")]
    [InlineData("return 1; } public static object Other() { return 2;")]
    [InlineData("return 1; } } class Evil { static object Run() { return 2;")]
    [InlineData("} } namespace N { class C { void M() {")]
    [InlineData("class Local { } return 1;")]
    [InlineData("struct S { } return 1;")]
    [InlineData("delegate void D(); return 1;")]
    [InlineData("1); } } class X { static object R() { return (1")]
    public void Code_that_closes_Run_or_declares_types_is_refused(string code)
    {
        var error = AssertFails(code, ErrorCode.CompileError);
        Assert.StartsWith("The query must be C# statements", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("// nothing but a comment")]
    public void Empty_code_is_refused(string code)
    {
        var error = AssertFails(code, ErrorCode.CompileError);
        Assert.Contains("no code", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("return 1; /* never closed")]
    [InlineData("return 1;\n#if false")]
    [InlineData("return 1;\n#region open")]
    [InlineData("#r \"System.IO.dll\"\nreturn 1;")]
    [InlineData("#load \"other.csx\"\nreturn 1;")]
    public void Directives_and_comments_cannot_reach_outside_the_code(string code)
    {
        AssertFails(code, ErrorCode.CompileError);
    }

    [Fact]
    public void Parse_errors_name_the_line_and_column_in_the_agents_code()
    {
        var error = AssertFails("var x = 1;\nreturn x +;", ErrorCode.CompileError);
        var problem = Assert.Single(error.Problems.Where(p => p.Line is not null));
        Assert.Equal(2, problem.Line);
        Assert.Equal(11, problem.Column);
    }

    [Fact]
    public void Compile_errors_name_the_line_and_column_in_the_agents_code()
    {
        var error = AssertFails("var x = 1;\nreturn y;", ErrorCode.CompileError);
        var problem = Assert.Single(error.Problems);
        Assert.Equal("CS0103", problem.Name);
        Assert.Equal(2, problem.Line);
        Assert.Equal(8, problem.Column);
        Assert.Contains("line 2, column 8: CS0103", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_errors_in_an_expression_count_lines_from_its_first_line()
    {
        var error = AssertFails("OpenDocuments()\n    .Wher(d => d.Visible)", ErrorCode.CompileError);
        var problem = Assert.Single(error.Problems);
        Assert.Equal("CS1061", problem.Name);
        Assert.Equal(2, problem.Line);
    }

    [Fact]
    public void Statements_without_a_return_get_a_hint()
    {
        var error = AssertFails("var x = 1;\nx++;", ErrorCode.CompileError);
        Assert.Contains(error.Problems, p => p.Name == "CS0161");
        Assert.Contains("a single expression needs neither", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_wrapper_has_the_specified_usings_and_shape()
    {
        Assert.True(QuerySource.TryCreate("Read.OpenDocuments()", QueryCompiler.ParseOptions, QueryLimits.Default, out var source, out _));
        Assert.True(source.IsExpression);
        Assert.Contains("using static SwAgent.Kit;\nusing static SwAgent.Kit.Read;\n", source.Text, StringComparison.Ordinal);
        Assert.Contains("public static object Run()", source.Text, StringComparison.Ordinal);
        Assert.Contains("return (\n#line 1 \"query\"\nRead.OpenDocuments()\n#line default\n", source.Text, StringComparison.Ordinal);
    }
}
