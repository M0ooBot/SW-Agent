using System.Collections;
using System.Runtime.CompilerServices;
using System.Text;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Errors;
using SwAgent.Host.Query;
using Xunit;

namespace SwAgent.Host.Tests.Query;

/// <summary>Applies the worker's process settings before any test code runs (Regex reads its default timeout once).</summary>
internal static class QueryTestModule
{
    [ModuleInitializer]
    internal static void Initialize() => QueryEnvironment.Configure();
}

/// <summary>An <see cref="IKitRuntime"/> with no SolidWorks behind it, for running queries in unit tests.</summary>
/// <param name="caller">The job's caller; Windows by default.</param>
/// <param name="cancel">The job's cancellation token.</param>
internal sealed class FakeKitRuntime(CallerContext? caller = null, CancellationToken cancel = default) : IKitRuntime
{
    public ISldWorks App => throw new InvalidOperationException("There is no SolidWorks in unit tests.");

    public CancellationToken Cancel { get; } = cancel;

    public CallerContext Caller { get; } = caller ?? CallerContext.Windows;

    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
        throw new InvalidOperationException("There is no SolidWorks in unit tests.");
}

/// <summary>Compiles and runs queries for the tests, with one shared compiler.</summary>
internal static class Queries
{
    internal static QueryCompiler Compiler { get; } = new();

    internal static QueryCompileResult Compile(string code) => Compiler.Compile(code, TestContext.Current.CancellationToken);

    /// <summary>Asserts that <paramref name="code"/> compiles and passes the allowlist.</summary>
    internal static void AssertCompiles(string code)
    {
        using var result = Compile(code);
        Assert.True(result.Succeeded, result.Error?.Message);
    }

    /// <summary>Asserts that <paramref name="code"/> fails to compile with <paramref name="expected"/>.</summary>
    internal static QueryError AssertFails(string code, ErrorCode expected)
    {
        using var result = Compile(code);
        Assert.False(result.Succeeded, "The query compiled, but should have failed with " + expected.ToWire() + ".");
        Assert.True(expected == result.Error.Code, $"Expected {expected.ToWire()}, got {result.Error.Code.ToWire()}: {result.Error.Message}");
        return result.Error;
    }

    /// <summary>
    /// Asserts that <paramref name="code"/> fails with <paramref name="expected"/>, and that the
    /// compile server spent less than <paramref name="within"/> on it. The server's own time, not
    /// the wall clock: tests share one server, so a test can queue behind another's compile.
    /// </summary>
    internal static QueryError AssertFailsWithin(string code, ErrorCode expected, TimeSpan within)
    {
        using var result = Compile(code);
        Assert.False(result.Succeeded, "The query compiled, but should have failed with " + expected.ToWire() + ".");
        Assert.True(expected == result.Error.Code, $"Expected {expected.ToWire()}, got {result.Error.Code.ToWire()}: {result.Error.Message}");
        Assert.True(result.ServerElapsed < within, $"the compile server took {result.ServerElapsed}");
        return result.Error;
    }

    /// <summary>Asserts that <paramref name="code"/> compiles, with the compile server spending less than <paramref name="within"/> on it.</summary>
    internal static void AssertCompilesWithin(string code, TimeSpan within)
    {
        using var result = Compile(code);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.True(result.ServerElapsed < within, $"the compile server took {result.ServerElapsed}");
    }

    /// <summary>The names <paramref name="code"/> is rejected for (it must be <c>rejected_symbol</c>).</summary>
    internal static IReadOnlyList<string> RejectedNames(string code) =>
        AssertFails(code, ErrorCode.RejectedSymbol).Problems.Select(p => p.Name).ToList();

    /// <summary>Compiles and runs <paramref name="code"/>, and renders its value as text.</summary>
    internal static string Run(string code, IKitRuntime? runtime = null)
    {
        using var result = Compile(code);
        Assert.True(result.Succeeded, result.Error?.Message);
        return result.Query.Execute(runtime ?? new FakeKitRuntime(), Render);
    }

    /// <summary>Compiles <paramref name="code"/>, runs it expecting an exception, and maps it as the runner will.</summary>
    internal static QueryError RunFails(string code, IKitRuntime? runtime = null)
    {
        runtime ??= new FakeKitRuntime();
        using var result = Compile(code);
        Assert.True(result.Succeeded, result.Error?.Message);
        try
        {
            var value = result.Query.Execute(runtime, Render);
            Assert.Fail("The query ran and returned " + value + ".");
            return null!;
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            return QueryFailures.FromException(ex, runtime.Cancel);
        }
    }

    /// <summary>
    /// Plain text for a query's value: sequences (not strings) as <c>[a, b]</c>, recursively, the
    /// rest by <c>ToString()</c>. Stands in for the runner's JSON walker; keeps no query type.
    /// </summary>
    internal static string Render(object? value)
    {
        switch (value)
        {
            case null:
                return "null";
            case string s:
                return s;
            case IEnumerable sequence:
                var text = new StringBuilder("[");
                var first = true;
                foreach (var item in sequence)
                {
                    if (!first)
                        text.Append(", ");
                    text.Append(Render(item));
                    first = false;
                }
                return text.Append(']').ToString();
            default:
                return value.ToString() ?? "";
        }
    }

    /// <summary>Forces collections until <paramref name="reference"/> is collected, at most 20 rounds.</summary>
    internal static bool IsCollected(WeakReference reference)
    {
        for (var i = 0; i < 20 && reference.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        return !reference.IsAlive;
    }
}
