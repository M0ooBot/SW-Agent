using SwAgent.Bridge.Slots;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Safety;

/// <summary>The safety mode as settings.json holds it (SPEC/11 §5.1).</summary>
/// <param name="Mode">The mode; Guarded when the file sets none or an unknown one.</param>
/// <param name="Since">When the user last set it; null when it was never set.</param>
/// <param name="AutoConfirmed">Whether the user has confirmed Auto's first-time window.</param>
internal sealed record StoredSafetyMode(SafetyMode Mode, DateTimeOffset? Since, bool AutoConfirmed)
{
    /// <summary>Never set: Guarded.</summary>
    public static StoredSafetyMode Default { get; } = new(SafetyMode.Guarded, null, false);
}

/// <summary>A change of the safety mode, as the tray made it.</summary>
/// <param name="Previous">The mode before.</param>
/// <param name="Current">The mode after.</param>
/// <param name="At">When.</param>
internal sealed record SafetyModeChange(SafetyMode Previous, SafetyMode Current, DateTimeOffset At)
{
    /// <summary>Whether the change made SW-Agent stricter (SPEC/11 §5.2 item 5).</summary>
    public bool Stricter => SafetyModeText.IsStricter(Previous, Current);
}

/// <summary>
/// The user's safety mode (SPEC/11 §5.1), held by the bridge: read from settings.json once at start, then changed only by
/// the tray (and, in Debug builds, the test command that calls the same method). An edit to the file while the bridge runs
/// has no effect until the next start. A change that cannot be saved is refused and the mode stays as it was, so what the
/// tray shows is always what the next start will read.
/// </summary>
internal sealed class SafetyModeSetting : ISafetyModeSource
{
    private readonly BridgeSettings _settings;
    private readonly IBridgeLog _log;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private StoredSafetyMode _stored;

    /// <summary>Reads the mode settings.json holds now.</summary>
    /// <param name="settings">The settings file.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="time">The clock.</param>
    public SafetyModeSetting(BridgeSettings settings, IBridgeLog log, TimeProvider time)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _stored = settings.ReadSafetyMode();
        _log.Event("safetyMode.start", $"{SafetyModeText.ToWire(_stored.Mode)} (since {_stored.Since?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "never set"})");
    }

    /// <summary>Raised, on the caller's thread, after the mode changed and was saved.</summary>
    public event Action<SafetyModeChange>? Changed;

    /// <summary>
    /// Raised, before <see cref="Changed"/>, when the change made SW-Agent stricter: pending Ask questions are cancelled and
    /// session allowances revoked here (SPEC/11 §5.2 item 5). Changes already admitted finish under their frozen mode.
    /// </summary>
    public event Action<SafetyModeChange>? Tightened;

    /// <inheritdoc/>
    public SafetyMode Current
    {
        get
        {
            lock (_gate)
                return _stored.Mode;
        }
    }

    /// <summary>What the bridge holds: the mode, when it was set, and whether Auto's first-time window was confirmed.</summary>
    public StoredSafetyMode Stored
    {
        get
        {
            lock (_gate)
                return _stored;
        }
    }

    /// <summary>Sets the mode and saves it. Choosing the mode already set does nothing.</summary>
    /// <param name="mode">The mode.</param>
    /// <param name="confirmAuto">The user confirmed Auto's first-time window just now (kept, so it is shown once).</param>
    /// <returns>Null when set (or already set); otherwise why it was not, for the user. The mode is then unchanged.</returns>
    public string? Set(SafetyMode mode, bool confirmAuto = false)
    {
        SafetyModeChange change;
        lock (_gate)
        {
            var autoConfirmed = _stored.AutoConfirmed || (confirmAuto && mode == SafetyMode.Auto);
            if (mode == _stored.Mode && autoConfirmed == _stored.AutoConfirmed)
                return null;
            var now = _time.GetUtcNow();
            var next = mode == _stored.Mode ? _stored with { AutoConfirmed = autoConfirmed } : new StoredSafetyMode(mode, now, autoConfirmed);
            if (_settings.SetSafetyMode(next) is { } refused)
            {
                _log.Event("safetyMode.notChanged", $"{SafetyModeText.ToWire(_stored.Mode)} kept, {SafetyModeText.ToWire(mode)} refused: {refused}");
                return refused;
            }
            change = new SafetyModeChange(_stored.Mode, mode, now);
            _stored = next;
        }
        if (change.Previous == change.Current)
            return null;
        _log.Event("safetyMode.changed", $"{SafetyModeText.ToWire(change.Previous)} -> {SafetyModeText.ToWire(change.Current)}");
        if (change.Stricter)
            Tightened?.Invoke(change);
        Changed?.Invoke(change);
        return null;
    }
}
