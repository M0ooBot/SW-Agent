using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwAgent.Smoke;

/// <summary>SPEC/04 large assembly timing through a native Windows shim and the worker STA.</summary>
internal static class AssemblyTimingSmoke
{
    private const int ColdRuns = 5;
    private const int Pairs = 30;
    private const int SnapshotRuns = 5;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private static readonly JsonSerializerOptions ReportOptions = new(JsonSerializerOptions.Web) { WriteIndented = true };

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var id, var started, var output, .. var switches]
            || switches.Any(argument => argument is not ("--reads-only" or "--idle-pairs"))
            || !int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0
            || !DateTimeOffset.TryParseExact(started, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
        {
            Console.Error.WriteLine("assembly-timing needs the dedicated SolidWorks PID and its round-trip start time, and a new JSON log path.");
            return 2;
        }

        var readsOnly = switches.Contains("--reads-only", StringComparer.Ordinal);
        var pairGapMs = switches.Contains("--idle-pairs", StringComparer.Ordinal) ? 75 : 0;
        try
        {
            Require(!Path.Exists(output), "Choose a new timing log path.");
            var generation = string.Create(CultureInfo.InvariantCulture, $"{pid}@{start.UtcTicks}");
            Task<JsonObject> Fixture(SmokeShim shim, string action, string? path = null) =>
                Value(shim, "test_job", new { what = "assemblyTiming", timeoutSeconds = 120, args = new { action, pid, started, path } });
            Task<SmokeBridge> Launch() =>
                SmokeBridge.LaunchAsync("assembly-timing-" + Guid.NewGuid().ToString("N")[..12], ["--test-allow", generation, "--test-jobs"]);

            await using var bridge = await Launch().ConfigureAwait(false);
            await using var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
            await Ready(shim, pid, start).ConfigureAwait(false);
            var fixture = await Fixture(shim, "prepare").ConfigureAwait(false);
            var path = (string)fixture["active"]!;
            var query = new
            {
                code = "Configurations(" + JsonSerializer.Serialize(path) + ").Select(c => new object[] { c.Name, c.IsActive, c.Parent }).ToArray()",
            };
            var references = new { file = path, traverse = "all", search = false };
            var cold = new List<double>();
            var warm = new List<Pair>();
            var ordinary = new List<Pair>();
            var snapshots = new List<double>();
            var breakdown = new JsonArray();
            double? verifiedMcpMs = null;
            JsonObject? cleanup = null;
            Exception? failure = null;
            try
            {
                var configRows = (await Fixture(shim, "configurations", path).ConfigureAwait(false))["rows"]!;
                var referenceRows = (await Fixture(shim, "references", path).ConfigureAwait(false))["rows"]!;
                Require(configRows.AsArray().Count > 0 && configRows.AsArray().Count(row => (bool)row![1]!) == 1,
                    "Expected one active assembly configuration.");
                var expectedReferences = fixture["files"]!.AsArray().Select(file => (string)file!["path"]!)
                    .Where(file => !StringComparer.OrdinalIgnoreCase.Equals(file, path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                Require(referenceRows.AsArray().All(row => (bool)row![2]!) &&
                    expectedReferences.SetEquals(referenceRows.AsArray().Select(row => (string)row![0]!)),
                    "Expected three distinct, existing transitive references.");

                for (var i = 0; i < ColdRuns; i++)
                {
                    await using var fresh = await Launch().ConfigureAwait(false);
                    await using var freshShim = await fresh.OpenShimAsync().ConfigureAwait(false);
                    var status = await Ready(freshShim, pid, start).ConfigureAwait(false);
                    Require((string?)status["activeDocument"]?["path"] == path
                        && (int?)status["openDocuments"] == (int?)fixture["openDocuments"], "The assembly must be open before the first query.");
                    cold.Add(await Timed(freshShim, "sw_query", query, "value", configRows).ConfigureAwait(false));
                    AssertCache(fresh, cold: 1, cached: 0);
                }

                var verified = new
                {
                    code = "ctx.SetResult(SwAgent.Kit.Read." + query.code + ");",
                    purpose = "Benchmark the production full-API snapshot on the disposable assembly.",
                    targets = new[] { path }, effects = "read-only", @params = new { },
                };
                _ = await Timed(shim, "sw_query", query, "value", configRows).ConfigureAwait(false);
                _ = await Timed(shim, "sw_references", references, "rows", referenceRows).ConfigureAwait(false);
                for (var i = 0; i < Pairs; i++)
                {
                    var mcpFirst = i % 2 == 0;
                    await PairRead(warm, mcpFirst, "sw_query", query, "value", "configurations", configRows).ConfigureAwait(false);
                    await PairRead(ordinary, !mcpFirst, "sw_references", references, "rows", "references", referenceRows).ConfigureAwait(false);
                }
                AssertCache(bridge, cold: 1, cached: Pairs);
                for (var i = 0; i < Pairs; i++)
                    breakdown.Add((await Fixture(shim, "timingBreakdown").ConfigureAwait(false)).DeepClone());
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"Cold p95 {Stats.Of(cold).P95Ms:F2} ms, warm overhead p95 {Stats.Of(warm.Select(pair => pair.OverheadMs)).P95Ms:F2} ms, ordinary overhead p95 {Stats.Of(ordinary.Select(pair => pair.OverheadMs)).P95Ms:F2} ms."));

                if (!readsOnly)
                {
                    for (var i = 0; i < SnapshotRuns; i++)
                    {
                        var snapshot = await Fixture(shim, "snapshot", path).ConfigureAwait(false);
                        Require(JsonNode.DeepEquals(snapshot["rows"], configRows), "The verified executor changed the baseline result.");
                        snapshots.Add((double)snapshot["ms"]!);
                    }
                    var verifiedClock = Stopwatch.StartNew();
                    var verifiedReply = await Call(shim, "sw_run_snippet", verified).ConfigureAwait(false);
                    verifiedMcpMs = verifiedClock.Elapsed.TotalMilliseconds;
                    Require(JsonNode.DeepEquals(verifiedReply["value"], configRows)
                        && verifiedReply["findings"] is null or JsonArray { Count: 0 },
                        "The verified snippet changed the baseline result or reported findings.");
                }

                Require(JsonNode.DeepEquals(fixture, await Fixture(shim, "inspect").ConfigureAwait(false)), "A timing action changed the fixture.");

                async Task PairRead(List<Pair> series, bool mcpFirst, string tool, object arguments, string key, string operation, JsonNode expected)
                {
                    async Task<double> Direct()
                    {
                        if (pairGapMs > 0)
                            await Task.Delay(pairGapMs).ConfigureAwait(false);
                        var result = await Fixture(shim, operation, path).ConfigureAwait(false);
                        Require(JsonNode.DeepEquals(result["rows"], expected), "The direct COM result changed.");
                        return (double)result["ms"]!;
                    }
                    async Task<double> Mcp()
                    {
                        if (pairGapMs > 0)
                            await Task.Delay(pairGapMs).ConfigureAwait(false);
                        return await Timed(shim, tool, arguments, key, expected).ConfigureAwait(false);
                    }
                    double mcpMs, directMs;
                    if (mcpFirst)
                    {
                        mcpMs = await Mcp().ConfigureAwait(false);
                        directMs = await Direct().ConfigureAwait(false);
                    }
                    else
                    {
                        directMs = await Direct().ConfigureAwait(false);
                        mcpMs = await Mcp().ConfigureAwait(false);
                    }
                    series.Add(new Pair(mcpMs, directMs, mcpFirst));
                }
            }
#pragma warning disable CA1031 // Preserve partial evidence even if a later check fails.
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try
                {
                    cleanup = await Fixture(shim, "close").ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = failure is null ? ex : new AggregateException(failure, ex);
                }
            }
#pragma warning restore CA1031

            var coldStats = Stats.Maybe(cold);
            var warmStats = Stats.Maybe(warm.Select(pair => pair.OverheadMs));
            var ordinaryStats = Stats.Maybe(ordinary.Select(pair => pair.OverheadMs));
            var snapshotStats = Stats.Maybe(snapshots);
            var meetsReadTargets = coldStats is { Count: ColdRuns, P95Ms: < 1000 }
                && warmStats is { Count: Pairs, P95Ms: < 20 } && ordinaryStats is { Count: Pairs, P95Ms: < 50 };
            var passed = !readsOnly && pairGapMs == 0 && failure is null && meetsReadTargets
                && snapshotStats is { Count: SnapshotRuns } && verifiedMcpMs is not null;
            var report = new
            {
                timestamp = DateTimeOffset.UtcNow, generation, fixture, cleanup, passed, readsOnly, pairGapMs, meetsReadTargets,
                error = failure?.ToString(),
                cold = new { stats = coldStats, samplesMs = cold },
                warmCachedQuery = new { overhead = warmStats, mcp = Stats.Maybe(warm.Select(pair => pair.McpMs)),
                    direct = Stats.Maybe(warm.Select(pair => pair.DirectMs)), samples = warm },
                ordinaryReferences = new { overhead = ordinaryStats, mcp = Stats.Maybe(ordinary.Select(pair => pair.McpMs)),
                    direct = Stats.Maybe(ordinary.Select(pair => pair.DirectMs)), samples = ordinary },
                verifiedSnapshot = new { stats = snapshotStats, samplesMs = snapshots },
                verifiedMcpMs,
                onStaDiagnostics = new
                {
                    twoStamps = Stats.Maybe(breakdown.Select(sample => (double)sample!["twoStampsMs"]!)),
                    status = Stats.Maybe(breakdown.Select(sample => (double)sample!["statusMs"]!)),
                    configurationByPath = Stats.Maybe(breakdown.Select(sample => (double)sample!["configurationByPathMs"]!)),
                    samples = breakdown,
                },
            };
            using var stream = new FileStream(output, FileMode.CreateNew);
            JsonSerializer.Serialize(stream, report, ReportOptions);
            if (snapshotStats is not null)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Verified snapshot p95 {snapshotStats.P95Ms:F2} ms."));
            if (failure is not null)
                Console.Error.WriteLine(failure);
            return failure is null && meetsReadTargets ? 0 : 1;
        }
#pragma warning disable CA1031 // A failure during a live acceptance run must fail the command.
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
#pragma warning restore CA1031
    }

    private static async Task<JsonObject> Ready(SmokeShim shim, int pid, DateTimeOffset started)
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while (true)
        {
            var status = await Call(shim, "sw_status", new { detail = "full" }).ConfigureAwait(false);
            if ((string?)status["state"] == "ready" && (string?)status["connection"] == "attached" && status["openDocuments"] is not null)
            {
                Require((int?)status["solidWorks"]?["pid"] == pid &&
                    DateTimeOffset.Parse((string)status["solidWorks"]!["started"]!, CultureInfo.InvariantCulture) == started
                    && (string?)status["caller"]?["kind"] == "windows", "Unexpected SolidWorks generation or caller.");
                return status;
            }
            await Task.Delay(100, wait.Token).ConfigureAwait(false);
        }
    }

    private static void AssertCache(SmokeBridge bridge, int cold, int cached)
    {
        var lines = Directory.EnumerateFiles(bridge.DataRoot.LogsDir, "worker-*.log")
            .SelectMany(File.ReadLines).Where(line => line.Contains("query.compiled", StringComparison.Ordinal)).ToArray();
        Require(lines.Length == cold + cached && lines.Count(line => line.Contains(" cached in ", StringComparison.Ordinal)) == cached,
            "Worker logs did not confirm the expected cold and cached executions.");
    }

    private static async Task<double> Timed(SmokeShim shim, string tool, object args, string key, JsonNode expected)
    {
        var clock = Stopwatch.StartNew();
        var (reply, error) = await shim.CallAsync(tool, args, Timeout).ConfigureAwait(false);
        var elapsed = clock.Elapsed.TotalMilliseconds;
        Check(tool, reply, error);
        Require(JsonNode.DeepEquals(reply[key], expected), $"{tool} differs from the direct COM result: {reply}");
        return elapsed;
    }

    private static async Task<JsonObject> Value(SmokeShim shim, string tool, object args) =>
        (await Call(shim, tool, args).ConfigureAwait(false))["value"]!.AsObject();

    private static async Task<JsonObject> Call(SmokeShim shim, string tool, object args)
    {
        var (result, error) = await shim.CallToEndAsync(tool, args, Timeout).ConfigureAwait(false);
        Check(tool, result, error);
        return result;
    }

    private static void Check(string tool, JsonObject result, bool error) =>
        Require(!error && (bool?)result["ok"] == true && (bool?)result["pending"] != true, $"{tool} failed: {result}");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record Pair(double McpMs, double DirectMs, bool McpFirst)
    {
        public double OverheadMs => McpMs - DirectMs;
    }

    private sealed record Stats(int Count, double MedianMs, double P95Ms)
    {
        internal static Stats Of(IEnumerable<double> source) =>
            Maybe(source) ?? throw new InvalidOperationException("The timing series is empty.");

        internal static Stats? Maybe(IEnumerable<double> source)
        {
            var sorted = source.Order().ToArray();
            if (sorted.Length == 0)
                return null;
            return new Stats(sorted.Length, (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2,
                sorted[(int)Math.Ceiling(sorted.Length * .95) - 1]);
        }
    }
}
