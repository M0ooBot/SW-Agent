using System.Globalization;
using System.Text;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Smoke;

/// <summary>
/// <c>SwAgent.Smoke --timing-report</c> (SPEC/01 §12): reads the bridge's timing log
/// (<c>&lt;data root&gt;\logs\timing-&lt;date&gt;.jsonl</c>, one JSON line per tool call) and prints, per tool,
/// the number of calls, their outcomes and the median of each part of the time, then the slowest
/// calls, the flags, and the SPEC/11 measures (§9 item 4): the direct-COM advisories next to the waived changes and observed
/// reads, by rule id. Reads files only: no SolidWorks, no bridge.
/// </summary>
internal static class TimingReport
{
    /// <summary>The parts of a call's time a line may carry, in the order they are printed.</summary>
    private static readonly (string Field, string Heading)[] Parts =
    [
        ("totalMs", "total"),
        ("queueWaitMs", "queue"),
        ("compileMs", "compile"),
        ("solidWorksMs", "run"),
        ("serialiseMs", "serialise"),
        ("workerMs", "worker"),
    ];

    private const int MembersShown = 15;

    /// <summary>Prints the report for the timing logs in <paramref name="logsDir"/>.</summary>
    /// <param name="logsDir">The data root's logs folder.</param>
    /// <param name="slowest">How many of the slowest calls to list.</param>
    /// <returns>The exit code: 0, or 1 when there is no timing log to read.</returns>
    public static int Run(string logsDir, int slowest)
    {
        var files = Directory.Exists(logsDir) ? Directory.GetFiles(logsDir, "timing-*.jsonl").Order(StringComparer.Ordinal).ToList() : [];
        var flagDir = Path.Combine(logsDir, DataRoot.DirectComFlagsFolderName);
        var advisories = Directory.Exists(flagDir)
            ? Directory.EnumerateFiles(flagDir, "*.json").Select(DirectComAdvisory.Read).OfType<DirectComAdvisory>().ToArray() : [];
        if (files.Count == 0)
        {
            if (advisories.Length > 0)
                Console.Write(Render([], slowest, out _, advisories));
            Console.Error.WriteLine($"No timing log in {logsDir} (timing-<date>.jsonl, written by the bridge).");
            return 1;
        }
        var lines = files.SelectMany(ReadLines);
        Console.Write(Render(lines, slowest, out var skipped, advisories));
        Console.WriteLine($"From {files.Count} file(s) in {logsDir}{(skipped > 0 ? $"; {skipped} line(s) could not be read and were skipped" : "")}.");
        return 0;
    }

    // The bridge appends to today's log while it runs: read beside its writer (and a rotation).
    private static IEnumerable<string> ReadLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            yield return line;
    }

    /// <summary>The report for timing-log lines.</summary>
    /// <param name="lines">JSON lines, as the bridge writes them.</param>
    /// <param name="slowest">How many of the slowest calls to list.</param>
    /// <param name="skipped">How many lines could not be read.</param>
    /// <param name="advisories">Metadata from shim advisories, including when a bridge was absent.</param>
    /// <returns>The report text.</returns>
    internal static string Render(IEnumerable<string> lines, int slowest, out int skipped, IReadOnlyList<DirectComAdvisory>? advisories = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var calls = new List<Call>();
        var flagCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var advisoryIds = new HashSet<string>(StringComparer.Ordinal);
        // SPEC/11 §9 item 4: waived changes and observed reads by rule id, next to the direct-COM advisories.
        var safety = new SafetyTally();
        foreach (var advisory in advisories ?? [])
        {
            CountFlag("direct_com", advisory.SourceId);
            safety.AddDirectCom(advisory.SourceId);
        }
        skipped = 0;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (Call.TryRead(line, out var standaloneFlag, out var sourceId) is { } call)
            {
                calls.Add(call);
                foreach (var code in call.Flags)
                    CountFlag(code, null);
            }
            else if (standaloneFlag is not null)
            {
                CountFlag(standaloneFlag, sourceId);
                safety.TryAddLine(line);
            }
            else if (!safety.TryAddLine(line))
                skipped++;
        }

        var text = new StringBuilder();
        if (calls.Count == 0)
        {
            text.AppendLine("No calls in the timing log.");
            AppendFlagCounts();
            text.AppendLine().Append(safety.Render());
            return text.ToString();
        }

        var replies = calls.Where(call => !call.IsWorkerObservation).ToArray();
        text.AppendLine(CultureInfo.InvariantCulture, $"{replies.Length} calls, {calls.Min(c => c.Time):yyyy-MM-dd HH:mm} to {calls.Max(c => c.Time):yyyy-MM-dd HH:mm}");
        text.AppendLine();
        text.AppendLine("Medians in ms. Total is per call, worker breakdowns are per job, and outcomes count replies.");
        text.Append(CultureInfo.InvariantCulture, $"{"tool",-28} {"calls",6}");
        foreach (var (_, heading) in Parts)
            text.Append(CultureInfo.InvariantCulture, $" {heading,9}");
        text.AppendLine("  outcomes");
        foreach (var group in calls.GroupBy(c => c.JobTool ?? c.Tool).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var toolReplies = group.Where(call => !call.IsWorkerObservation).ToArray();
            text.Append(CultureInfo.InvariantCulture, $"{group.Key,-28} {toolReplies.Length,6}");
            foreach (var (field, _) in Parts)
            {
                var values = field == "totalMs"
                    ? toolReplies.Select(c => c.TotalMs).ToList()
                    : group.Where(call => call.Part(field) is not null)
                        .GroupBy(call => (object?)call.JobId ?? call)
                        .Select(job => job.GroupBy(call => (object?)(call.WorkerJobId ?? call.JobId) ?? call)
                            .Sum(stage => stage.Max(call => call.Part(field)!.Value))).ToList();
                text.Append(CultureInfo.InvariantCulture, $" {(values.Count == 0 ? "-" : Median(values).ToString("0", CultureInfo.InvariantCulture)),9}");
            }
            text.Append("  ").AppendLine(string.Join(", ", toolReplies.GroupBy(c => c.Outcome).OrderByDescending(o => o.Count()).ThenBy(o => o.Key, StringComparer.Ordinal).Select(o => $"{o.Key} {o.Count()}")));
        }

        if (slowest > 0 && replies.Length > 0)
        {
            text.AppendLine();
            text.AppendLine(CultureInfo.InvariantCulture, $"The {Math.Min(slowest, replies.Length)} slowest calls:");
            foreach (var call in replies.OrderByDescending(c => c.TotalMs).ThenBy(c => c.Time).Take(slowest))
            {
                var parts = string.Join(", ", Parts.Skip(1).Where(p => call.Part(p.Field) is not null).Select(p => $"{p.Heading} {call.Part(p.Field)}"));
                text.AppendLine(CultureInfo.InvariantCulture, $"  {call.TotalMs,7} ms  {call.Time:yyyy-MM-dd HH:mm:ss}  {call.Label}  {call.Outcome}{(call.JobId is null ? "" : "  " + call.JobId)}{(parts.Length == 0 ? "" : "  (" + parts + ")")}");
            }
        }
        AppendWrites(text, calls);
        AppendFlagCounts();
        text.AppendLine().Append(safety.Render());
        return text.ToString();

        void CountFlag(string code, string? sourceId)
        {
            if (code == "direct_com" && sourceId is not null && !advisoryIds.Add(sourceId))
                return;
            flagCounts[code] = flagCounts.GetValueOrDefault(code) + 1;
        }

        void AppendFlagCounts()
        {
            if (flagCounts.Count == 0)
                return;
            text.AppendLine();
            text.AppendLine("Flags");
            foreach (var entry in flagCounts.OrderByDescending(flag => flag.Value).ThenBy(flag => flag.Key, StringComparer.Ordinal))
                text.AppendLine(CultureInfo.InvariantCulture, $"  {entry.Key,-24} {entry.Value,6}");
        }
    }

    // Where writes' time went (DESIGN.md §13.1): each job reports its phases once. A phase a job did not have counts as 0 ms in it,
    // so a route's phases are all over the same jobs.
    private static void AppendWrites(StringBuilder text, List<Call> calls)
    {
        // A write the worker never answered has a route and no phases: it is counted beside its route's medians, not in them.
        var all = calls.Where(call => call.Route is not null).ToArray();
        var writes = all.Where(call => call.Phases.Length > 0).ToArray();
        if (all.Length == 0)
            return;
        text.AppendLine();
        text.AppendLine("Writes: time per phase of a job, in ms (median, p90); open documents is a count");
        foreach (var route in all.GroupBy(call => call.Route!).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var jobs = route.Where(call => call.Phases.Length > 0).ToArray();
            var missing = route.Where(call => call.Phases.Length == 0).Select(call => call.TotalMs).ToList();
            var without = missing.Count == 0 ? "" : string.Create(CultureInfo.InvariantCulture,
                $", {missing.Count} without phases (not in the figures; median {Median(missing):0} ms from dispatch to end)");
            text.AppendLine(CultureInfo.InvariantCulture, $"  {route.Key}: {jobs.Length} job(s){without}");
            if (jobs.Length == 0)
                continue;
            var total = jobs.Select(job => job.Part("workerMs") ?? job.Phases.Sum(phase => phase.Ms)).ToList();
            Row("worker total", total);
            var open = jobs.Where(job => job.OpenDocuments is not null).Select(job => job.OpenDocuments!.Value).ToList();
            if (open.Count > 0)
                Row("open documents", open);
            foreach (var name in jobs.SelectMany(job => job.Phases.Select(phase => phase.Name)).Distinct()
                .Select(name => (Name: name, Values: jobs.Select(job => job.Phases.Where(phase => phase.Name == name).Sum(phase => phase.Ms)).ToList()))
                .OrderByDescending(phase => phase.Values.Sum()).ThenBy(phase => phase.Name, StringComparer.Ordinal))
                Row(name.Name, name.Values);
        }

        var members = writes.SelectMany(job => job.Members).GroupBy(call => call.Member)
            .Select(group => (Member: group.Key, Count: group.Sum(call => call.Count), Ms: group.Sum(call => call.Ms)))
            .OrderByDescending(member => member.Ms).ThenBy(member => member.Member, StringComparer.Ordinal).Take(MembersShown).ToArray();
        if (members.Length == 0)
            return;
        text.AppendLine();
        text.AppendLine("SolidWorks and Kit members in writes' scripts, by total self time");
        text.AppendLine(CultureInfo.InvariantCulture, $"  {"member",-52} {"calls",8} {"ms",10}");
        foreach (var member in members)
            text.AppendLine(CultureInfo.InvariantCulture, $"  {member.Member,-52} {member.Count,8} {member.Ms,10}");

        void Row(string name, List<long> values)
        {
            var median = Median(values); // sorts
            var p90 = values[(int)Math.Ceiling(values.Count * 0.9) - 1];
            text.AppendLine(CultureInfo.InvariantCulture, $"    {name,-30} {median,9:0} {p90,9}");
        }
    }

    private static double Median(List<long> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2.0;
    }

    /// <summary>One line of the timing log.</summary>
    private sealed record Call(DateTimeOffset Time, string Tool, string? JobTool, string Outcome, long TotalMs, string? JobId,
        Dictionary<string, long> Parts, IReadOnlyList<string> Flags, string? WorkerJobId, bool IsWorkerObservation)
    {
        public string? Route { get; init; }

        public long? OpenDocuments { get; init; }

        public PhaseTiming[] Phases { get; init; } = [];

        public CallTiming[] Members { get; init; } = [];

        public string Label => JobTool is { } jobTool ? $"{Tool} ({jobTool})" : Tool;

        public long? Part(string field) => Parts.TryGetValue(field, out var value) ? value : null;

        /// <summary>Reads a line; null when it is not a timing record (a torn last line, say).</summary>
        public static Call? TryRead(string line, out string? flag, out string? sourceId)
        {
            flag = sourceId = null;
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("kind", out var kind) &&
                    kind.ValueKind == JsonValueKind.String && kind.GetString() == "flag")
                {
                    if (root.TryGetProperty("flag", out var code) && code.ValueKind == JsonValueKind.String)
                        flag = code.GetString();
                    if (root.TryGetProperty("sourceId", out var source) && source.ValueKind == JsonValueKind.String)
                        sourceId = source.GetString();
                    return null;
                }
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String
                    || !root.TryGetProperty("totalMs", out var total) || total.ValueKind != JsonValueKind.Number || !total.TryGetInt64(out var totalMs)
                    || !root.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out var at))
                {
                    return null;
                }
                var outcome = root.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString()! : "?";
                // sw_change delivers another call's result: label it with the job's tool.
                var originatingTool = tool.GetString() is "sw_change" or "servicePoll" &&
                    root.TryGetProperty("jobTool", out var jobTool) && jobTool.ValueKind == JsonValueKind.String
                    ? jobTool.GetString() : null;
                var jobId = root.TryGetProperty("jobId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
                var parts = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var (field, _) in TimingReport.Parts)
                {
                    if (root.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var ms))
                        parts[field] = ms;
                }
                var flags = root.TryGetProperty("flags", out var values) && values.ValueKind == JsonValueKind.Array
                    ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToArray() : [];
                var workerJobId = root.TryGetProperty("workerJobId", out var worker) && worker.ValueKind == JsonValueKind.String
                    ? worker.GetString() : null;
                var workerRow = root.TryGetProperty("isWorkerObservation", out var isWorker) && isWorker.ValueKind == JsonValueKind.True;
                return new Call(at, tool.GetString()!, originatingTool, outcome, totalMs, jobId, parts, flags, workerJobId, workerRow)
                {
                    Route = root.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.String ? route.GetString() : null,
                    OpenDocuments = Number(root, "openDocuments"),
                    Phases = Items(root, "phases", item => Text(item, "name") is { } name && Number(item, "ms") is { } ms
                        ? new PhaseTiming(name, ms) : null),
                    Members = Items(root, "calls", item => Text(item, "member") is { } member && Number(item, "count") is { } count &&
                        Number(item, "ms") is { } ms ? new CallTiming(member, count, ms) : null),
                };
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static T[] Items<T>(JsonElement root, string field, Func<JsonElement, T?> read) where T : class =>
            root.TryGetProperty(field, out var items) && items.ValueKind == JsonValueKind.Array
                ? [.. items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).Select(read).OfType<T>()] : [];

        private static string? Text(JsonElement item, string field) =>
            item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static long? Number(JsonElement item, string field) =>
            item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
                ? number : null;
    }
}
