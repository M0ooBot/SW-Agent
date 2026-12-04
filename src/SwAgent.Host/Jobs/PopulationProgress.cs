#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwAgent.Host.Jobs;

/// <summary>Durable observations from the worker STA, independent of the terminal job reply.</summary>
internal sealed class PopulationProgress(string path) : IDisposable
{
    internal const string Leaf = "population-progress.jsonl";
    private readonly FileStream _stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    internal void Record(string stage, string state, JsonObject? detail = null)
    {
        var entry = new JsonObject
        {
            ["stage"] = stage,
            ["state"] = state,
            ["elapsedMs"] = _clock.ElapsedMilliseconds,
            ["detail"] = detail?.DeepClone(),
        };
        _stream.Write(JsonSerializer.SerializeToUtf8Bytes(entry, JsonSerializerOptions.Web));
        _stream.WriteByte((byte)'\n');
        _stream.Flush(flushToDisk: true);
    }

    internal T Run<T>(string stage, Func<T> action)
    {
        Record(stage, "started");
        T result;
        try { result = action(); }
        catch (Exception error)
        {
            Record(stage, "failed", new JsonObject { ["error"] = error.Message });
            throw;
        }
        Record(stage, "returned");
        return result;
    }

    internal void Run(string stage, Action action) => Run(stage, () =>
    {
        action();
        return true;
    });

    public void Dispose() => _stream.Dispose();
}
#endif
