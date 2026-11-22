using System.IO;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Timing;

internal sealed class MonitorFlagWatch : IDisposable
{
    private static readonly TimeSpan AdvisoryScanInterval = TimeSpan.FromSeconds(1);
    private readonly Lock _gate = new();
    private readonly BridgeObservations _observations;
    private readonly TimeProvider _time;
    private readonly TimeSpan _confirmationThreshold;
    private readonly string _advisoryDirectory;
    private readonly string _logsDirectory;
    private readonly ITimer _confirmationTimer;
    private readonly ITimer _advisoryTimer;
    private readonly HashSet<string> _flaggedConfirmations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenAdvisories = new(StringComparer.Ordinal);
    private volatile bool _disposed;
    private int _scanning;
    private bool _loadedAdvisoryReceipts;

    public MonitorFlagWatch(BridgeObservations observations, MonitorSettings settings, DataRoot data, TimeProvider time)
    {
        _observations = observations;
        _time = time;
        _confirmationThreshold = TimeSpan.FromMilliseconds(settings.ConfirmationWaitMs);
        _advisoryDirectory = data.DirectComFlagsDir;
        _logsDirectory = data.LogsDir;
        _confirmationTimer = time.CreateTimer(_ => ConfirmationChanged(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _advisoryTimer = time.CreateTimer(_ => ScanAdvisories(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _observations.Changed += ConfirmationChanged;
        if (settings.DirectComEnabled)
            _advisoryTimer.Change(AdvisoryScanInterval, AdvisoryScanInterval);
    }

    private void ConfirmationChanged()
    {
        List<MonitorFlag> flags = [];
        lock (_gate)
        {
            if (_disposed)
                return;
            var pending = _observations.State.PendingConfirmations;
            _flaggedConfirmations.IntersectWith(pending.Select(write => write.ChangeId));
            var now = _time.GetUtcNow();
            TimeSpan? next = null;
            foreach (var write in pending)
            {
                if (_flaggedConfirmations.Contains(write.ChangeId))
                    continue;
                var elapsed = now - write.Since;
                if (elapsed > _confirmationThreshold)
                {
                    _flaggedConfirmations.Add(write.ChangeId);
                    flags.Add(new MonitorFlag(MonitorFlags.WaitingOnYou, now, write.SessionId,
                        JobId: write.Service?.JobId ?? write.ChangeId, Message: "The write is waiting for confirmation.", Slot: write.Slot,
                        Client: write.Service?.Client));
                }
                else
                {
                    var due = _confirmationThreshold - elapsed + TimeSpan.FromTicks(1);
                    if (next is null || due < next)
                        next = due;
                }
            }
            _confirmationTimer.Change(next ?? Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        foreach (var flag in flags)
            _observations.RecordFlag(flag);
    }

    private void ScanAdvisories()
    {
        if (_disposed || Interlocked.Exchange(ref _scanning, 1) != 0)
            return;
        try
        {
            if (!_loadedAdvisoryReceipts && Directory.Exists(_advisoryDirectory))
            {
                LoadAdvisoryReceipts();
                _loadedAdvisoryReceipts = true;
            }
            foreach (var path in Directory.EnumerateFiles(_advisoryDirectory, "*.json"))
            {
                if (_disposed)
                    break;
                if (_seenAdvisories.Contains(Path.GetFileNameWithoutExtension(path)) ||
                    DirectComAdvisory.Read(path) is not { } entry)
                    continue;
                _seenAdvisories.Add(entry.SourceId);
                _observations.RecordFlag(new MonitorFlag(MonitorFlags.DirectCom, entry.Time, Tool: entry.Tool,
                    Message: "A shell command looked like direct SolidWorks COM automation.", Client: entry.Client, SourceId: entry.SourceId));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The directory first appears when a hook sees a command; retry on the next scan.
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }

    // Timing records also serve as receipts so a quiet restart cannot lose or re-count an advisory.
    private void LoadAdvisoryReceipts()
    {
        foreach (var path in Directory.EnumerateFiles(_logsDirectory, "timing-*.jsonl"))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains(MonitorFlags.DirectCom, StringComparison.Ordinal))
                    continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("flag", out var flag) &&
                        flag.ValueKind == JsonValueKind.String && flag.GetString() == MonitorFlags.DirectCom &&
                        root.TryGetProperty("sourceId", out var source) && source.ValueKind == JsonValueKind.String &&
                        source.GetString() is { Length: > 0 } id)
                        _seenAdvisories.Add(id);
                }
                catch (JsonException)
                {
                    // The writer may still be appending the final line.
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        _observations.Changed -= ConfirmationChanged;
        _confirmationTimer.Dispose();
        _advisoryTimer.Dispose();
    }
}
