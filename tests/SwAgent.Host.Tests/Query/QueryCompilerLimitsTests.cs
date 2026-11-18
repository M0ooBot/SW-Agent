using System.Text;
using Microsoft.CodeAnalysis;
using SwAgent.Core.Errors;
using SwAgent.Host.Query;
using Xunit;
using static SwAgent.Host.Tests.Query.Queries;

namespace SwAgent.Host.Tests.Query;

/// <summary>
/// Review 2026-11-18, finding 4: a query cannot take the worker down, or hold it, while
/// compiling (<see cref="QueryLimits"/>). Roslyn recurses on deeply nested code; a stack overflow
/// would end the test host as it would the worker, so these tests passing means it did not.
/// </summary>
public sealed class QueryCompilerLimitsTests
{
    private static string Nest(string open, string middle, string close, int depth) =>
        new StringBuilder().Insert(0, open, depth).Append(middle).Append(new StringBuilder().Insert(0, close, depth)).ToString();

    private static QueryCompiler CompilerWith(QueryLimits limits) =>
        new(MetadataReference.CreateFromFile(typeof(Kit).Assembly.Location), Compiler.KitVersion, QueryAllowlist.Default, limits);

    [Theory]
    [InlineData("(", "1", ")")]
    [InlineData("-(", "1", ")")]
    [InlineData("new[] { ", "1", " }")]
    [InlineData("(true ? ", "1", " : 0)")]
    [InlineData("((Func<int, int>)(x => ", "1", "))(0)")]
    [InlineData("new { A = ", "1", " }")]
    [InlineData("new List<object> { ", "1", " }")]
    [InlineData("(int[])[", "1", "]")]
    [InlineData("$\"{(", "1", ")}\"")]
    public void Brackets_nested_beyond_the_limit_are_refused_before_parsing(string open, string middle, string close)
    {
        // As deep as the length cap allows: tens of seconds of parsing, or a stack overflow, without the limit.
        var depth = (QueryLimits.Default.MaxCodeLength - middle.Length) / (open.Length + close.Length);
        var error = AssertFails(Nest(open, middle, close, depth), ErrorCode.CompileError);
        Assert.Contains("nests brackets more than 64 deep", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("!", "true", "")]
    [InlineData("x => ", "1", "")]
    [InlineData("- ", "1", "")]
    public void Syntax_nested_beyond_the_limit_is_refused_before_binding(string open, string middle, string close)
    {
        var error = AssertFails(Nest(open, middle, close, 3000), ErrorCode.CompileError);
        Assert.Contains("nested more than 1,000 syntax levels", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Nesting_up_to_the_limits_compiles()
    {
        // 21 casted lambdas: 63 brackets deep, the shape that overflowed Roslyn's binder far deeper.
        Assert.Equal("1", Run(Nest("((Func<int, int>)(x => ", "1", "))(0)", 21)));
        // About 990 syntax levels.
        Assert.Equal("True", Run(Nest("!", "true", "", 980)));
    }

    [Fact]
    public void Interpolated_strings_nested_beyond_the_limit_are_refused()
    {
        // They bind in time exponential in their depth (20 deep: 12 s).
        Assert.Equal("1", Run(Nest("$\"{", "1", "}\"", 4))); // 3 inside the outer one
        var error = AssertFails(Nest("$\"{", "1", "}\"", 5), ErrorCode.CompileError);
        Assert.Contains("holds more than 3 interpolated strings", error.Message, StringComparison.Ordinal);
        AssertFails(Nest("$@\"{", "1", "}\"", 5), ErrorCode.CompileError);
    }

    [Fact]
    public void A_query_longer_than_the_cap_is_a_compile_error()
    {
        var code = "1" + new string(' ', QueryLimits.Default.MaxCodeLength);
        var error = AssertFails(code, ErrorCode.CompileError);
        Assert.Contains("the limit is 65,536", error.Message, StringComparison.Ordinal);
        AssertCompiles("1" + new string(' ', QueryLimits.Default.MaxCodeLength - 1));
    }

    [Fact]
    public void A_compilation_past_its_budget_is_a_compile_error()
    {
        var compiler = CompilerWith(new QueryLimits { CompileBudget = TimeSpan.FromTicks(1) });
        using var result = compiler.Compile("Enumerable.Range(0, 10).Select(i => new { i, s = i.ToString() }).ToList()", TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.Equal(ErrorCode.CompileError, result.Error.Code);
        Assert.Contains("took longer than", result.Error.Message, StringComparison.Ordinal);
        Assert.Equal(0, compiler.RunawayCompilations);
    }

    [Fact]
    public void A_compilation_that_ignores_its_budget_is_abandoned_and_reported()
    {
        // The budget never fires here, standing in for Roslyn not looking at it; the backstop does.
        // Interpolated strings 17 deep take a few seconds to bind.
        var compiler = CompilerWith(new QueryLimits
        {
            MaxNestedInterpolations = 100,
            CompileBudget = TimeSpan.FromHours(1),
            AbandonAfter = TimeSpan.FromMilliseconds(200),
        });
        using (var result = compiler.Compile(Nest("$\"{", "1", "}\"", 17), TestContext.Current.CancellationToken))
        {
            Assert.False(result.Succeeded);
            Assert.Equal(ErrorCode.CompileError, result.Error.Code);
            Assert.Contains("was abandoned", result.Error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(1, compiler.RunawayCompilations);

        // The abandoned thread ends on its own and releases what it compiled.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (compiler.AbandonedStillRunning > 0 && waited.Elapsed < TimeSpan.FromMinutes(2))
            Thread.Sleep(50);
        Assert.Equal(0, compiler.AbandonedStillRunning);
    }

    [Fact]
    public void The_callers_cancellation_is_not_a_compile_error()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Compiler.Compile("1 + 1", cancel.Token));
    }

    [Fact]
    public void Nullable_annotations_never_fail_a_query()
    {
        Assert.Equal("x", Run("string? s = null;\nreturn s ?? \"x\";"));
    }
}
