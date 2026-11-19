using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace SwAgent.Bridge.Mcp;

/// <summary>
/// <c>&lt;data root&gt;\tools.json</c> (SPEC/02 §11.4, DESIGN.md §5, §6.3): what the shim answers <c>initialize</c>
/// and a bridge-less <c>tools/list</c> with. <c>{"schema": 1, "bridge": "&lt;version&gt;", "writtenAt": "…",
/// "serverInfo": {…}, "instructions": "…", "tools": &lt;the tools/list result&gt;}</c>: the shared catalog as the
/// bridge serves it (never the Debug-only test tools), and no capabilities (the shim's are a constant).
/// The bridge writes it at every start; <c>--write-tools-json &lt;file&gt;</c> writes it and exits, so the dev
/// install leaves one before the bridge ever ran. Written as a temp file and a move.
/// </summary>
internal static class ToolsJson
{
    /// <summary>The schema number the shim checks.</summary>
    public const int Schema = 1;

    /// <summary>The file's content.</summary>
    /// <param name="bridgeVersion">The bridge's version (also <c>serverInfo.version</c>).</param>
    /// <param name="writtenAt">When.</param>
    /// <returns>Indented UTF-8 JSON.</returns>
    public static byte[] Build(string bridgeVersion, DateTimeOffset writtenAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bridgeVersion);
        var options = McpJsonUtilities.DefaultOptions;
        var tools = JsonSerializer.SerializeToElement(ToolCatalog.Shared().List, options.GetTypeInfo(typeof(ListToolsResult)));
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = options.Encoder }))
        {
            w.WriteStartObject();
            w.WriteNumber("schema", Schema);
            w.WriteString("bridge", bridgeVersion);
            w.WriteString("writtenAt", writtenAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            w.WriteStartObject("serverInfo");
            w.WriteString("name", McpSessionHost.ServerName);
            w.WriteString("version", bridgeVersion);
            w.WriteEndObject();
            w.WriteString("instructions", ToolCatalog.Instructions);
            w.WritePropertyName("tools");
            tools.WriteTo(w);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Writes the file (temp file, then a move over the old one).</summary>
    /// <param name="path">The file.</param>
    /// <param name="bridgeVersion">The bridge's version.</param>
    /// <param name="writtenAt">When.</param>
    /// <exception cref="IOException">It could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It could not be written.</exception>
    public static void Write(string path, string bridgeVersion, DateTimeOffset writtenAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, Build(bridgeVersion, writtenAt));
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
