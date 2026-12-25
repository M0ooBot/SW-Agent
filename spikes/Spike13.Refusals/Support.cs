using System.Text.Json;
using SwAgent.Spikes;

namespace SwAgent.Spikes.Spike13;

/// <summary>One yes/no answer with its evidence.</summary>
internal sealed record Verdict(string Experiment, string Question, string Answer, object? Evidence);

/// <summary>The answers of a run, logged as they come and written together at the end.</summary>
internal sealed class Verdicts(JsonLog log)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly List<Verdict> _all = [];

    public void Add(string experiment, string question, string answer, object? evidence)
    {
        var verdict = new Verdict(experiment, question, answer, evidence);
        _all.Add(verdict);
        log.Event("verdict", verdict);
    }

    public void Add(string experiment, string question, bool yes, object? evidence) =>
        Add(experiment, question, yes ? "yes" : "no", evidence);

    public void Write(string path) => File.WriteAllText(path, JsonSerializer.Serialize(_all, Indented));
}

/// <summary>
/// The lock a run holds so that benchmarks on the same PC are not measured beside it. Created only when nobody holds it, and
/// deleted only while it still holds this run's own text.
/// </summary>
internal sealed class MeasuringLock : IDisposable
{
    public const string Path = @"C:\SwAgentBuild\write-speed-measuring.lock";
    private readonly string _text;

    private MeasuringLock(string text) => _text = text;

    /// <summary>Takes the lock, or runs under one the caller already holds: <paramref name="held"/> is the first word of its
    /// text. A lock the caller holds is left in place.</summary>
    public static MeasuringLock? TryTake(string? held)
    {
        if (held is not null && File.Exists(Path) && File.ReadAllText(Path).StartsWith(held + " ", StringComparison.Ordinal))
            return new("");
        string text = $"checked-refusals-spike pid {Environment.ProcessId} since {DateTimeOffset.Now:O}";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        try
        {
            using var writer = new StreamWriter(new FileStream(Path, FileMode.CreateNew, FileAccess.Write));
            writer.WriteLine(text);
        }
        catch (IOException) when (File.Exists(Path))
        {
            return null;
        }
        return new(text);
    }

    public void Dispose()
    {
        if (File.Exists(Path) && File.ReadAllText(Path).Trim() == _text)
            File.Delete(Path);
    }
}
