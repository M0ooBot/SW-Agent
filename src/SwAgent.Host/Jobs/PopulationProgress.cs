#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwAgent.Host.Jobs;

/// <summary>Durable observations from the worker STA, independent of the terminal job reply.</summary>
internal sealed class PopulationProgress(Stream stream, Action flush) : IDisposable
{
    internal const string Leaf = "population-progress.jsonl";
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _disposed;
    internal JournalException? Fault { get; private set; }

    internal PopulationProgress(string path)
        : this(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }

    private PopulationProgress(FileStream file) : this(file, () => file.Flush(flushToDisk: true)) { }

    internal sealed class JournalException(string stage, string state, Exception error)
        : IOException($"Population progress {state} record failed at '{stage}': {error.Message}", error)
    {
        internal string Stage { get; } = stage;
    }

    internal void Record(string stage, string state, JsonObject? detail = null)
    {
        var entry = new JsonObject
        {
            ["stage"] = stage,
            ["state"] = state,
            ["elapsedMs"] = _clock.ElapsedMilliseconds,
            ["detail"] = detail?.DeepClone(),
        };
        if (Fault is not null)
            throw Fault;
        try
        {
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(entry, JsonSerializerOptions.Web));
            stream.WriteByte((byte)'\n');
            flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Fault = new JournalException(stage, state, error);
            throw Fault;
        }
    }

    internal T Run<T>(string stage, Func<T> action)
    {
        Record(stage, "started");
        T result;
        try { result = action(); }
        catch (Exception error)
        {
            if (Fault is null)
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

    internal T RunMutation<T>(string stage, Action requireAuthority, Func<T> mutate) => Run(stage, () =>
    {
        requireAuthority();
        return mutate();
    });

    internal void RunMutation(string stage, Action requireAuthority, Action mutate) => RunMutation(stage, requireAuthority, () =>
    {
        mutate();
        return true;
    });

    internal void VerifyAndClose(string stage, Action requireAuthority)
    {
        Record(stage, "returned");
        try { Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Fault = new JournalException(stage, "close", error);
            throw Fault;
        }
        requireAuthority();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { stream.Dispose(); }
        catch (IOException) when (Fault is not null) { }
    }
}
#endif
