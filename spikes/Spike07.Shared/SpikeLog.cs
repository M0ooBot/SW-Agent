using System.Collections;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SwAgent.Spikes.Spike07;

/// <summary>
/// Spike 7's JSON log: one object per line with the UTC time <c>t</c>, the source <c>src</c>, the process id
/// <c>pid</c> and the event name <c>ev</c>, then the event's fields, as the harness's <c>JsonLog</c> writes them. Written
/// with <see cref="Utf8JsonWriter"/> and a fixed set of value types, so it needs no reflection and is Native AOT-safe.
/// Each process writes its own file (two processes appending to one file could interleave). Thread-safe. Field names
/// must not repeat <c>t</c>, <c>src</c>, <c>pid</c> or <c>ev</c>: another process's PID goes in a field of its own name.
/// </summary>
/// <remarks>
/// Field values may be null, a string, a bool, any integer type, a double, a <see cref="DateTime"/>, a
/// <see cref="Guid"/>, a nested object given as <c>(string Key, object? Value)[]</c> or
/// <c>List&lt;(string Key, object? Value)&gt;</c>, or any other <see cref="IEnumerable"/> (an array). Anything else is
/// written as its invariant string.
/// </remarks>
public sealed class SpikeLog : IDisposable
{
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Lock _gate = new();
    private readonly string _source;
    private readonly FileStream? _file;
    private readonly TextWriter? _echo;

    /// <param name="source">Who writes ("shim", "bridge").</param>
    /// <param name="path">The log file (created, appended), or null for no file.</param>
    /// <param name="echo">Also write each line here (stderr), or null.</param>
    public SpikeLog(string source, string? path, TextWriter? echo)
    {
        _source = source;
        _echo = echo;
        if (path is not null)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
            _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            Path = path;
        }
    }

    /// <summary>The log file, if any.</summary>
    public string? Path { get; }

    public static string Now() => DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Writes one event line.</summary>
    public void Event(string ev, params ReadOnlySpan<(string Key, object? Value)> fields)
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("t", Now());
            w.WriteString("src", _source);
            w.WriteNumber("pid", Environment.ProcessId);
            w.WriteString("ev", ev);
            foreach (var (key, value) in fields)
            {
                w.WritePropertyName(key);
                WriteValue(w, value);
            }
            w.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
        byte[] line = buffer.ToArray();

        lock (_gate)
        {
            if (_file is not null)
            {
                try
                {
                    _file.Write(line);
                    _file.Flush();
                }
                catch (IOException) { /* a full disk must not kill the stand-in */ }
                catch (ObjectDisposedException) { }
            }
            if (_echo is not null)
            {
                try
                {
                    _echo.Write(System.Text.Encoding.UTF8.GetString(line));
                    _echo.Flush();
                }
                catch (IOException) { /* stderr gone: the WSL side died, which is what the spike watches for */ }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private static void WriteValue(Utf8JsonWriter w, object? value)
    {
        switch (value)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case int i: w.WriteNumberValue(i); break;
            case uint u: w.WriteNumberValue(u); break;
            case long l: w.WriteNumberValue(l); break;
            case ulong ul: w.WriteNumberValue(ul); break;
            case short sh: w.WriteNumberValue(sh); break;
            case ushort us: w.WriteNumberValue(us); break;
            case nint p: w.WriteNumberValue((long)p); break;
            case double d when double.IsFinite(d): w.WriteNumberValue(Math.Round(d, 3)); break;
            case double d: w.WriteStringValue(d.ToString(CultureInfo.InvariantCulture)); break;
            case DateTime dt: w.WriteStringValue(dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)); break;
            case Guid g: w.WriteStringValue(g.ToString("D")); break;
            case (string Key, object? Value)[] obj: WriteObject(w, obj); break;
            case List<(string Key, object? Value)> obj: WriteObject(w, obj); break;
            case IEnumerable items:
                w.WriteStartArray();
                foreach (var item in items) WriteValue(w, item);
                w.WriteEndArray();
                break;
            default: w.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
        }
    }

    private static void WriteObject(Utf8JsonWriter w, IEnumerable<(string Key, object? Value)> fields)
    {
        w.WriteStartObject();
        foreach (var (key, value) in fields)
        {
            w.WritePropertyName(key);
            WriteValue(w, value);
        }
        w.WriteEndObject();
    }

    public void Dispose()
    {
        lock (_gate) _file?.Dispose();
    }
}
