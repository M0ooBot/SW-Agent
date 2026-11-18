using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using SwAgent.Host.Query;
using Xunit;
using static SwAgent.Host.Tests.Query.Queries;

namespace SwAgent.Host.Tests.Query;

/// <summary>The compilation cache and the unloading of query contexts (SPEC/01 §8.2, §13).</summary>
public sealed class QueryCacheTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void The_same_code_is_compiled_once()
    {
        using var cache = new QueryCache(Compiler);
        using var first = cache.GetOrCompile("1 + 1", Token);
        using var second = cache.GetOrCompile("1 + 1", Token);
        Assert.False(first.FromCache);
        Assert.True(second.FromCache);
        Assert.Same(first.Query, second.Query);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void The_key_is_the_code_and_the_Kit_version()
    {
        var kit = MetadataReference.CreateFromFile(typeof(Kit).Assembly.Location);
        var v1 = new QueryCompiler(kit, "1.0.0", QueryAllowlist.Default);
        var v1Again = new QueryCompiler(kit, "1.0.0", QueryAllowlist.Default);
        var v2 = new QueryCompiler(kit, "1.0.1", QueryAllowlist.Default);
        Assert.Equal(v1.KeyFor("1"), v1Again.KeyFor("1"));
        Assert.NotEqual(v1.KeyFor("1"), v2.KeyFor("1"));
        Assert.NotEqual(v1.KeyFor("1"), v1.KeyFor("2"));
        Assert.Matches("^[0-9a-f]{64}$", v1.KeyFor("1"));
        Assert.Equal(QueryCompiler.KitVersionOf(typeof(Kit).Assembly), Compiler.KitVersion);
    }

    [Fact]
    public void The_least_recently_used_query_is_evicted_and_unloaded()
    {
        using var cache = new QueryCache(Compiler, capacity: 2);
        var a = Cached(cache, "\"a\"");
        var b = Cached(cache, "\"b\"");
        Cached(cache, "\"a\""); // a is now the most recent
        var c = Cached(cache, "\"c\"");

        Assert.Equal(2, cache.Count);
        Assert.True(b.IsUnloaded);
        Assert.False(a.IsUnloaded);
        Assert.False(c.IsUnloaded);
        using var again = cache.GetOrCompile("\"b\"", Token);
        Assert.False(again.FromCache);
    }

    [Fact]
    public void An_evicted_query_stays_loaded_while_a_result_holds_it()
    {
        using var cache = new QueryCache(Compiler, capacity: 1);
        var held = cache.GetOrCompile("\"held\"", Token);
        Cached(cache, "\"other\""); // evicts "held"
        Assert.Equal(1, cache.Count);
        Assert.False(held.Query!.IsUnloaded);
        Assert.Equal("held", held.Query.Execute(new FakeKitRuntime(), Render));
        held.Dispose();
        Assert.True(held.Query.IsUnloaded);
    }

    // --- Review 3 finding 2: the cache is bounded by bytes too ---------------------------------

    [Fact]
    public void The_cache_is_bounded_by_total_assembly_bytes()
    {
        long size;
        using (var probe = Compile("\"size\""))
            size = probe.Query!.ImageBytes;
        // Room for two queries of that size, not three; each alone is small enough to keep.
        using var cache = new QueryCache(Compiler, capacity: 50, maxTotalBytes: (size * 5 / 2) + 64, maxEntryBytes: size + 64);
        var a = Cached(cache, "\"aaa1\"");
        var b = Cached(cache, "\"aaa2\"");
        Assert.Equal(2, cache.Count);
        var c = Cached(cache, "\"aaa3\"");
        Assert.Equal(2, cache.Count);
        Assert.True(a.IsUnloaded);
        Assert.False(b.IsUnloaded);
        Assert.False(c.IsUnloaded);
        Assert.True(cache.TotalBytes <= cache.MaxTotalBytes);
        Assert.Equal(b.ImageBytes + c.ImageBytes, cache.TotalBytes);
    }

    [Fact]
    public void An_assembly_larger_than_the_entry_limit_is_not_cached()
    {
        using var cache = new QueryCache(Compiler, capacity: 50, maxTotalBytes: 1024 * 1024, maxEntryBytes: 1024);
        CompiledQuery query;
        using (var result = cache.GetOrCompile("\"too large to keep\"", Token))
        {
            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.True(result.Query.ImageBytes > 1024);
            Assert.Equal("too large to keep", result.Query.Execute(new FakeKitRuntime(), Render));
            query = result.Query;
        }
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.TotalBytes);
        Assert.True(query.IsUnloaded);
    }

    [Fact]
    public void Failed_compilations_are_not_cached()
    {
        using var cache = new QueryCache(Compiler);
        using var first = cache.GetOrCompile("\"x\".GetType()", Token);
        using var second = cache.GetOrCompile("\"x\".GetType()", Token);
        Assert.False(first.Succeeded);
        Assert.False(second.FromCache);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Disposing_the_cache_unloads_every_query_no_result_holds()
    {
        var cache = new QueryCache(Compiler);
        var a = Cached(cache, "10");
        var b = Cached(cache, "20");
        cache.Dispose();
        Assert.True(a.IsUnloaded);
        Assert.True(b.IsUnloaded);
        Assert.Throws<ObjectDisposedException>(() => cache.GetOrCompile("10", Token));
    }

    [Fact]
    public void A_cache_disposed_while_compiling_releases_the_new_query()
    {
        // Review 2026-11-18, finding 7.
        CompiledQuery? compiled = null;
        QueryCache? cache = null;
        cache = new QueryCache(Compiler)
        {
            AfterCompileForTesting = result =>
            {
                compiled = result.Query;
                cache!.Dispose();
            },
        };
        Assert.Throws<ObjectDisposedException>(() => cache.GetOrCompile("\"disposed meanwhile\"", Token));
        Assert.NotNull(compiled);
        Assert.True(compiled.IsUnloaded);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Concurrent_requests_for_the_same_code_share_one_entry()
    {
        using var cache = new QueryCache(Compiler);
        var results = new QueryCompileResult[8];
        Parallel.For(0, results.Length, i => results[i] = cache.GetOrCompile("Enumerable.Range(0, 5).Sum()", Token));
        try
        {
            Assert.Equal(1, cache.Count);
            Assert.All(results, r => Assert.Same(results[0].Query, r.Query));
            Assert.All(results, r => Assert.Equal("10", r.Query!.Execute(new FakeKitRuntime(), Render)));
        }
        finally
        {
            foreach (var result in results)
                result.Dispose();
        }
        Assert.False(results[0].Query!.IsUnloaded); // the cache still holds it
    }

    [Theory]
    [InlineData("Enumerable.Range(0, 5).Select(i => new { i, Label = $\"n{i}\" }).Where(x => x.i % 2 == 0)")]
    [InlineData("var rows = new List<(string Name, int N)>();\nforeach (var i in new[] { 1, 2 }) rows.Add((\"r\" + i, i));\nreturn rows.GroupBy(r => r.N > 1).ToDictionary(g => g.Key, g => g.Select(r => new { r.Name }).ToList());")]
    [InlineData("var zero = 0;\nreturn Enumerable.Range(0, 2).Select(i => i / zero);")]
    public void An_unloaded_query_context_is_collected(string code)
    {
        var context = CompileRunAndDispose(code);
        Assert.True(IsCollected(context), "The query's load context was not collected after unloading.");
    }

    [Fact]
    public void A_query_evicted_from_the_cache_is_collected()
    {
        using var cache = new QueryCache(Compiler, capacity: 1);
        var context = RunCachedAndEvict(cache);
        Assert.True(IsCollected(context), "The evicted query's load context was not collected.");
    }

    [Fact]
    public void A_cached_query_is_not_collected()
    {
        using var cache = new QueryCache(Compiler, capacity: 1);
        var context = RunCached(cache, "\"kept\"");
        Assert.False(IsCollected(context));
    }

    private static CompiledQuery Cached(QueryCache cache, string code)
    {
        using var result = cache.GetOrCompile(code, Token);
        Assert.True(result.Succeeded, result.Error?.Message);
        return result.Query;
    }

    // The helpers below return only a weak reference; NoInlining keeps every strong reference to
    // the query (its result, delegate and values) in their own frames, gone once they return.

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CompileRunAndDispose(string code)
    {
        using var result = Compile(code);
        Assert.True(result.Succeeded, result.Error?.Message);
        var runtime = new FakeKitRuntime();
        try
        {
            _ = result.Query.Execute(runtime, Render);
        }
        catch (DivideByZeroException ex)
        {
            _ = QueryFailures.FromException(ex, runtime.Cancel); // reads the stack, with the query's PDB
        }
        return result.Query.ContextReference();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunCached(QueryCache cache, string code)
    {
        using var result = cache.GetOrCompile(code, Token);
        Assert.True(result.Succeeded, result.Error?.Message);
        _ = result.Query.Execute(new FakeKitRuntime(), Render);
        return result.Query.ContextReference();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunCachedAndEvict(QueryCache cache)
    {
        var context = RunCached(cache, "new[] { 1, 2 }.Select(i => new { i })");
        Cached(cache, "\"evicts the first\"");
        return context;
    }
}
