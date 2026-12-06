using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Slots;
using SwAgent.Core;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Safety;

/// <summary>The safety mode as settings.json holds it (SPEC/11 §5.1).</summary>
/// <param name="Mode">The mode; Guarded when the file sets none, an unknown one, or an Auto the tray did not confirm.</param>
/// <param name="Since">When it was set; null when it was never set.</param>
/// <param name="AutoConfirmedVersion">
/// The <see cref="SafetyModePolicy.AutoPolicyVersion"/> whose first-time Auto window the user confirmed; 0 for none. Auto's window
/// shows again once a later build relaxes more than the user confirmed.
/// </param>
internal sealed record StoredSafetyMode(SafetyMode Mode, DateTimeOffset? Since, int AutoConfirmedVersion)
{
    /// <summary>Never set: Guarded.</summary>
    public static StoredSafetyMode Default { get; } = new(SafetyMode.Guarded, null, 0);

    /// <summary>Whether the user confirmed what Auto does in this build.</summary>
    public bool AutoConfirmed => AutoConfirmedVersion >= SafetyModePolicy.AutoPolicyVersion;
}

/// <summary>What the bridge found about the safety mode at start that the tray tells the user.</summary>
internal enum SafetyModeStartNotice
{
    /// <summary>Nothing to say beyond the mode.</summary>
    None,

    /// <summary>settings.json could not be read, so the bridge started in Guarded.</summary>
    SettingsUnreadable,

    /// <summary>settings.json asks for Auto that the tray never confirmed (a hand edit), so the bridge started in Guarded.</summary>
    AutoNotConfirmed,

    /// <summary>settings.json holds a mode the tray did not save (it disagrees with the bridge's own record).</summary>
    ChangedOutsideTray,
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
/// The user's safety mode (SPEC/11 §5.1), held by the bridge: read from settings.json once at start, then changed only by the
/// tray (and, in Debug test instances, the test command that calls the same method). An edit to the file while the bridge runs
/// has no effect: the bridge never reads it again, and every write of settings.json puts back the mode the bridge holds. A
/// change that cannot be saved is refused and the mode stays as it was, so the tray always shows what the next start reads.
/// The bridge also keeps its own record of the last mode it saved; a file that disagrees at start was changed outside the
/// tray, and the start-up notice says so once (the bridge then saves the mode as found, so later starts agree). Readers see an immutable snapshot and never wait for a write.
/// </summary>
internal sealed class SafetyModeSetting : ISafetyModeSource, IDisposable
{
    private readonly BridgeSettings _settings;
    private readonly string _recordPath;
    private readonly IBridgeLog _log;
    private readonly TimeProvider _time;
    private readonly Lock _writer = new();
    private readonly ReaderWriterLockSlim _admission = new(LockRecursionPolicy.NoRecursion);
    private volatile StoredSafetyMode _stored;

    /// <summary>Reads the mode settings.json holds now, and the bridge's record of the last one it saved.</summary>
    /// <param name="settings">The settings file.</param>
    /// <param name="recordPath">The bridge's own record (<see cref="DataRoot.SafetyModeRecordPath"/>).</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="time">The clock.</param>
    public SafetyModeSetting(BridgeSettings settings, string recordPath, IBridgeLog log, TimeProvider time)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        ArgumentException.ThrowIfNullOrWhiteSpace(recordPath);
        _recordPath = recordPath;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        var stored = settings.ReadSafetyMode(out var unreadable, out var written);
        StartNotice = unreadable ? SafetyModeStartNotice.SettingsUnreadable : SafetyModeStartNotice.None;
        if (stored.Mode == SafetyMode.Auto && !stored.AutoConfirmed)
        {
            _log.Event("safetyMode.autoNotConfirmed", "settings.json asks for Auto, which the tray did not confirm for this build; Guarded applies");
            stored = stored with { Mode = SafetyMode.Guarded, Since = written };
            StartNotice = SafetyModeStartNotice.AutoNotConfirmed;
        }
        else if (stored.Since is not null && ReadRecord() is var record && record != (stored.Mode, stored.Since))
        {
            // Not the mode the tray last saved: date it by the file's last write, never by the time the file claims.
            _log.Event("safetyMode.changedOutsideTray", $"settings.json holds {SafetyModeText.ToWire(stored.Mode)}, which the tray did not save");
            stored = stored with { Since = written ?? stored.Since };
            if (stored.Mode != SafetyMode.Guarded)
                StartNotice = SafetyModeStartNotice.ChangedOutsideTray;
            // Reported once: the file and the record now both hold the mode as found, so the next start agrees with them.
            if (settings.SetSafetyMode(stored) is null)
                WriteRecord(stored);
        }
        _stored = stored;
        settings.HeldSafetyMode = () => _stored;
        _log.Event("safetyMode.start", $"{SafetyModeText.ToWire(stored.Mode)} (since {stored.Since?.ToString("O", CultureInfo.InvariantCulture) ?? "never set"})");
    }

    /// <summary>Raised after the mode changed and was saved, on the thread that changed it (the tray's UI thread, or a Debug test command's).</summary>
    public event Action<SafetyModeChange>? Changed;

    /// <summary>
    /// Raised, before <see cref="Changed"/> and on the same thread, when the change made SW-Agent stricter: pending Ask questions
    /// are cancelled and session allowances revoked here (SPEC/11 §5.2 item 5). No admission reads the old mode after this is
    /// raised (<see cref="Admit"/>); changes already admitted finish under their frozen mode. A handler runs on the tray's UI
    /// thread, so it must not block: it hands slow work to another thread.
    /// </summary>
    public event Action<SafetyModeChange>? Tightened;

    /// <summary>What the tray tells the user about the mode found at start.</summary>
    public SafetyModeStartNotice StartNotice { get; }

    /// <inheritdoc/>
    public SafetyMode Current => _stored.Mode;

    /// <summary>What the bridge holds: the mode, when it was set, and which Auto window the user confirmed.</summary>
    public StoredSafetyMode Stored => _stored;

    /// <summary>
    /// Runs an admission under the mode in effect, so no change is admitted under a mode the tray has already left: a change of
    /// mode waits for admissions under way and publishes the new mode before any later admission reads it.
    /// </summary>
    /// <param name="admit">Reads the mode and admits the change.</param>
    public void Admit(Action<SafetyMode> admit)
    {
        ArgumentNullException.ThrowIfNull(admit);
        _admission.EnterReadLock();
        try { admit(_stored.Mode); }
        finally { _admission.ExitReadLock(); }
    }

    /// <summary>Sets the mode and saves it. Choosing the mode already set does nothing.</summary>
    /// <param name="mode">The mode.</param>
    /// <param name="confirmAuto">The user confirmed this build's Auto window just now (kept, so it is shown once per policy version).</param>
    /// <returns>Null when set (or already set); otherwise why it was not, for the user. The mode is then unchanged.</returns>
    public string? Set(SafetyMode mode, bool confirmAuto = false)
    {
        SafetyModeChange change;
        lock (_writer)
        {
            var current = _stored;
            var version = confirmAuto && mode == SafetyMode.Auto ? Math.Max(current.AutoConfirmedVersion, SafetyModePolicy.AutoPolicyVersion) : current.AutoConfirmedVersion;
            if (mode == current.Mode && version == current.AutoConfirmedVersion)
                return null;
            var now = _time.GetUtcNow();
            var next = mode == current.Mode ? current with { AutoConfirmedVersion = version } : new StoredSafetyMode(mode, now, version);
            if (_settings.SetSafetyMode(next) is { } refused)
            {
                _log.Event("safetyMode.notChanged", $"{SafetyModeText.ToWire(current.Mode)} kept, {SafetyModeText.ToWire(mode)} refused: {refused}");
                return refused;
            }
            WriteRecord(next);
            _admission.EnterWriteLock();
            try { _stored = next; }
            finally { _admission.ExitWriteLock(); }
            change = new SafetyModeChange(current.Mode, mode, now);
        }
        if (change.Previous == change.Current)
            return null;
        _log.Event("safetyMode.changed", $"{SafetyModeText.ToWire(change.Previous)} -> {SafetyModeText.ToWire(change.Current)}");
        if (change.Stricter)
            Tightened?.Invoke(change);
        Changed?.Invoke(change);
        return null;
    }

    /// <inheritdoc/>
    public void Dispose() => _admission.Dispose();

    // The bridge's record of the last mode the tray saved; null when there is none or it cannot be read.
    private (SafetyMode, DateTimeOffset?)? ReadRecord()
    {
        try
        {
            if (!File.Exists(_recordPath) || JsonNode.Parse(File.ReadAllText(_recordPath, Encoding.UTF8)) is not JsonObject record ||
                SafetyModeText.Parse(record["mode"]?.GetValue<string>()) is not { } mode)
                return null;
            DateTimeOffset? since = record["since"]?.GetValue<string>() is { } at &&
                DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
            return (mode, since);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private void WriteRecord(StoredSafetyMode stored)
    {
        try
        {
            var record = new JsonObject { ["mode"] = SafetyModeText.ToWire(stored.Mode), ["since"] = stored.Since?.ToString("O", CultureInfo.InvariantCulture) };
            AtomicFile.Write(_recordPath, Encoding.UTF8.GetBytes(record.ToJsonString()));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // settings.json holds the mode; without the record the next start reports the mode as changed outside the tray.
            _log.Event("safetyMode.recordNotWritten", error.Message);
        }
    }
}
