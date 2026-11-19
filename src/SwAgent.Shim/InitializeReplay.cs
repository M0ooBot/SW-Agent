using System.Buffers;
using System.Text.Json;

namespace SwAgent.Shim;

/// <summary>
/// The client's <c>initialize</c>, replayed to the bridge at each connect (SPEC/02 §10.2): sent with a shim-chosen
/// id (<c>swagent-shim-init-&lt;n&gt;</c>, which cannot collide with the client's) and with
/// <c>params.protocolVersion</c> rewritten to the version the shim answered, so the bridge's SDK negotiates exactly
/// what the client already has. Every other member is copied as it came.
/// </summary>
internal static class InitializeReplay
{
    /// <summary>The prefix of the shim's own request ids.</summary>
    public const string IdPrefix = "swagent-shim-init-";

    /// <summary>The replay's id for connect number <paramref name="connect"/>.</summary>
    /// <param name="connect">1 for the first connect of the session.</param>
    /// <returns>The id.</returns>
    public static McpId Id(int connect) => McpId.String(IdPrefix + connect.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Rewrites the client's <c>initialize</c> line.</summary>
    /// <param name="line">The client's line.</param>
    /// <param name="id">The replay's id.</param>
    /// <param name="protocolVersion">The version the shim answered the client with.</param>
    /// <returns>The line to send, without its newline.</returns>
    /// <exception cref="JsonException">The line is not a JSON object (the shim only keeps one that is).</exception>
    public static byte[] Rewrite(ReadOnlySpan<byte> line, McpId id, string protocolVersion)
    {
        ArgumentNullException.ThrowIfNull(id);
        using var document = JsonDocument.Parse(line.ToArray());
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("initialize is not a JSON object.");
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = SwAgent.Core.ResultJson.Options.Encoder }))
        {
            w.WriteStartObject();
            var wroteParams = false;
            foreach (var member in root.EnumerateObject())
            {
                if (member.NameEquals("id"))
                {
                    w.WritePropertyName("id");
                    w.WriteRawValue(id.Json);
                }
                else if (member.NameEquals("params") && member.Value.ValueKind == JsonValueKind.Object)
                {
                    wroteParams = true;
                    w.WriteStartObject("params");
                    WriteParams(w, member.Value, protocolVersion);
                    w.WriteEndObject();
                }
                else
                {
                    member.WriteTo(w);
                }
            }
            if (!wroteParams)
            {
                w.WriteStartObject("params");
                w.WriteString("protocolVersion", protocolVersion);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Checks the bridge's answer to the replay: a result whose <c>protocolVersion</c> is the one asked for.
    /// </summary>
    /// <param name="line">The bridge's response line.</param>
    /// <param name="protocolVersion">The version asked for.</param>
    /// <returns>Null when it matches; else what is wrong.</returns>
    public static string? CheckAnswer(ReadOnlySpan<byte> line, string protocolVersion)
    {
        try
        {
            using var document = JsonDocument.Parse(line.ToArray());
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
                return "the bridge answered initialize with an error: " + error.GetRawText();
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("protocolVersion", out var version) || version.ValueKind != JsonValueKind.String)
                return "the bridge's initialize result has no protocolVersion";
            return version.ValueEquals(protocolVersion) ? null : $"the bridge answered protocol {version.GetString()}, not {protocolVersion}";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return "the bridge's initialize answer is not JSON: " + ex.Message;
        }
    }

    private static void WriteParams(Utf8JsonWriter w, JsonElement parameters, string protocolVersion)
    {
        var wrote = false;
        foreach (var member in parameters.EnumerateObject())
        {
            if (member.NameEquals("protocolVersion"))
            {
                w.WriteString("protocolVersion", protocolVersion);
                wrote = true;
            }
            else
            {
                member.WriteTo(w);
            }
        }
        if (!wrote)
            w.WriteString("protocolVersion", protocolVersion);
    }
}
