using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Tools;

/// <summary>
/// The 20,000-character cap of DESIGN.md §10.1 applied to every tool result before it goes to the
/// agent (SPEC/01 §7.1). A result over the cap keeps valid JSON: the rows of a <c>{columns, rows}</c>
/// list (or the elements of a query's array <c>value</c>) are cut to the first ones that fit,
/// <c>truncated: true</c> is set, and <c>fullResultPath</c> names a file with the whole result,
/// rendered for the caller: the one the result already names (the worker's
/// <c>results\&lt;jobId&gt;.json</c>, <c>db_entry</c>'s entry file), else
/// <c>&lt;data root&gt;\results\&lt;id&gt;.json</c> written here. A result with nothing to cut is reduced to
/// its summary and the path. Text results are cut at markdown boundaries by their tools
/// (<see cref="ResultText"/>) and arrive here within the cap. A failure or a change report over the cap keeps every receipt
/// field (its error, IDs, hashes, paths, the document and artifacts, the diagnostic): only its bulk, such as a snippet's
/// returned value or an embedded worker receipt, is left out, largest first, until it fits (issue #18). One that still does
/// not fit is sent with its bulk left out.
/// </summary>
/// <param name="resultsDir">The data root's <c>results</c> folder.</param>
/// <param name="drives">Mapped-drive answers for rendering the path for WSL callers; null treats every drive as fixed.</param>
/// <param name="capCharacters">The cap.</param>
internal sealed class ResultCut(string resultsDir, IPathSystem? drives, int capCharacters = ResultText.MaxResultChars)
{
    /// <summary>A field over this many characters of JSON is bulk, which a report may leave out. Smaller fields are receipt
    /// details (an ID, a hash, a path, a flag) a client may need, and are always kept.</summary>
    internal const int BulkCharacters = 1_000;

    // The results folder, canonical: the files the bridge writes there, and only those, are its own whole results.
    private readonly string _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resultsDir));

    // Fields a report keeps however long they are: what an agent acts on and the protocol a client or the bridge reads back.
    private static readonly HashSet<string> ReceiptFields = new(StringComparer.Ordinal)
    {
        "ok", "summary", "error", "truncated", "fullResultPath", "changeId", "outcome", "stage", "actDispatched",
        "requestedWriteCompleted", "writeContract", "recoveryPolicy", "recoveryGuarantee", "checkpointId", "checkpoint", "planHash",
        "route", "undo", "queueReceipt", "diagnostic", "retainedArtifacts", "verifiedClosedArtifacts", "artifacts", "document",
        "findings", "items", "outputs",
    };

    /// <summary>The result within the cap.</summary>
    /// <param name="result">The whole result.</param>
    /// <param name="fileName">The file name (without extension) for the whole result, when one must be written: the job or call id.</param>
    /// <param name="caller">Who reads the path.</param>
    /// <param name="maxCharacters">Optional smaller cap when separate hint text needs space.</param>
    /// <returns>The result to send: <paramref name="result"/> itself when it fits.</returns>
    public ToolResult Apply(ToolResult result, string fileName, CallerInfo caller, int? maxCharacters = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(caller);
        result = ForCaller(result, caller);
        var cap = Math.Min(maxCharacters ?? capCharacters, capCharacters);
        var whole = result.ToJsonString();
        if (whole.Length <= cap)
            return result;
        if (!result.Ok)
            return LeaveOutBulk(result, whole, fileName, caller, WithinCap(cap), CapText(cap), cutLists: true);

        if (result.FitText is { } fitText)
        {
            var fitted = fitText(cap);
            if (fitted.ToJsonString().Length <= cap)
                return fitted;
        }

        var body = result.ToJson();
        var listKey = body["rows"] is JsonArray ? "rows" : body["value"] is JsonArray ? "value" : null;
        // A change report keeps every receipt field: only its bulk is left out (a list it carries is cut first, below).
        if (listKey is null && body["changeId"] is JsonValue)
            return LeaveOutBulk(result, whole, fileName, caller, WithinCap(cap), CapText(cap), cutLists: true);
        var summary = body["summary"]!.GetValue<string>();
        var fullPath = body["fullResultPath"]?.GetValue<string>() ?? WriteWhole(whole, fileName, caller);
        var fields = body.Where(p => p.Key is not ("ok" or "summary" or "truncated" or "fullResultPath"))
            .Select(p => (p.Key, Value: p.Value?.DeepClone()))
            .ToList();

        if (listKey is not null)
        {
            var items = (JsonArray)body[listKey]!;
            var original = result.OriginalList ?? (summary, items.Count);
            var noun = listKey == "rows" ? "rows" : "items";
            var index = fields.FindIndex(f => f.Key == listKey);
            // Measure with the longest suffix the cut can give, so the final summary always fits.
            var widest = Suffix(items.Count, original.Count, noun);
            var kept = new JsonArray();
            fields[index] = (listKey, kept);
            var size = Build(original.Summary + widest, fields, fullPath).ToJsonString().Length;
            foreach (var item in items)
            {
                var cost = (item?.ToJsonString(ToolResult.WireOptions).Length ?? 4) + (kept.Count > 0 ? 1 : 0);
                if (size + cost > cap)
                    break;
                kept.Add(item?.DeepClone());
                size += cost;
            }
            var cut = Build(original.Summary + Suffix(kept.Count, original.Count, noun), fields, fullPath);
            if (cut.ToJsonString().Length <= cap)
                return cut.WithOriginalCharacters(result.OriginalCharacters ?? whole.Length, original);
        }

        if (body["changeId"] is JsonValue)
            return LeaveOutBulk(result, whole, fileName, caller, WithinCap(cap), CapText(cap), cutLists: true);
        var note = maxCharacters is null
            ? string.Create(CultureInfo.InvariantCulture, $" The result is {whole.Length} characters, over the {cap}-character cap; the whole result is at fullResultPath.")
            : " The inline result was shortened for the hint, and the whole result is at fullResultPath.";
        var originalCharacters = result.OriginalCharacters ?? whole.Length;
        // Keep what the caller acts on, most first: the document observation with the queue receipt, then the observation
        // alone, then only the contributable flag.
        (string Key, JsonNode? Value)[] withObservation = [.. fields.Where(field => field.Key == "contributable" ||
            field is { Key: "observation", Value: JsonObject observation } && observation["stateToken"] is JsonValue)];
        var clipped = Fit(summary, note, [.. withObservation, .. fields.Where(field => field.Key == "queueReceipt")], fullPath, cap)
            ?? Fit(summary, note, withObservation, fullPath, cap)
            ?? Fit(summary, note, [.. fields.Where(field => field.Key == "contributable")], fullPath, cap, lastResort: true)!;
        return clipped.WithOriginalCharacters(originalCharacters);
    }

    /// <summary>
    /// A report to keep durably (a change record's report, interruption or recovery evidence) within the cap: only its bulk is
    /// left out, and the whole report goes to <c>results\&lt;name&gt;.json</c>, named by a Windows <c>fullResultPath</c> that
    /// <see cref="Apply"/> renders for each caller.
    /// </summary>
    /// <param name="report">The whole report.</param>
    /// <param name="fileName">The file name (without extension) for the whole report.</param>
    /// <param name="reserveCharacters">Room to leave in the cap for what is attached when the report is read (a queue receipt).</param>
    /// <returns>The report to keep: <paramref name="report"/> itself when it fits.</returns>
    public ToolResult Bound(ToolResult report, string fileName, int reserveCharacters = 0)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentOutOfRangeException.ThrowIfNegative(reserveCharacters);
        var cap = Math.Max(capCharacters - reserveCharacters, 0);
        var whole = report.ToJsonString();
        // The kept copy is read back as protocol (an undo reads its items, recovery its findings): only bulk may go, no list element.
        return whole.Length <= cap ? report
            : LeaveOutBulk(report, whole, fileName, CallerInfo.Windows, WithinCap(cap), CapText(cap), cutLists: false);
    }

    /// <summary>
    /// A result within a limit its reader sets and measures, such as an app's service frame in bytes: only bulk is left out, then
    /// elements of long receipt lists; if even that is over the limit, only the fields that identify the outcome stay, with its
    /// error message shortened, so the result can always be sent. The whole result is at <c>fullResultPath</c>.
    /// </summary>
    /// <param name="result">The whole result.</param>
    /// <param name="fileName">The file name (without extension) for the whole result, when one must be written.</param>
    /// <param name="caller">Who reads the path.</param>
    /// <param name="fits">Whether a candidate result is within the limit.</param>
    /// <param name="limit">The limit, for the summary (for example "262144-byte service frame").</param>
    /// <returns>The result to send: <paramref name="result"/> itself when it fits.</returns>
    public ToolResult FitWithin(ToolResult result, string fileName, CallerInfo caller, Func<ToolResult, bool> fits, string limit)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(fits);
        result = ForCaller(result, caller);
        if (fits(result))
            return result;
        var whole = result.ToJsonString();
        var fitted = LeaveOutBulk(result, whole, fileName, caller, body => fits(ToolResult.FromPersisted(body, result.Error)), limit,
            cutLists: true);
        if (fits(fitted))
            return fitted;
        var body = fitted.ToJson();
        var path = body["fullResultPath"]?.GetValue<string>() ?? WriteWhole(whole, fileName, caller);
        var minimal = new JsonObject { ["ok"] = result.Ok };
        foreach (var key in IdentityFields.Where(body.ContainsKey))
            minimal[key] = body[key]?.DeepClone();
        minimal["summary"] = Shortened(body["summary"]!.GetValue<string>(), 1_000) + string.Create(CultureInfo.InvariantCulture,
            $" Only the fields that identify the outcome fit the {limit}; the whole result is at fullResultPath.");
        if (body["error"] is JsonObject error)
            minimal["error"] = new JsonObject
            {
                ["code"] = error["code"]?.DeepClone(),
                ["message"] = Shortened(error["message"]?.GetValue<string>() ?? "", 4_000),
            };
        minimal["truncated"] = true;
        minimal["fullResultPath"] = path;
        return ToolResult.FromPersisted(minimal, result.Error).WithOriginalCharacters(result.OriginalCharacters ?? whole.Length);
    }

    // What identifies an outcome when nothing else fits a reader's limit, with the short handoff fields an app reads from it
    // (tools/e3-public-study-capture.py, the variant handoff).
    private static readonly string[] IdentityFields =
    [
        "changeId", "outcome", "stage", "actDispatched", "requestedWriteCompleted", "planHash", "route", "serviceJobId", "studyId",
        "client", "initiatingSession", "manifest", "manifestSha256", "captureSha256", "runFolder", "stepPath", "stepSha256",
    ];

    private static string Shortened(string text, int characters) =>
        text.Length <= characters ? text : text[..(char.IsHighSurrogate(text[characters - 1]) ? characters - 1 : characters)] + "…";

    private static Func<JsonObject, bool> WithinCap(int cap) => body => body.ToJsonString(ToolResult.WireOptions).Length <= cap;

    private static string CapText(int cap) => string.Create(CultureInfo.InvariantCulture, $"{cap}-character cap");

    // The result with its bulk left out, largest first, until it fits. Receipt fields and every field of at most BulkCharacters
    // stay. Bulk inside an embedded object (a worker receipt's returned value or log) is left out rather than the whole object, so
    // the receipt's own fields stay. When the kept fields alone are still over the limit and the result is being sent (cutLists),
    // the receipt lists (findings, items, outputs) keep their first elements that fit, and omittedElements counts the rest; a kept
    // copy never loses list elements. A result that still does not fit is sent so; with nothing to leave out, as it is.
    private ToolResult LeaveOutBulk(ToolResult result, string whole, string fileName, CallerInfo caller, Func<JsonObject, bool> fits,
        string limit, bool cutLists)
    {
        var body = result.ToJson();
        var bulk = Bulk(body, []).OrderByDescending(field => field.Length).Select(field => field.Path).ToArray();
        var lists = cutLists
            ? CutLists.Where(key => body[key] is JsonArray { Count: > 0 })
                .OrderByDescending(key => body[key]!.ToJsonString(ToolResult.WireOptions).Length).ToArray()
            : [];
        if (bulk.Length == 0 && lists.Length == 0)
            return result;

        var summary = body["summary"]!.GetValue<string>();
        var fullPath = body["fullResultPath"]?.GetValue<string>() ?? WriteWhole(whole, fileName, caller);
        JsonObject Candidate(int leftOut, IReadOnlyDictionary<string, int> kept)
        {
            var cut = (JsonObject)body.DeepClone();
            foreach (var path in bulk[..leftOut])
                Remove(cut, path);
            List<string> parts = [];
            if (leftOut > 0)
                parts.Add($"{string.Join(", ", bulk[..leftOut].Select(path => string.Join('.', path)))} {(leftOut == 1 ? "is" : "are")} left out");
            JsonObject? omitted = null;
            foreach (var (key, count) in kept)
            {
                var items = (JsonArray)cut[key]!;
                var total = items.Count;
                cut[key] = new JsonArray([.. items.Take(count).Select(item => item?.DeepClone())]);
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{key} is cut to {count} of {total}"));
                (omitted ??= [])[key] = total - count;
            }
            cut.Remove("truncated");
            cut.Remove("fullResultPath");
            cut.Remove("omittedElements");
            var note = string.Create(CultureInfo.InvariantCulture,
                $" The result is {whole.Length} characters, over the {limit}: {string.Join("; ", parts)}; the whole result is at fullResultPath.");
            cut["summary"] = summary + (fullPath is null
                ? note.Replace("the whole result is at fullResultPath", "the whole result could not be saved", StringComparison.Ordinal)
                : note);
            if (omitted is not null)
                cut["omittedElements"] = omitted;
            cut["truncated"] = true;
            if (fullPath is not null)
                cut["fullResultPath"] = fullPath;
            return cut;
        }
        ToolResult Done(JsonObject cut) =>
            ToolResult.FromPersisted(cut, result.Error).WithOriginalCharacters(result.OriginalCharacters ?? whole.Length);

        for (var leftOut = 1; leftOut <= bulk.Length; leftOut++)
        {
            var candidate = Candidate(leftOut, new Dictionary<string, int>());
            if (fits(candidate) || lists.Length == 0 && leftOut == bulk.Length)
                return Done(candidate);
        }
        // Each list, longest first, keeps as many of its first elements as fit (the most that fit is found by bisection).
        var kept = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in lists)
        {
            int low = 0, high = ((JsonArray)body[key]!).Count - 1;
            kept[key] = 0;
            if (!fits(Candidate(bulk.Length, kept)))
                continue;
            while (low < high)
            {
                var middle = low + (high - low + 1) / 2;
                kept[key] = middle;
                if (fits(Candidate(bulk.Length, kept)))
                    low = middle;
                else
                    high = middle - 1;
            }
            kept[key] = low;
            return Done(Candidate(bulk.Length, kept));
        }
        // Even empty lists would not fit (an error alone over the limit): keep every element.
        return Done(Candidate(bulk.Length, new Dictionary<string, int>()));
    }

    // The receipt lists a sent result may shorten, keeping their first elements, when its kept fields alone are over the limit.
    private static readonly string[] CutLists = ["findings", "items", "outputs"];

    // The bulk fields of an object, by path: a large embedded object with bulk of its own gives that bulk instead.
    private static IEnumerable<(string[] Path, int Length)> Bulk(JsonObject body, string[] prefix)
    {
        foreach (var (key, value) in body)
        {
            var length = value?.ToJsonString(ToolResult.WireOptions).Length ?? 4;
            if (ReceiptFields.Contains(key) || length <= BulkCharacters)
                continue;
            var inner = value is JsonObject embedded ? Bulk(embedded, [.. prefix, key]).ToArray() : [];
            if (inner.Length > 0)
            {
                foreach (var field in inner)
                    yield return field;
            }
            else
                yield return ([.. prefix, key], length);
        }
    }

    private static void Remove(JsonObject body, string[] path)
    {
        var owner = body;
        foreach (var key in path[..^1])
            owner = (JsonObject)owner[key]!;
        owner.Remove(path[^1]);
    }

    // A kept report names its whole result, and the evidence it embeds names theirs, by Windows path, since any caller reads it:
    // render each such path for this caller. Only a path to a file in this bridge's results folder is the bridge's own; any other
    // fullResultPath value (one a snippet returned, say) is the caller's data and is left exactly as it is.
    private ToolResult ForCaller(ToolResult result, CallerInfo caller)
    {
        if (caller.Kind == CallerPlatform.Windows || !NamesResultFile(result.ToJson()))
            return result;
        return result.Edit(body => RenderPaths(body, caller));
    }

    private bool NamesResultFile(JsonNode? node) => node switch
    {
        JsonObject body => body.Any(field => field.Key == "fullResultPath" && IsResultFile(field.Value) || NamesResultFile(field.Value)),
        JsonArray items => items.Any(NamesResultFile),
        _ => false,
    };

    // A file directly in the results folder, named exactly as the bridge writes it: no relative segments, separators or
    // prefixes a canonical path would change.
    private bool IsResultFile(JsonNode? value)
    {
        if (value is not JsonValue text || !text.TryGetValue<string>(out var path) || !Path.IsPathFullyQualified(path))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal) &&
                string.Equals(Path.GetDirectoryName(path), _folder, StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void RenderPaths(JsonNode? node, CallerInfo caller)
    {
        if (node is JsonArray items)
        {
            foreach (var item in items)
                RenderPaths(item, caller);
            return;
        }
        if (node is not JsonObject body)
            return;
        foreach (var key in body.Select(field => field.Key).ToArray())
        {
            if (key == "fullResultPath" && IsResultFile(body[key]))
            {
                try { body[key] = PathTranslator.ToCaller(body[key]!.GetValue<string>(), caller, drives); }
                catch (PathFormatException) { }
            }
            else
                RenderPaths(body[key], caller);
        }
    }

    // The summary and note with these fields, the summary shortened when it alone breaks the cap. Null when even the
    // note does not fit beside the fields, except as the last resort, which returns the note alone.
    private static ToolResult? Fit(string summary, string note, (string Key, JsonNode? Value)[] fields, string? fullPath, int cap,
        bool lastResort = false)
    {
        var whole = Build(summary + note, fields, fullPath);
        if (whole.ToJsonString().Length <= cap)
            return whole;
        // Summary-only payloads can be larger than the cap by themselves.
        var clipped = Build(note.TrimStart(), fields, fullPath);
        if (!lastResort && clipped.ToJsonString().Length > cap)
            return null;
        var low = 0;
        var high = summary.Length;
        while (low < high)
        {
            var take = low + (high - low + 1) / 2;
            var candidate = Build(summary[..take].TrimEnd() + "…" + note, fields, fullPath);
            if (candidate.ToJsonString().Length <= cap)
            {
                clipped = candidate;
                low = take;
            }
            else
                high = take - 1;
        }
        return clipped;
    }

    private static string Suffix(int kept, int total, string noun) =>
        string.Create(CultureInfo.InvariantCulture, $" Cut to {kept} of {total} {noun} (the 20,000-character cap); the whole result is at fullResultPath.");

    // Without a path (the whole result could not be saved) the result is still cut, and says so.
    private static ToolResult Build(string summary, IEnumerable<(string Key, JsonNode? Value)> fields, string? fullPath) =>
        ToolResult.Success(
            fullPath is null ? summary.Replace("the whole result is at fullResultPath", "the whole result could not be saved", StringComparison.Ordinal) : summary,
            [.. fields.Select(f => (f.Key, f.Value?.DeepClone())), ("truncated", true), .. fullPath is null ? [] : new[] { ("fullResultPath", (JsonNode?)fullPath) }]);

    // One writer per results file at a time: an sw_change poll and the bridge taking the same job's result may write it together.
    private static readonly Lock[] FileGates = [.. Enumerable.Range(0, 64).Select(_ => new Lock())];

    private string? WriteWhole(string json, string fileName, CallerInfo caller)
    {
        var path = Path.Combine(_folder, fileName + ".json");
        var bytes = Encoding.UTF8.GetBytes(json);
        lock (FileGates[(StringComparer.OrdinalIgnoreCase.GetHashCode(path) & int.MaxValue) % FileGates.Length])
        {
            try
            {
                // A result read again (a polled change, a reconnected app) is not written again; a new one replaces the file
                // atomically, so a reader never sees part of it.
                if (!Unchanged(path, bytes))
                    AtomicFile.Write(path, bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning($"SwAgent.Bridge could not write {path}: {ex.Message}");
                return null;
            }
        }
        return PathTranslator.ToCaller(path, caller, drives);
    }

    private static bool Unchanged(string path, byte[] bytes)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length == bytes.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // a reader outside the bridge holds it: replace it
        }
    }
}
