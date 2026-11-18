using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SwAgent.Spikes;

/// <summary>
/// The JSON log every spike prints (SPEC/00 "Harness"): one JSON object per line, each with the UTC time
/// <c>t</c> (from <see cref="DateTime.UtcNow"/>, which is precise to well under a millisecond on Windows and is the same
/// clock in every process, so parent and child lines can be compared), the source <c>src</c> and the event name
/// <c>ev</c>, then the event's own fields. Lines go to every sink given; thread-safe.
/// </summary>
public sealed class JsonLog : IDisposable
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly List<TextWriter> _sinks = [];
    private readonly List<TextWriter> _owned = [];

    public JsonLog(string source) => Source = source;

    /// <summary>Who writes these lines: "parent", "worker:victim#1234", ….</summary>
    public string Source { get; }

    /// <summary>Adds a sink the log does not own (the console, a child's stdout).</summary>
    public JsonLog To(TextWriter sink)
    {
        lock (_gate) _sinks.Add(sink);
        return this;
    }

    /// <summary>Adds a file sink (appended, flushed every line), owned and closed by the log.</summary>
    public JsonLog ToFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        lock (_gate)
        {
            _sinks.Add(writer);
            _owned.Add(writer);
        }
        return this;
    }

    public static string Now() => DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Writes one event. <paramref name="data"/> is any object whose public properties become fields.</summary>
    public JsonObject Event(string ev, object? data = null)
    {
        var line = new JsonObject
        {
            ["t"] = Now(),
            ["src"] = Source,
            ["ev"] = ev,
        };
        if (data is not null)
        {
            var node = data as JsonNode ?? JsonSerializer.SerializeToNode(data, data.GetType(), Options);
            if (node is JsonObject fields)
            {
                foreach (var (key, value) in fields.ToList())
                {
                    fields.Remove(key);
                    line[key] = value;
                }
            }
            else
            {
                line["value"] = node;
            }
        }
        WriteLine(line.ToJsonString(Options));
        return line;
    }

    /// <summary>Writes a line someone else already formatted (a child's event), adding the time it was received.</summary>
    public void Forward(JsonObject line, string receivedAt)
    {
        line["rx"] = receivedAt;
        WriteLine(line.ToJsonString(Options));
    }

    public void WriteLine(string text)
    {
        lock (_gate)
        {
            foreach (var sink in _sinks)
            {
                try
                {
                    sink.WriteLine(text);
                    sink.Flush();
                }
                catch (IOException) { /* a closed pipe (the parent went away) must not kill the writer */ }
                catch (ObjectDisposedException) { }
            }
        }
    }

    public static string Serialize(object value, bool indented = false) =>
        JsonSerializer.Serialize(value, value.GetType(), indented ? Indented : Options);

    public static JsonNode? ToNode(object? value) =>
        value is null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), Options);

    public static JsonObject? TryParse(string line)
    {
        try { return JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var writer in _owned) writer.Dispose();
            _owned.Clear();
            _sinks.Clear();
        }
    }
}
