using System.Buffers;
using System.Text;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Errors;

namespace SwAgent.Shim;

/// <summary>What the shim knows when it answers a line itself.</summary>
/// <param name="ProtocolVersion">The version the shim answered the client's <c>initialize</c> with; null before it.</param>
/// <param name="Unavailable">What a tool call gets now.</param>
internal sealed record LocalState(string? ProtocolVersion, BridgeUnavailable Unavailable);

/// <summary>The shim's own answer to a line.</summary>
/// <param name="Answer">The answer line (UTF-8 JSON, no newline), or null when none is due.</param>
/// <param name="Negotiated">The protocol version, when the line was the client's <c>initialize</c>.</param>
internal readonly record struct LocalAnswer(byte[]? Answer, string? Negotiated = null);

/// <summary>
/// The lines the shim answers itself (SPEC/02 §10.2, §10.3; SPEC/01 §11): newline-delimited JSON-RPC 2.0 (batches
/// only when 2025-03-26, the one version that has them, is negotiated). Before the client's <c>initialize</c>:
/// <c>ping</c> → <c>{}</c>, <c>server/discover</c> → -32601, any other request → -32600 "send initialize first",
/// notifications dropped. <c>initialize</c> is answered at once with the negotiated version, the constant
/// capabilities <c>{"tools": {"listChanged": true}}</c>, and <c>serverInfo</c> and <c>instructions</c> from the
/// <see cref="ShimCatalog"/>. With no bridge: <c>tools/list</c> from the catalog, <c>tools/call</c> with the current
/// <see cref="BridgeUnavailable"/> answer, other methods -32601.
/// </summary>
/// <remarks>
/// Written by hand rather than on the MCP C# SDK: these few fixed answers do not need the SDK's session
/// machinery, hosting and dependencies, which would cost start-up time and size in the Native AOT shim. JSON is
/// read with <see cref="JsonDocument"/> and written with <see cref="Utf8JsonWriter"/>, which need no reflection.
/// </remarks>
/// <param name="catalog">What <c>initialize</c> and <c>tools/list</c> answer with.</param>
internal sealed class LocalServer(ShimCatalog catalog)
{
    /// <summary>The longest line read, in bytes, either way; a longer line from the client is answered with -32600.</summary>
    public const int MaxLineBytes = 16 * 1024 * 1024;

    /// <summary>The one protocol version with JSON-RPC batches (added in 2025-03-26, removed in 2025-06-18).</summary>
    public const string BatchProtocolVersion = "2025-03-26";

    /// <summary>JSON-RPC: the line is not JSON.</summary>
    public const int ParseError = -32700;

    /// <summary>JSON-RPC: the JSON is not a request.</summary>
    public const int InvalidRequest = -32600;

    /// <summary>JSON-RPC: no such method.</summary>
    public const int MethodNotFound = -32601;

    /// <summary>JSON-RPC: the parameters are wrong.</summary>
    public const int InvalidParams = -32602;

    /// <summary>JSON-RPC: an internal error (a request that was in flight when the bridge went away).</summary>
    public const int InternalError = -32603;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // As every tool result is written (ResultJson): readable non-ASCII and <, >, &, ' as they are.
        Encoder = ResultJson.Options.Encoder,
    };

    /// <summary>What <c>initialize</c> and <c>tools/list</c> answer with.</summary>
    public ShimCatalog Catalog { get; } = catalog ?? throw new ArgumentNullException(nameof(catalog));

    /// <summary>Whether a negotiated version has JSON-RPC batches.</summary>
    /// <param name="protocolVersion">The negotiated version.</param>
    /// <returns>True for 2025-03-26 only.</returns>
    public static bool BatchesAllowed(string? protocolVersion) => protocolVersion == BatchProtocolVersion;

    /// <summary>Answers one line: a message, or (once 2025-03-26 is negotiated) a batch of them.</summary>
    /// <param name="line">One line of the stream, without its newline.</param>
    /// <param name="state">What the shim knows now.</param>
    /// <returns>The answer.</returns>
    public LocalAnswer Handle(ReadOnlySpan<byte> line, LocalState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (line.Trim(" \t\r"u8).IsEmpty)
            return default;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line.ToArray());
        }
        catch (JsonException)
        {
            return new(Error(null, ParseError, "The message is not JSON."));
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                return HandleMessage(root, inBatch: false, state);
            if (!BatchesAllowed(state.ProtocolVersion))
                return new(Error(null, InvalidRequest, $"Batches are not supported in protocol version {state.ProtocolVersion ?? "(not initialized)"}; only {BatchProtocolVersion} has them."));
            if (root.GetArrayLength() == 0)
                return new(Error(null, InvalidRequest, "The batch is empty."));
            return new(HandleBatch(root, state));
        }
    }

    /// <summary>The answer to an overlong line (SPEC/02 §10.1).</summary>
    /// <returns>A -32600 error with a null id.</returns>
    public static byte[] Overlong() => Error(null, InvalidRequest, $"The message is longer than {MaxLineBytes} bytes.");

    /// <summary>A tool call's failure: a <c>CallToolResult</c> with <c>isError</c> and the DESIGN.md §10.1 failure text.</summary>
    /// <param name="id">The call's id, as JSON.</param>
    /// <param name="why">What to answer.</param>
    /// <returns>The response line.</returns>
    public static byte[] ToolFailure(string id, BridgeUnavailable why)
    {
        ArgumentNullException.ThrowIfNull(why);
        var text = FailureText(why);
        return Result(id, w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("content");
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", text);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteBoolean("isError", true);
            w.WriteEndObject();
        });
    }

    /// <summary>The text of a tool call's failure: <c>{ok: false, summary, error: {code, message}}</c>.</summary>
    /// <param name="why">What to answer.</param>
    /// <returns>The JSON text.</returns>
    internal static string FailureText(BridgeUnavailable why)
    {
        ArgumentNullException.ThrowIfNull(why);
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            var code = why.Code.ToWire();
            w.WriteStartObject();
            w.WriteBoolean("ok", false);
            w.WriteString("summary", $"{code}: {why.Summary}");
            w.WriteStartObject("error");
            w.WriteString("code", code);
            w.WriteString("message", why.Message);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>A JSON-RPC error.</summary>
    /// <param name="id">The request's id as JSON; null writes <c>null</c> (its id could not be read).</param>
    /// <param name="code">The JSON-RPC code.</param>
    /// <param name="message">The message.</param>
    /// <param name="dataCode">An SW-Agent error code for <c>error.data.code</c>, or null.</param>
    /// <returns>The response line.</returns>
    public static byte[] Error(string? id, int code, string message, string? dataCode = null) =>
        Envelope(id, w =>
        {
            w.WriteStartObject("error");
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            if (dataCode is not null)
            {
                w.WriteStartObject("data");
                w.WriteString("code", dataCode);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        });

    /// <summary><c>notifications/tools/list_changed</c>, sent to the client after each connect (SPEC/02 §10.2).</summary>
    /// <returns>The notification line.</returns>
    public static byte[] ListChanged()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteString("method", "notifications/tools/list_changed");
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The <c>initialize</c> result.</summary>
    /// <param name="id">The request's id, as JSON.</param>
    /// <param name="protocolVersion">The negotiated version.</param>
    /// <returns>The response line.</returns>
    public byte[] InitializeResult(string id, string protocolVersion) => Result(id, w =>
    {
        w.WriteStartObject();
        w.WriteString("protocolVersion", protocolVersion);
        w.WriteStartObject("capabilities");
        w.WriteStartObject("tools");
        w.WriteBoolean("listChanged", true);
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteStartObject("serverInfo");
        w.WriteString("name", Catalog.ServerName);
        w.WriteString("version", Catalog.ServerVersion);
        w.WriteEndObject();
        w.WriteString("instructions", Catalog.Instructions);
        w.WriteEndObject();
    });

    /// <summary>The version to answer an <c>initialize</c> request with (its <c>params.protocolVersion</c>, negotiated).</summary>
    /// <param name="parameters">The request's params.</param>
    /// <returns>The version.</returns>
    public static string Negotiate(JsonElement parameters)
    {
        string? requested = null;
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("protocolVersion", out var asked)
            && asked.ValueKind == JsonValueKind.String)
            requested = Text(asked);
        return McpProtocolVersions.Negotiate(requested);
    }

    /// <summary>Answers each message of a batch; the answers form one array, or nothing when none is due.</summary>
    private byte[]? HandleBatch(JsonElement batch, LocalState state)
    {
        var answers = new List<byte[]>();
        foreach (var message in batch.EnumerateArray())
        {
            if (HandleMessage(message, inBatch: true, state).Answer is { } answer)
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

    private LocalAnswer HandleMessage(JsonElement message, bool inBatch, LocalState state)
    {
        if (message.ValueKind != JsonValueKind.Object)
            return new(Error(null, InvalidRequest, "A message is a JSON object."));

        var hasId = message.TryGetProperty("id", out var idElement);
        if (hasId && idElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            return new(Error(null, InvalidRequest, "The id must be a string or a number."));
        if (hasId && idElement.ValueKind == JsonValueKind.String && Text(idElement) is null)
            return new(Error(null, InvalidRequest, "The id is not valid text (a lone surrogate escape)."));
        var id = hasId ? idElement.GetRawText() : null;

        if (!message.TryGetProperty("method", out var methodElement))
        {
            // A response to a server request: the shim sends none of its own, so there is nothing to match.
            if (message.TryGetProperty("result", out _) || message.TryGetProperty("error", out _))
                return default;
            return new(Error(id, InvalidRequest, "The message has no method."));
        }
        if (methodElement.ValueKind != JsonValueKind.String)
            return hasId ? new(Error(id, InvalidRequest, "The method must be a string.")) : default;
        if (id is null)
            return default; // A notification: none needs an answer here.
        if (!message.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String || !version.ValueEquals("2.0"))
            return new(Error(id, InvalidRequest, "The message is not JSON-RPC 2.0."));

        message.TryGetProperty("params", out var parameters);
        if (Text(methodElement) is not { } method)
            return new(Error(id, InvalidRequest, "The method is not valid text (a lone surrogate escape)."));
        var initialized = state.ProtocolVersion is not null;
        switch (method)
        {
            case "initialize" when inBatch:
                return new(Error(id, InvalidRequest, "initialize must not be part of a batch."));
            case "initialize" when initialized:
                return new(Error(id, InvalidRequest, "initialize was already answered in this session."));
            case "initialize":
                var negotiated = Negotiate(parameters);
                return new(InitializeResult(id, negotiated), negotiated);
            case "ping":
                return new(Result(id, static w =>
                {
                    w.WriteStartObject();
                    w.WriteEndObject();
                }));
            case "server/discover":
                // MCP 2026-07-28 has no initialize; SW-Agent sessions always use it (SPEC/02 §10.2).
                return new(Error(id, MethodNotFound, "Method not found: server/discover. SW-Agent speaks MCP through initialize."));
            case var _ when !initialized:
                return new(Error(id, InvalidRequest, $"Send initialize first ({method} came before it)."));
            case "tools/list":
                return new(Result(id, w => Catalog.Tools.ListResult.WriteTo(w)));
            case "tools/call":
                return new(CallTool(id, parameters, state.Unavailable));
            default:
                return new(Error(id, MethodNotFound, $"Method not found: {method}. SW-Agent is not available, and this session answers only initialize, ping, tools/list and tools/call."));
        }
    }

    private static byte[] CallTool(string id, JsonElement parameters, BridgeUnavailable why)
    {
        // No check against the catalog: Debug tools a bridge serves are not in it, and every call gets the same answer.
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String)
            return Error(id, InvalidParams, "tools/call needs params.name, a tool name.");
        if (Text(nameElement) is null)
            return Error(id, InvalidParams, "params.name is not valid text (a lone surrogate escape).");
        return ToolFailure(id, why);
    }

    /// <summary>A JSON string's text, or null when it cannot be decoded (an escaped lone surrogate).</summary>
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

    private static byte[] Result(string id, Action<Utf8JsonWriter> writeResult) =>
        Envelope(id, w =>
        {
            w.WritePropertyName("result");
            writeResult(w);
        });

    private static byte[] Envelope(string? id, Action<Utf8JsonWriter> writeBody)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            if (id is null)
                w.WriteNullValue();
            else
                w.WriteRawValue(id, skipInputValidation: false);
            writeBody(w);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }
}
