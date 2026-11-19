using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using SwAgent.Host.Query;
using Xunit;
using static SwAgent.Host.Tests.Query.Queries;

namespace SwAgent.Host.Tests.Query;

/// <summary>Runs alone: it measures the whole process's managed heap and counts load contexts.</summary>
[CollectionDefinition(nameof(QueryMemoryRunsAlone), DisableParallelization = true)]
public sealed class QueryMemoryRunsAlone;

/// <summary>
/// SPEC/01 §14 item 10 without SolidWorks: worker memory is flat. A thousand distinct queries go
/// through a full-size cache (50) with a fake Kit runtime, each compiled, run and materialised as
/// the runner does (the JSON walker inside Execute); the managed heap after a forced full GC at query 1,000 is within 10% of the
/// same measure at query 300, and the live query contexts never exceed the cache's capacity.
/// The acceptance run repeats the measure in the real worker against SolidWorks.
/// </summary>
/// <remarks>
/// Measured 2026-11-18 with Roslyn in the worker: 17.3 MiB at query 300 and 18.0 MiB at query
/// 1,000 (+4%), all of it Roslyn's bounded process-wide caches of identifiers and small syntax
/// nodes. Since queries compile in the compile server, those caches live there, and the worker's
/// heap is flat: 16.23 MiB and 16.33 MiB (+0.6%). Loading, running and unloading contexts was
/// always flat.
/// </remarks>
[Collection(nameof(QueryMemoryRunsAlone))]
public sealed class QueryMemoryTests
{
    private const int Queries = 1000;
    private const int Baseline = 300;

    [Fact]
    public void Heap_is_flat_between_query_300_and_1000()
    {
        var output = TestContext.Current.TestOutputHelper;
        var stopwatch = Stopwatch.StartNew();
        using var cache = new QueryCache(Compiler, QueryCache.DefaultCapacity);
        var runtime = new FakeKitRuntime(cancel: TestContext.Current.CancellationToken);
        long atBaseline = 0;
        for (var i = 1; i <= Queries; i++)
        {
            RunOne(cache, runtime, i);
            if (i != Baseline && i != Queries)
                continue;
            var heap = MeasureHeap();
            var contexts = LiveQueryContexts();
            output?.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"query {i}: heap {heap / 1024.0 / 1024.0:F2} MiB, live query contexts {contexts}, cached {cache.Count}, {stopwatch.Elapsed.TotalSeconds:F1} s"));
            Assert.True(contexts <= cache.Capacity, $"{contexts} query contexts are alive at query {i}; the cache keeps {cache.Capacity}.");
            if (i == Baseline)
            {
                atBaseline = heap;
            }
            else
            {
                Assert.True(
                    heap <= atBaseline * 1.10,
                    string.Create(CultureInfo.InvariantCulture, $"The heap grew from {atBaseline:N0} bytes at query {Baseline} to {heap:N0} at query {Queries} (more than 10%)."));
            }
        }
    }

    /// <summary>One job: a distinct query (so each compiles, and the cache evicts), run and materialised.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunOne(QueryCache cache, FakeKitRuntime runtime, int i)
    {
        var code = string.Create(CultureInfo.InvariantCulture, $$"""
            var rows = Enumerable.Range(0, {{i % 7 + 3}})
                .Select(n => new { N = n, Label = $"q{{i}}-{n}", Path = (SwPath)@"C:\Work\part{{i}}.sldprt" })
                .Where(x => x.N % 2 == 0)
                .ToList();
            var byParity = rows.GroupBy(r => r.N % 4 == 0).ToDictionary(g => g.Key, g => g.Select(r => r.Label).ToList());
            return new { Count = rows.Count, First = rows[0].Path.Name, Groups = byParity, Doc = new DocInfo(rows[0].Path, "t", DocType.Part, true, false, null, false) };
            """);
        using var result = cache.GetOrCompile(code, TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded, result.Error?.Message);
        var text = result.Query.Execute(runtime, value => QueryResultWalker.ToJson(value, runtime.Caller, runtime.Cancel)?.ToJsonString() ?? "null");
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"part{i}.sldprt"), text, StringComparison.Ordinal);
    }

    /// <summary>The managed heap after forced, compacting full collections (unloading takes a few).</summary>
    // The live managed bytes after forced full collections: the last full blocking collection's heap less its
    // fragmentation. Not GC.GetTotalMemory, which late in a whole test run came back negative (-7.1 MB at both
    // points), so a flat heap failed the 10% comparison.
    private static long MeasureHeap()
    {
        for (var i = 0; i < 5; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        var live = info.HeapSizeBytes - info.FragmentedBytes;
        Assert.True(live > 0, string.Create(CultureInfo.InvariantCulture, $"The heap measure is {live:N0} bytes (heap {info.HeapSizeBytes:N0}, fragmented {info.FragmentedBytes:N0})."));
        return live;
    }

    private static int LiveQueryContexts() => AssemblyLoadContext.All.OfType<QueryLoadContext>().Count();
}
