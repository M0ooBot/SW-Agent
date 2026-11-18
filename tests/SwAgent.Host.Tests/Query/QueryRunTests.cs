using System.Text.RegularExpressions;
using SwAgent.Core.Errors;
using SwAgent.Host.Query;
using Xunit;
using static SwAgent.Host.Tests.Query.Queries;

namespace SwAgent.Host.Tests.Query;

/// <summary>Running a compiled query and mapping what it throws (DESIGN.md §10.5).</summary>
public sealed class QueryRunTests
{
    [Fact]
    public void A_throwing_query_is_query_failed_with_type_message_and_its_own_line_only()
    {
        var error = RunFails("var zero = 0;\nreturn 1 / zero;");
        Assert.Equal(ErrorCode.QueryFailed, error.Code);
        Assert.Equal("System.DivideByZeroException: Attempted to divide by zero. (at query line 2)", error.Message);
    }

    /// <summary>
    /// A call in tail position returning a reference needs no frame of the query's after it, so an
    /// optimising JIT made it a tail call and the query's line was lost (first Smoke run against
    /// SolidWorks 2026, 2026-11-18: <c>return docs[docs.Count];</c> came back with no line).
    /// </summary>
    [Theory]
    [InlineData("var list = Enumerable.Empty<string>().ToList();\nreturn list[list.Count];")]
    [InlineData("IReadOnlyList<string> list = Enumerable.Empty<string>().ToList();\nreturn list[list.Count];")]
    [InlineData("IReadOnlyList<string> list = new List<string>().AsReadOnly();\nreturn list[list.Count];")]
    [InlineData("var list = new List<string>();\nreturn list.Single(s => s.Length > 0);")]
    public void An_exception_from_a_call_in_tail_position_names_the_querys_line(string code)
    {
        var error = RunFails(code);
        Assert.Equal(ErrorCode.QueryFailed, error.Code);
        Assert.EndsWith("(at query line 2)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_lazy_sequence_that_throws_while_materialised_is_query_failed()
    {
        var error = RunFails("Enumerable.Range(0, 3)\n    .Select(i => 6 / (i - 1))");
        Assert.Equal(ErrorCode.QueryFailed, error.Code);
        Assert.StartsWith("System.DivideByZeroException: Attempted to divide by zero. (at query line 2", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SwAgent.Host", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(" at ", error.Message.Replace("(at query line", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void A_framework_exception_names_its_type()
    {
        var error = RunFails("new List<int>().First()");
        Assert.Equal(ErrorCode.QueryFailed, error.Code);
        Assert.StartsWith("System.InvalidOperationException: Sequence contains no elements", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_argument_exception_of_the_querys_own_is_query_failed()
    {
        var error = RunFails("new[] { 1, 1 }.ToDictionary(i => i)");
        Assert.Equal(ErrorCode.QueryFailed, error.Code);
        Assert.StartsWith("System.ArgumentException:", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SwPath p = @\"relative\\part.sldprt\";\nreturn p;")]
    [InlineData("Read.FeatureTree(\"part.sldprt\")")]
    public void A_path_Kit_refuses_is_invalid_argument(string code)
    {
        var error = RunFails(code);
        Assert.Equal(ErrorCode.InvalidArgument, error.Code);
        Assert.DoesNotContain(" at ", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_path_is_read_with_the_jobs_caller()
    {
        var wsl = new FakeKitRuntime(caller: CallerContext.Wsl("Ubuntu"));
        Assert.Equal(@"C:\Work\a.sldprt", Run("(string)(SwPath)\"/mnt/c/Work/a.sldprt\"", wsl));
        Assert.Equal(ErrorCode.InvalidArgument, RunFails("(SwPath)\"/mnt/c/Work/a.sldprt\"").Code); // a Windows caller cannot use it
    }

    [Fact]
    public void A_cancelled_job_is_cancelled_at_the_next_Kit_call()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var error = RunFails("var n = Enumerable.Range(0, 10).Sum();\nreturn Read.OpenDocuments().Count + n;", new FakeKitRuntime(cancel: cancel.Token));
        Assert.Equal(ErrorCode.Cancelled, error.Code);
    }

    [Fact]
    public void A_cancelled_job_is_cancelled_even_if_the_query_catches_it()
    {
        // Review 2026-11-18, finding 3.
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var runtime = new FakeKitRuntime(cancel: cancel.Token);
        var code = "var n = 0;\ntry { n = Read.OpenDocuments().Count; } catch { n = -1; }\nreturn n;";
        Assert.Equal(ErrorCode.Cancelled, RunFails(code, runtime).Code);
        Assert.Equal(ErrorCode.Cancelled, RunFails("var a = Read.OpenDocuments();\nreturn a.Count;", runtime).Code);
    }

    [Fact]
    public void A_Kit_call_outside_Execute_finds_no_runtime()
    {
        using var result = Compile("Read.OpenDocuments()");
        Assert.True(result.Succeeded);
        var ex = Assert.Throws<InvalidOperationException>(result.Query.RunWithoutRuntime);
        Assert.Contains("only inside a SW-Agent job", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_backtracking_regex_times_out_after_two_seconds()
    {
        Assert.Equal(QueryEnvironment.RegexMatchTimeout, new Regex("x").MatchTimeout);
        var error = RunFails("System.Text.RegularExpressions.Regex.IsMatch(new string('a', 40) + \"!\", \"^(a+)+$\")");
        Assert.Equal(ErrorCode.QueryFailed, error.Code);
        Assert.StartsWith("System.Text.RegularExpressions.RegexMatchTimeoutException:", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Execute_after_the_last_hold_is_released_throws()
    {
        var result = Compile("1");
        Assert.True(result.Succeeded);
        var query = result.Query;
        result.Dispose();
        result.Dispose(); // idempotent
        Assert.True(query.IsUnloaded);
        Assert.Throws<ObjectDisposedException>(() => query.Execute(new FakeKitRuntime(), Render));
    }

    [Fact]
    public void Warm_up_compiles_and_runs_a_query()
    {
        var elapsed = Compiler.Warm();
        Assert.True(elapsed > TimeSpan.Zero);
    }

    [Fact]
    public void A_compiled_query_is_fast_to_compile_once_warm()
    {
        Compiler.Warm();
        using var result = Compile("OpenDocuments().Where(d => d.Visible).Select(d => new { d.Title, d.Type }).ToList()");
        Assert.True(result.Succeeded, result.Error?.Message);
        TestContext.Current.TestOutputHelper?.WriteLine($"compile after warm-up: {result.Elapsed.TotalMilliseconds:F1} ms, of which the compile server {result.ServerElapsed?.TotalMilliseconds:F1} ms");
        // The server's own time: tests share one server, so the wall clock includes queueing.
        Assert.True(result.ServerElapsed < TimeSpan.FromSeconds(1), $"the compile server took {result.ServerElapsed}");
    }
}
