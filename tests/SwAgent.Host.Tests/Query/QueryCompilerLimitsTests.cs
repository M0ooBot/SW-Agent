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
        // Nested interpolated strings meet their own limit first.
        Assert.Matches("nests brackets more than 64 deep|holds more than 3 interpolated strings", error.Message);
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
        Assert.Equal(TimeSpan.FromSeconds(30), compiler.Limits.AbandonAfter);
        using var result = compiler.Compile("Enumerable.Range(0, 10).Select(i => new { i, s = i.ToString() }).ToList()", TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.Equal(ErrorCode.CompileError, result.Error.Code);
        Assert.Contains("took longer than", result.Error.Message, StringComparison.Ordinal);
        Assert.Equal(0, compiler.RunawayCompilations);
    }

    /// <summary>Lambdas passed to Sum, nested: Roslyn binds each once per Sum overload, ignoring cancellation.</summary>
    private static string NestedSums(int depth) =>
        Nest("new[] { 1 }.Sum(x => ", "1", ")", depth);

    [Fact]
    public void Lambdas_nested_in_call_arguments_beyond_the_limit_are_refused_before_binding()
    {
        // Review 2 finding 1a: 5 deep ran past any budget (about 5 times slower per level).
        var started = System.Diagnostics.Stopwatch.StartNew();
        var error = AssertFails(NestedSums(5), ErrorCode.CompileError);
        Assert.Contains("lambdas passed as call arguments are nested more than 4 deep", error.Message, StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2), $"refusing took {started.Elapsed}");
        // Through parentheses and casts too.
        AssertFails(Nest("new[] { 1 }.Sum((Func<int, int>)(x => ", "1", "))", 5), ErrorCode.CompileError);
    }

    [Fact]
    public void Realistic_nested_lambdas_compile_quickly()
    {
        Compiler.Warm();
        var started = System.Diagnostics.Stopwatch.StartNew();
        AssertCompiles("""
            OpenDocuments()
                .Where(d => d.Type == DocType.Assembly)
                .Select(d => new
                {
                    d.Title,
                    Heavy = References(d.Path!).Where(r => FeatureTree(r.Path).Count(f => f.Suppressed) > 10).Select(r => r.Path).ToList(),
                    Total = References(d.Path!).Sum(r => FeatureTree(r.Path).Sum(f => f.Depth)),
                })
            """);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2), $"compiling took {started.Elapsed}");
        AssertCompiles(NestedSums(4)); // the limit itself
    }

    // --- Review 3 finding 1: wrappers around argument lambdas (the reviewer's probes) -----------

    [Theory]
    [InlineData("new[] { 1 }.Sum(true ? x5 => new[] { 1 }.Sum(true ? x4 => new[] { 1 }.Sum(true ? x3 => new[] { 1 }.Sum(true ? x2 => new[] { 1 }.Sum(true ? x1 => 1 : null) : null) : null) : null) : null)")]
    [InlineData("new[] { 1 }.Sum(true ? x5 => new[] { 1 }.Sum(true ? x4 => new[] { 1 }.Sum(true ? x3 => new[] { 1 }.Sum(true ? x2 => new[] { 1 }.Sum(true ? x1 => 1 : y1 => 0) : y2 => 0) : y3 => 0) : y4 => 0) : y5 => 0)")]
    [InlineData("new[] { 1 }.Sum(0 switch { _ => x5 => new[] { 1 }.Sum(0 switch { _ => x4 => new[] { 1 }.Sum(0 switch { _ => x3 => new[] { 1 }.Sum(0 switch { _ => x2 => new[] { 1 }.Sum(0 switch { _ => x1 => 1 }) }) }) }) })")]
    [InlineData("new[] { 1 }.Sum(checked(x5 => new[] { 1 }.Sum(checked(x4 => new[] { 1 }.Sum(checked(x3 => new[] { 1 }.Sum(checked(x2 => new[] { 1 }.Sum(checked(x1 => 1))))))))))")]
    [InlineData("new[] { 1 }.Sum((x5 => new[] { 1 }.Sum((x4 => new[] { 1 }.Sum((x3 => new[] { 1 }.Sum((x2 => new[] { 1 }.Sum((x1 => 1)!))!))!))!))!)")]
    public void Wrapped_argument_lambdas_count_toward_the_limit(string code)
    {
        // Each took 4 to 5 s to bind past the old check (cond5, cond5both, sw5, chk5, bang5).
        var started = System.Diagnostics.Stopwatch.StartNew();
        var error = AssertFails(code, ErrorCode.CompileError);
        Assert.Contains("lambdas passed as call arguments are nested more than 4 deep", error.Message, StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2), $"refusing took {started.Elapsed}");
    }

    [Fact]
    public void A_lambda_in_a_variable_initializer_or_statement_body_does_not_count()
    {
        // The climb from a lambda stops at a variable initializer and at a statement.
        Assert.Equal("1", Run(
            "new[] { 1 }.Sum(a => { Func<int, int> f = b => new[] { 1 }.Sum(c => new[] { 1 }.Sum(d => new[] { 1 }.Sum(e => 1))); return f(a); })"));
    }

    [Fact]
    public void Lambdas_outside_call_arguments_do_not_count()
    {
        Assert.Equal("1", Run("Func<int, int> f = a => new[] { 1 }.Sum(b => new[] { 1 }.Sum(c => new[] { 1 }.Sum(d => new[] { 1 }.Sum(e => 1))));\nreturn f(0);"));
    }

    [Fact]
    public void A_compilation_that_ignores_its_budget_is_abandoned_reported_and_blocks_further_compiles()
    {
        // Review 2 finding 1b/1c and 6: nested Sum lambdas past the limit (allowed here) bind for
        // seconds without looking at the budget; the backstop abandons the compilation.
        var compiler = CompilerWith(new QueryLimits
        {
            MaxLambdaNesting = 10,
            CompileBudget = TimeSpan.FromMilliseconds(100),
            AbandonAfter = TimeSpan.FromMilliseconds(400),
        });
        var abandonedEvents = 0;
        compiler.CompilationAbandoned += (_, _) => abandonedEvents++;
        using (var result = compiler.Compile(NestedSums(5), TestContext.Current.CancellationToken))
        {
            Assert.False(result.Succeeded);
            Assert.Equal(ErrorCode.CompileError, result.Error.Code);
            Assert.Contains("was abandoned", result.Error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(1, compiler.RunawayCompilations);
        Assert.Equal(1, abandonedEvents);
        Assert.Equal(1, compiler.AbandonedStillRunning);

        // While it runs, nothing else is compiled.
        using (var refused = compiler.Compile("1 + 1", TestContext.Current.CancellationToken))
        {
            Assert.False(refused.Succeeded);
            Assert.Contains("still running", refused.Error.Message, StringComparison.Ordinal);
        }

        // The abandoned thread ends on its own and releases what it compiled; the count never goes negative.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (compiler.AbandonedStillRunning > 0 && waited.Elapsed < TimeSpan.FromMinutes(3))
        {
            Assert.True(compiler.AbandonedStillRunning >= 0);
            Thread.Sleep(50);
        }
        Assert.Equal(0, compiler.AbandonedStillRunning);
        using var after = compiler.Compile("1 + 1", TestContext.Current.CancellationToken);
        Assert.True(after.Succeeded, after.Error?.Message);
    }

    // --- Review 3 finding 2: types that double at each step --------------------------------------

    private static string Doubling(string pair, int steps) =>
        "var a0 = 1;\n" + string.Concat(Enumerable.Range(1, steps).Select(i => $"var a{i} = {pair.Replace("@", "a" + (i - 1), StringComparison.Ordinal)};\n")) + $"return a{steps};";

    [Theory]
    [InlineData("(@, @)", 10)]
    [InlineData("(@, @)", 22)]
    [InlineData("new { x = @, y = @ }", 10)]
    [InlineData("new { x = @, y = @ }", 20)]
    [InlineData("new[] { (@, @) }", 10)]
    public void A_type_doubling_past_the_limit_is_refused_before_it_is_emitted(string pair, int steps)
    {
        // tuple22 emitted a 62 MB assembly; anon20 took 874 MB of memory (the reviewer's probes).
        var started = System.Diagnostics.Stopwatch.StartNew();
        var error = AssertFails(Doubling(pair, steps), ErrorCode.CompileError);
        Assert.Contains("has more than 1,000 parts", error.Message, StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"refusing took {started.Elapsed}");
    }

    [Theory]
    [InlineData("(@, @)", 8)]
    [InlineData("new { x = @, y = @ }", 8)]
    public void A_type_under_the_limit_compiles(string pair, int steps)
    {
        AssertCompiles(Doubling(pair, steps)); // 2^9 - 1 = 511 parts
    }

    [Fact]
    public void Every_kind_of_declared_type_is_measured()
    {
        var big = "(" + string.Join(", ", Enumerable.Repeat("(int, int, int, int, int, int, int, int, int, int)", 100)) + ")";
        Assert.True(big.Length < QueryLimits.Default.MaxCodeLength);
        // A local function's parameter, with no value of that type anywhere.
        AssertFails($"int F({big} p) => 1;\nreturn 0;", ErrorCode.CompileError);
        // A lambda's return type.
        AssertFails($"Func<{big}> f = () => default;\nreturn 0;", ErrorCode.CompileError);
    }

    [Fact]
    public void AbandonAfter_must_be_longer_than_the_budget()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CompilerWith(new QueryLimits { CompileBudget = TimeSpan.FromSeconds(5), AbandonAfter = TimeSpan.FromSeconds(5) }));
    }

    [Fact]
    public void Compiling_on_an_STA_thread_is_refused()
    {
        // A long Join on the STA would pump messages and let COM calls re-enter.
        Exception? caught = null;
        var sta = new Thread(() =>
        {
            try
            {
                using var result = Compiler.Compile("1");
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        Assert.IsType<InvalidOperationException>(caught);
    }

    [Fact]
    public void Limits_are_reported_as_compile_errors()
    {
        var error = AssertFails(Nest("(", "1", ")", 100), ErrorCode.CompileError);
        Assert.StartsWith("The query did not compile:", error.Message, StringComparison.Ordinal);
    }

    // --- Review 2 finding 2: bracket depth inside interpolated strings -----------------------

    [Theory]
    [InlineData("$\"x\"", 0)]
    [InlineData("$\"{{not a hole}}\"", 0)]
    [InlineData("$\"{1}{2}{3}\"", 1)]
    [InlineData("$\"{(1)}{(2)}\"", 2)]
    [InlineData("$\"{new[] { (1) }}\"", 3)]
    [InlineData("$\"{\"((((\"}\"", 1)]
    [InlineData("$\"{@\"(\"\"((\"}\"", 1)]
    [InlineData("$\"{'('}\"", 1)]
    [InlineData("$\"{x:((}\"", 1)]
    [InlineData("$\"{(\")))\" + (1))}\"", 3)]
    [InlineData("$\"{$\"{(1)}\"}\"", 3)]
    [InlineData("@$\"{(\"\"\")}\"", 2)]
    [InlineData("$$\"\"\"{{{(1)}}}\"\"\"", 2)]
    [InlineData("$\"{/* ((( */ 1}\"", 1)]
    public void The_depth_inside_an_interpolated_string_is_counted_level_by_level(string text, int expected)
    {
        Assert.Equal(expected, InterpolatedStringScanner.Depth(text));
    }

    [Fact]
    public void Many_flat_holes_are_not_deep()
    {
        var holes = string.Concat(Enumerable.Range(0, 70).Select(i => "{(" + i + ")}"));
        Assert.StartsWith("01234", Run("$\"" + holes + "\""), StringComparison.Ordinal);
        Assert.Equal(new string('(', 70), Run("$\"{\"" + new string('(', 70) + "\"}\""));
    }

    [Theory]
    [InlineData("$\"{", "")]
    [InlineData("$\"{\")))\" + ", "")]
    [InlineData("$\"{$\"{", "}\"")]
    public void Deep_brackets_in_a_hole_are_refused(string prefix, string suffix)
    {
        var code = prefix + new string('(', 70) + "1" + new string(')', 70) + suffix + "}\"";
        var error = AssertFails(code, ErrorCode.CompileError);
        Assert.Contains("nests brackets more than 64 deep", error.Message, StringComparison.Ordinal);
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
