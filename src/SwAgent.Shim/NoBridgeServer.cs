using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using SwAgent.Core.Errors;

namespace SwAgent.Shim;

/// <summary>
/// The shim's own minimal MCP server for a session with no bridge (SPEC/01 §11): newline-delimited
/// JSON-RPC 2.0 on stdio (batches only when 2025-03-26, the one version that has them, is negotiated). <c>initialize</c> negotiates the version and says SW-Agent is not
/// available; <c>ping</c> answers <c>{}</c>; <c>tools/list</c> answers the embedded list;
/// <c>tools/call</c> answers every listed tool with <c>bridge_unavailable</c>; notifications and
/// responses are ignored; any other method is -32601.
/// </summary>
/// <remarks>
/// Written by hand rather than on the MCP C# SDK: this mode serves a fixed list and one fixed
/// answer, and the relay mode beside it must not parse at all, so the SDK's session machinery,
/// hosting and dependencies would buy nothing here and cost start-up time and binary size in the
/// Native AOT shim. JSON is read with <see cref="JsonDocument"/> and written with
/// <see cref="Utf8JsonWriter"/>, which need no reflection.
/// </remarks>
internal sealed class NoBridgeServer
{
    /// <summary>The longest request line read, in bytes; longer lines are answered with -32600.</summary>
    public const int MaxLineBytes = 16 * 1024 * 1024;

    /// <summary>The server name in <c>serverInfo</c>.</summary>
    public const string ServerName = "sw-agent";

    /// <summary>The one protocol version with JSON-RPC batches (added in 2025-03-26, removed in 2025-06-18).</summary>
    public const string BatchProtocolVersion = "2025-03-26";

    /// <summary>JSON-RPC: the line is not JSON.</summary>
    public const int ParseError = -32700;

    /// <summary>JSON-RPC: the JSON is not a request.</summary>
    public const int InvalidRequest = -32600;

    /// <summary>JSON-RPC: no such method.</summary>
    public const int MethodNotFound = -32601;

    /// <summary>JSON-RPC: the parameters are wrong (MCP uses it for an unknown tool too).</summary>
    public const int InvalidParams = -32602;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // Answers go to an MCP client, never into HTML: keep non-ASCII text and <, >, &, ' as they are.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly byte[] Newline = [(byte)'\n'];

    private readonly ToolCatalog _tools;
    private readonly BridgeUnavailable _why;
    private readonly string _version;
    private readonly string _failureText;
    private string? _protocolVersion;

    /// <summary>A server answering from a tool list, for a session with no bridge.</summary>
    /// <param name="tools">The embedded tool list.</param>
    /// <param name="why">Why there is no bridge.</param>
    /// <param name="version">The shim's version, for <c>serverInfo</c>.</param>
    public NoBridgeServer(ToolCatalog tools, BridgeUnavailable why, string version)
    {
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _why = why ?? throw new ArgumentNullException(nameof(why));
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _version = version;
        _failureText = FailureText(why);
    }

    /// <summary>Answers requests until the input ends.</summary>
    /// <param name="input">The agent's requests (stdin).</param>
    /// <param name="output">The answers (stdout).</param>
    /// <param name="cancellationToken">Stops the server.</param>
    /// <returns>A task that completes when the input ends, or either stream breaks (the agent is gone).</returns>
    public async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        try
        {
            await ServeAsync(input, output, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // A broken stdin or stdout: the agent has gone, which ends the session as a close does.
        }
    }

    private async Task ServeAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        var lines = new LineReader(input, MaxLineBytes);
        while (true)
        {
            var read = await lines.ReadAsync(cancellationToken).ConfigureAwait(false);
            var answer = read.Kind switch
            {
                LineKind.End => null,
                LineKind.Overlong => Error(default, InvalidRequest, $"The message is longer than {MaxLineBytes} bytes."),
                _ => Handle(read.Bytes),
            };
            if (read.Kind == LineKind.End)
                return;
            if (answer is null)
                continue;
            await output.WriteAsync(answer, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(Newline, cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Answers one line: a message, or (once 2025-03-26 is negotiated) a batch of them.</summary>
    /// <param name="line">One line of the stream: a JSON-RPC message or batch.</param>
    /// <returns>The answer as UTF-8 JSON (one line, no newline), or null for a line that gets none.</returns>
    public byte[]? Handle(ReadOnlySpan<byte> line)
    {
        if (line.Trim(" \t\r"u8).IsEmpty)
            return null;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line.ToArray());
        }
        catch (JsonException)
        {
            return Error(default, ParseError, "The message is not JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                return HandleMessage(root, inBatch: false);
            if (!BatchesAllowed)
                return Error(default, InvalidRequest, $"Batches are not supported in protocol version {_protocolVersion ?? "(not initialized)"}; only {BatchProtocolVersion} has them.");
            if (root.GetArrayLength() == 0)
                return Error(default, InvalidRequest, "The batch is empty.");
            return HandleBatch(root);
        }
    }

    /// <summary>Whether the negotiated protocol version has JSON-RPC batches (only 2025-03-26 does).</summary>
    private bool BatchesAllowed => _protocolVersion == BatchProtocolVersion;

    /// <summary>Answers each message of a batch; the answers form one array, or nothing when none is due.</summary>
    private byte[]? HandleBatch(JsonElement batch)
    {
        var answers = new List<byte[]>();
        foreach (var message in batch.EnumerateArray())
        {
            if (HandleMessage(message, inBatch: true) is { } answer)
                answers.Add(answer);
        }
        if (answers.Count == 0)
            return null;

        using var joined = new MemoryStream();
        joined.WriteByte((byte)'[');
        for (var i = 0; i < answers.Count; i++)
        {
            if (i > 0)
                joined.WriteByte((byte)',');
            joined.Write(answers[i]);
        }
        joined.WriteByte((byte)']');
        return joined.ToArray();
    }

    private byte[]? HandleMessage(JsonElement message, bool inBatch)
    {
        if (message.ValueKind != JsonValueKind.Object)
            return Error(default, InvalidRequest, "A message is a JSON object.");

        var hasId = message.TryGetProperty("id", out var id);
        if (hasId && id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            return Error(default, InvalidRequest, "The id must be a string or a number.");
        if (hasId && id.ValueKind == JsonValueKind.String && Text(id) is null)
            return Error(default, InvalidRequest, "The id is not valid text (a lone surrogate escape).");

        if (!message.TryGetProperty("method", out var methodElement))
        {
            // A response to a server request: this server sends none, so there is nothing to match.
            if (message.TryGetProperty("result", out _) || message.TryGetProperty("error", out _))
                return null;
            return Error(id, InvalidRequest, "The message has no method.");
        }
        if (methodElement.ValueKind != JsonValueKind.String)
            return hasId ? Error(id, InvalidRequest, "The method must be a string.") : null;
        if (!hasId)
            return null; // A notification: none needs an answer here.
        if (!message.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String || !version.ValueEquals("2.0"))
            return Error(id, InvalidRequest, "The message is not JSON-RPC 2.0.");

        message.TryGetProperty("params", out var parameters);
        if (Text(methodElement) is not { } method)
            return Error(id, InvalidRequest, "The method is not valid text (a lone surrogate escape).");
        if (inBatch && method == "initialize")
            return Error(id, InvalidRequest, "initialize must not be part of a batch.");
        return method switch
        {
            "initialize" => Initialize(id, parameters),
            "ping" => Result(id, static w =>
            {
                w.WriteStartObject();
                w.WriteEndObject();
            }),
            "tools/list" => Result(id, w => _tools.ListResult.WriteTo(w)),
            "tools/call" => CallTool(id, parameters),
            _ => Error(id, MethodNotFound, $"Method not found: {method}. SW-Agent is not available, and this session answers only initialize, ping, tools/list and tools/call."),
        };
    }

    /// <summary>The text of every tool call's result: the DESIGN.md §10.1 failure shape, <c>{ok: false, summary, error: {code, message}}</c>.</summary>
    /// <param name="why">Why there is no bridge.</param>
    /// <returns>The JSON text.</returns>
    internal static string FailureText(BridgeUnavailable why)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            var code = ErrorCode.BridgeUnavailable.ToWire();
            w.WriteStartObject();
            w.WriteBoolean("ok", false);
            w.WriteString("summary", $"{code}: {why.Summary}");
            w.WriteStartObject("error");
            w.WriteString("code", code);
            w.WriteString("message", why.Message);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>A JSON string's text, or null when it cannot be decoded (a lone surrogate escape such as <c>\ud800</c>).</summary>
    private static string? Text(JsonElement value)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private byte[] Initialize(JsonElement id, JsonElement parameters)
    {
        string? requested = null;
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("protocolVersion", out var asked)
            && asked.ValueKind == JsonValueKind.String)
            requested = Text(asked);
        var protocolVersion = McpProtocolVersions.Negotiate(requested);
        _protocolVersion = protocolVersion;

        return Result(id, w =>
        {
            w.WriteStartObject();
            w.WriteString("protocolVersion", protocolVersion);
            w.WriteStartObject("capabilities");
            w.WriteStartObject("tools");
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteStartObject("serverInfo");
            w.WriteString("name", ServerName);
            w.WriteString("version", _version);
            w.WriteEndObject();
            w.WriteString("instructions", _why.Instructions);
            w.WriteEndObject();
        });
    }

    private byte[] CallTool(JsonElement id, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String)
            return Error(id, InvalidParams, "tools/call needs params.name, a tool name.");
        if (Text(nameElement) is not { } name)
            return Error(id, InvalidParams, "params.name is not valid text (a lone surrogate escape).");
        if (!_tools.Contains(name))
            return Error(id, InvalidParams, $"Unknown tool: {name}.");

        return Result(id, w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("content");
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", _failureText);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteBoolean("isError", true);
            w.WriteEndObject();
        });
    }

    private static byte[] Result(JsonElement id, Action<Utf8JsonWriter> writeResult) =>
        Envelope(id, w =>
        {
            w.WritePropertyName("result");
            writeResult(w);
        });

    /// <summary>A JSON-RPC error; <paramref name="id"/> is <c>null</c> on the wire when it is undefined (the request's id could not be read).</summary>
    private static byte[] Error(JsonElement id, int code, string message) =>
        Envelope(id, w =>
        {
            w.WriteStartObject("error");
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            w.WriteEndObject();
        });

    private static byte[] Envelope(JsonElement id, Action<Utf8JsonWriter> writeBody)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            if (id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                id.WriteTo(w);
            else
                w.WriteNullValue();
            writeBody(w);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }
}
