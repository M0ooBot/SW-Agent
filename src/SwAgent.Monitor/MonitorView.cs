using SwAgent.Core.Ipc;

namespace SwAgent.Monitor;

internal sealed record MonitorFrame(
    string? Offline, string? HistoryBreak, MonitorState? Status,
    MonitorCall[] Calls, MonitorFlag[] Flags, int Selection, bool Paused, bool Detail, int DetailOffset = 0, DateOnly? Today = null);

internal sealed class MonitorView
{
    private const int HistoryLimit = 128;
    private readonly Lock _gate = new();
    private readonly List<MonitorCall> _calls = [];
    private readonly List<MonitorFlag> _flags = [];
    private string? _bridgeId;
    private long _sequence;
    private string? _offline = "Connecting to the bridge…";
    private string? _historyBreak;
    private MonitorState? _status;
    private MonitorCall[]? _paused;
    private int _selection;
    private bool _detail;
    private int _detailOffset;

    public bool Apply(MonitorEnvelope message, bool reconnect)
    {
        lock (_gate)
        {
            if (message.Kind == "snapshot")
            {
                if (message.State is null)
                    return false;
                var reason = message.HistoryBreak is "subscription" ? null : message.HistoryBreak;
                _historyBreak = _bridgeId is not null && _bridgeId != message.BridgeId ? "Bridge restarted"
                    : reason == "overflow" ? "Subscriber fell behind"
                    : reason ?? (reconnect ? "Reconnected" : _historyBreak);
                _bridgeId = message.BridgeId;
                _sequence = message.Sequence;
                _offline = null;
                _status = message.State;
                _calls.Clear();
                _flags.Clear();
                if (message.Calls is not null)
                    _calls.AddRange(message.Calls.OrderByDescending(call => call.Time).Take(HistoryLimit));
                if (message.Flags is not null)
                    _flags.AddRange(message.Flags.OrderByDescending(flag => flag.Time).Take(HistoryLimit));
                _paused = null;
                _selection = 0;
                _detail = false;
                _detailOffset = 0;
                return true;
            }

            if (message.BridgeId != _bridgeId || message.Sequence != _sequence + 1)
                return false;
            _sequence = message.Sequence;
            if (message.State is not null)
                _status = message.State;
            if (message.Call is { } call)
            {
                Prepend(_calls, call);
                if (_paused is null && (_selection > 0 || _detail))
                    _selection = Math.Min(_calls.Count - 1, _selection + 1);
            }
            if (message.Flag is { } flag)
            {
                Prepend(_flags, flag);
                if (message.State is null && _status is { } current)
                    _status = current with { FlagCount = current.FlagCount + 1 };
            }
            return true;
        }
    }

    public void Offline(string message)
    {
        lock (_gate)
            _offline = message;
    }

    public void OnKey(ConsoleKey key, int detailMax = 0, int pageSize = 1)
    {
        lock (_gate)
        {
            var count = _paused?.Length ?? _calls.Count;
            switch (key)
            {
                case ConsoleKey.UpArrow:
                    _selection = Math.Max(0, _selection - 1);
                    _detailOffset = 0;
                    break;
                case ConsoleKey.DownArrow:
                    _selection = Math.Min(Math.Max(0, count - 1), _selection + 1);
                    _detailOffset = 0;
                    break;
                case ConsoleKey.Enter when count > 0:
                    _detail = !_detail;
                    _detailOffset = 0;
                    break;
                case ConsoleKey.PageUp when _detail:
                    _detailOffset = Math.Max(0, Math.Min(_detailOffset, detailMax) - pageSize);
                    break;
                case ConsoleKey.PageDown when _detail:
                    _detailOffset = Math.Min(detailMax, _detailOffset + pageSize);
                    break;
                case ConsoleKey.Escape:
                    _detail = false;
                    break;
                case ConsoleKey.Spacebar:
                    if (_paused is null)
                        _paused = [.. _calls];
                    else
                    {
                        _paused = null;
                        _selection = 0;
                        _detailOffset = 0;
                    }
                    break;
            }
        }
    }

    public MonitorFrame Frame()
    {
        lock (_gate)
            return new MonitorFrame(_offline, _historyBreak, _status, _paused ?? [.. _calls], [.. _flags], _selection, _paused is not null, _detail, _detailOffset,
                DateOnly.FromDateTime(DateTime.Now));
    }

    private static void Prepend<T>(List<T> list, T item)
    {
        list.Insert(0, item);
        if (list.Count > HistoryLimit)
            list.RemoveAt(list.Count - 1);
    }
}
