using System.Text;
using System.Text.Json;

namespace SwAgent.Shim;

/// <summary>What one JSON-RPC message is, judged from its top level only.</summary>
internal enum MessageKind
{
    /// <summary>A method and a usable id: an answer is due.</summary>
    Request,

    /// <summary>A method and no id.</summary>
    Notification,

    /// <summary>No method, a <c>result</c> or an <c>error</c>: the answer to a request.</summary>
    Response,

    /// <summary>Anything else (not an object, an id that is neither a string nor a number, …).</summary>
    Invalid,
}

/// <summary>A JSON-RPC id: <see cref="Key"/> to match a response with its request, <see cref="Json"/> to write it back exactly as it came.</summary>
/// <param name="Key">The id's identity: <c>n:</c> and the number's text, or <c>s:</c> and the string's value.</param>
/// <param name="Json">The id as JSON, exactly as it was sent (a number's text, or a string token with its quotes and escapes).</param>
internal sealed record McpId(string Key, string Json)
{
    /// <summary>A string id.</summary>
    /// <param name="value">The id.</param>
    /// <returns>The id.</returns>
    public static McpId String(string value) => new("s:" + value, JsonSerializer.Serialize(value, ShimJsonContext.Default.String));
}

/// <summary>One message of a line.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Id">Its id, when it has a usable one.</param>
/// <param name="Method">Its method, when it is a request or a notification.</param>
internal sealed record ScannedMessage(MessageKind Kind, McpId? Id, string? Method);

/// <summary>One line, scanned.</summary>
/// <param name="IsJson">Whether the line is one JSON value.</param>
/// <param name="IsBatch">Whether it is an array (a JSON-RPC batch).</param>
/// <param name="Messages">Its messages: one for a single message, one per element for a batch.</param>
internal sealed record ScannedLine(bool IsJson, bool IsBatch, IReadOnlyList<ScannedMessage> Messages)
{
    /// <summary>The one message of a line that is not a batch; null for a batch or a line that is not JSON.</summary>
    public ScannedMessage? Single => IsJson && !IsBatch ? Messages[0] : null;
}

/// <summary>
/// The relay's top-level scan (SPEC/02 §10.1): of each line, only <c>id</c>, <c>method</c> and whether it is a
/// response are read, with <see cref="Utf8JsonReader"/> (AOT-safe, no tree built); every other value is skipped
/// unread. The line itself is passed on unchanged.
/// </summary>
internal static class McpScan
{
    private static readonly ScannedLine NotJson = new(false, false, []);
    private static readonly ScannedMessage InvalidMessage = new(MessageKind.Invalid, null, null);

    /// <summary>Scans one line.</summary>
    /// <param name="line">The line, without its newline.</param>
    /// <returns>What it holds.</returns>
    public static ScannedLine Scan(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 256 });
        try
        {
            if (!reader.Read())
                return NotJson;
            ScannedLine scanned;
            if (reader.TokenType == JsonTokenType.StartArray)
            {
                var messages = new List<ScannedMessage>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    messages.Add(ScanValue(ref reader));
                scanned = new ScannedLine(true, true, messages);
            }
            else
            {
                scanned = new ScannedLine(true, false, [ScanValue(ref reader)]);
            }
            // Anything after the one value makes the line not JSON (the reader throws on it).
            return reader.Read() ? NotJson : scanned;
        }
        catch (JsonException)
        {
            return NotJson;
        }
    }

    /// <summary>The <c>params.requestId</c> of a <c>notifications/cancelled</c> line (the request it cancels), or null when it has none usable.</summary>
    /// <param name="line">The line, a single message.</param>
    /// <returns>The id.</returns>
    public static McpId? CancelledRequestId(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 256 });
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isParams = reader.ValueTextEquals("params"u8);
                reader.Read();
                if (!isParams || reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var isId = reader.ValueTextEquals("requestId"u8);
                    reader.Read();
                    if (isId)
                        return ReadId(ref reader).Id;
                    reader.Skip();
                }
                return null;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ScannedMessage ScanValue(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return InvalidMessage;
        }

        McpId? id = null;
        var idValid = true;
        var hasId = false;
        string? method = null;
        var methodValid = true;
        var hasMethod = false;
        var hasOutcome = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("id"u8))
            {
                reader.Read();
                hasId = true;
                (id, idValid) = ReadId(ref reader);
            }
            else if (reader.ValueTextEquals("method"u8))
            {
                reader.Read();
                hasMethod = true;
                method = reader.TokenType == JsonTokenType.String ? TryGetString(ref reader) : null;
                methodValid = method is not null;
                reader.Skip();
            }
            else if (reader.ValueTextEquals("result"u8) || reader.ValueTextEquals("error"u8))
            {
                reader.Read();
                hasOutcome = true;
                reader.Skip();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        if (hasMethod)
        {
            if (!methodValid || (hasId && !idValid))
                return new ScannedMessage(MessageKind.Invalid, idValid ? id : null, null);
            return hasId ? new ScannedMessage(MessageKind.Request, id, method) : new ScannedMessage(MessageKind.Notification, null, method);
        }
        return hasOutcome ? new ScannedMessage(MessageKind.Response, idValid ? id : null, null) : new ScannedMessage(MessageKind.Invalid, idValid ? id : null, null);
    }

    private static (McpId? Id, bool Valid) ReadId(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                var number = Encoding.UTF8.GetString(reader.ValueSpan);
                return (new McpId("n:" + number, number), true);
            case JsonTokenType.String:
                var value = TryGetString(ref reader);
                if (value is null)
                    return (null, false);
                return (new McpId("s:" + value, "\"" + Encoding.UTF8.GetString(reader.ValueSpan) + "\""), true);
            default:
                reader.Skip();
                return (null, false);
        }
    }

    /// <summary>A string token's value, or null when it cannot be decoded (an escaped lone surrogate).</summary>
    private static string? TryGetString(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
