using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Errors;

namespace SwAgent.Bridge.Tools;

/// <summary>
/// A tool's result in the DESIGN.md §10.1 shape: a JSON object with <c>ok</c> and a one-line
/// <c>summary</c> followed by the tool's fields, or <c>ok:false</c>, a one-line <c>summary</c> and
/// <c>error {code, message}</c>.
/// A list is <c>{columns, rows}</c> at the top level of the result (<see cref="List"/>), so the
/// bridge's generic 20,000-character cut can drop rows from any list result. Immutable: the JSON is
/// copied out by <see cref="ToJson"/>.
/// </summary>
internal sealed class ToolResult
{
    /// <summary>How results are written for the client; the cut measures with the same options.</summary>
    internal static readonly JsonSerializerOptions WireOptions = ResultJson.Options;

    private readonly JsonObject _body;

    private ToolResult(JsonObject body, ErrorCode? error)
    {
        _body = body;
        Error = error;
    }

    /// <summary>Whether the call succeeded.</summary>
    public bool Ok => Error is null;

    /// <summary>The error code of a failed call; null on success.</summary>
    public ErrorCode? Error { get; }

    internal int? OriginalCharacters { get; private init; }
    internal (string Summary, int Count)? OriginalList { get; private init; }
    internal Func<int, ToolResult>? FitText { get; private init; }

    internal ToolResult WithOriginalCharacters(int count, (string Summary, int Count)? list = null) =>
        new(_body, Error) { OriginalCharacters = count, OriginalList = list ?? OriginalList, FitText = FitText };

    internal ToolResult WithTextFit(int originalCharacters, Func<int, ToolResult> fit) =>
        new(_body, Error) { OriginalCharacters = originalCharacters, FitText = fit };

    /// <summary>A copy of the result object.</summary>
    /// <returns>The JSON object.</returns>
    public JsonObject ToJson() => (JsonObject)_body.DeepClone();

    /// <summary>The result as compact JSON text.</summary>
    /// <returns>The JSON text.</returns>
    public string ToJsonString() => _body.ToJsonString(WireOptions);

    /// <inheritdoc/>
    public override string ToString() => ToJsonString();

    internal static ToolResult FromPersisted(JsonObject report, ErrorCode? error) =>
        new((JsonObject)report.DeepClone(), error);

    /// <summary>Whether the result has a top-level field.</summary>
    internal bool Has(string name) => _body.ContainsKey(name);

    /// <summary>A copy edited in place, keeping the cut's bookkeeping.</summary>
    internal ToolResult Edit(Action<JsonObject> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var body = ToJson();
        edit(body);
        // A later refit starts from the unedited result: apply the same edit to it.
        var fit = FitText;
        return new ToolResult(body, Error)
        {
            OriginalCharacters = OriginalCharacters, OriginalList = OriginalList,
            FitText = fit is null ? null : characters => fit(characters).Edit(edit),
        };
    }

    internal ToolResult WithField(string name, JsonNode value)
    {
        var body = ToJson();
        body.Add(name, value);
        return new ToolResult(body, Error) { OriginalCharacters = OriginalCharacters, OriginalList = OriginalList };
    }

    /// <summary>A success: <c>{ok: true, summary, …fields}</c>.</summary>
    /// <param name="summary">One line saying what the result holds.</param>
    /// <param name="fields">The tool's fields, in order, as (name, value); names must not be <c>ok</c>, <c>summary</c> or <c>error</c>.</param>
    /// <returns>The result.</returns>
    public static ToolResult Success(string summary, params IEnumerable<(string Name, JsonNode? Value)> fields)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);
        if (summary.AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new ArgumentException("A summary is one line.", nameof(summary));
        var body = new JsonObject { ["ok"] = true, ["summary"] = summary };
        foreach (var (name, value) in fields)
        {
            if (name is "ok" or "summary" or "error")
                throw new ArgumentException($"'{name}' is reserved in a tool result.", nameof(fields));
            body.Add(name, value);
        }
        return new ToolResult(body, null);
    }

    /// <summary>A list result: <c>{ok: true, summary, …fields, columns, rows}</c>.</summary>
    /// <param name="summary">One line saying what the list holds.</param>
    /// <param name="columns">The column names.</param>
    /// <param name="rows">The rows; each has one value per column.</param>
    /// <param name="fields">Fields to place before the columns, as (name, value).</param>
    /// <returns>The result.</returns>
    public static ToolResult List(
        string summary,
        IReadOnlyList<string> columns,
        IEnumerable<JsonNode?[]> rows,
        params IEnumerable<(string Name, JsonNode? Value)> fields)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        var rowArray = new JsonArray();
        foreach (var row in rows)
        {
            if (row.Length != columns.Count)
                throw new ArgumentException($"A row has {row.Length} values for {columns.Count} columns.", nameof(rows));
            rowArray.Add(new JsonArray(row));
        }
        var columnArray = new JsonArray([.. columns.Select(c => (JsonNode?)JsonValue.Create(c))]);
        return Success(summary, [.. fields, ("columns", columnArray), ("rows", rowArray)]);
    }

    /// <summary>A failure: <c>{ok: false, summary, error: {code, message}}</c>.</summary>
    /// <param name="code">The DESIGN.md §10.5 code.</param>
    /// <param name="message">What went wrong and what to do, for the agent.</param>
    /// <param name="summary">One line; by default the code and the message's first line.</param>
    /// <returns>The result.</returns>
    public static ToolResult Failure(ErrorCode code, string message, string? summary = null) =>
        Failure(code, message, [], summary);

    /// <summary>A failure whose error carries more than code and message: <c>{ok: false, summary, error: {code, message, …details}}</c>.</summary>
    /// <param name="code">The DESIGN.md §10.5 code.</param>
    /// <param name="message">What went wrong and what to do, for the agent.</param>
    /// <param name="details">More error fields, in order, such as <c>what</c> and <c>since</c> of <c>sw_busy</c>; names must not be <c>code</c> or <c>message</c>.</param>
    /// <param name="summary">One line; by default the code and the message's first line.</param>
    /// <returns>The result.</returns>
    public static ToolResult Failure(ErrorCode code, string message, IReadOnlyList<(string Name, JsonNode? Value)> details, string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (summary is null)
        {
            var firstLine = message.AsSpan().Trim();
            var lineEnd = firstLine.IndexOfAny('\r', '\n');
            if (lineEnd >= 0)
                firstLine = firstLine[..lineEnd].TrimEnd();
            summary = $"{code.ToWire()}: {firstLine}";
        }
        else if (string.IsNullOrWhiteSpace(summary) || summary.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("A summary is one non-empty line.", nameof(summary));
        }
        var error = new JsonObject { ["code"] = code.ToWire(), ["message"] = message };
        foreach (var (name, value) in details)
        {
            if (name is "code" or "message")
                throw new ArgumentException($"'{name}' is reserved in an error.", nameof(details));
            error.Add(name, value);
        }
        var body = new JsonObject
        {
            ["ok"] = false,
            ["summary"] = summary,
            ["error"] = error,
        };
        return new ToolResult(body, code);
    }
}
