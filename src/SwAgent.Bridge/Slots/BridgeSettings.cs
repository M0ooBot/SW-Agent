using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Slots;

/// <summary>When a worker is recycled (SPEC/02 §8, DESIGN.md §4.1; <c>settings.json</c> <c>worker.recycle</c>).</summary>
/// <param name="PrivateBytes">Recycle an idle worker whose private bytes exceed this.</param>
/// <param name="ScriptsLoaded">Recycle an idle worker that has loaded at least this many packaged scripts or snippets.</param>
internal sealed record RecycleThresholds(long PrivateBytes, int ScriptsLoaded)
{
    /// <summary>DESIGN.md §4.1's values: 1.5 GB, 200 scripts (D§20 item 4 still to confirm).</summary>
    public static RecycleThresholds Default { get; } = new(1536L * 1024 * 1024, 200);

    /// <summary>Whether a worker reporting these inputs is due a recycle.</summary>
    /// <param name="privateBytes">Its private bytes.</param>
    /// <param name="scriptsLoaded">Its loaded scripts.</param>
    /// <returns>True when either passes its threshold.</returns>
    public bool Due(long privateBytes, int scriptsLoaded) => privateBytes > PrivateBytes || scriptsLoaded >= ScriptsLoaded;
}

/// <summary>
/// <c>&lt;data root&gt;\settings.json</c> (DESIGN.md §5) as far as Phase B uses it: a slot's pinned instance
/// (<c>slots.&lt;slot&gt;.pinned = {pid, start}</c>, SPEC/02 §9.2) and the recycle thresholds (<c>worker.recycle =
/// {privateBytes, scriptsLoaded}</c>, §8). Everything else in the file is kept as it is when the pin is written
/// (temp file and move). A file that cannot be read is logged and taken as empty, and is never written over (that
/// would lose what it holds): the pin is then not kept. The file is created only when it is missing. Writing never throws.
/// </summary>
internal sealed class BridgeSettings
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly string _path;
    private readonly IBridgeLog _log;
    private readonly Lock _gate = new();

    /// <summary>Reads the settings.</summary>
    /// <param name="path">The file (<see cref="DataRoot.SettingsJsonPath"/>).</param>
    /// <param name="log">The bridge log.</param>
    public BridgeSettings(string path, IBridgeLog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        Recycle = ReadRecycle(Read(out _));
    }

    /// <summary>The recycle thresholds, as read at start (defaults for what the file does not set).</summary>
    public RecycleThresholds Recycle { get; }

    /// <summary>A slot's pinned instance, or null.</summary>
    /// <param name="slot">The slot.</param>
    /// <returns>The pin as written.</returns>
    public InstanceRef? Pinned(SlotId slot)
    {
        lock (_gate)
        {
            var pinned = Read(out _)?["slots"]?[slot.Value ?? ""]?["pinned"];
            if (pinned is not JsonObject pin)
                return null;
            try
            {
                var pid = pin["pid"]?.GetValue<int>();
                var start = pin["start"]?.GetValue<string>();
                if (pid is > 0 && DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                    return new InstanceRef(pid.Value, at);
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException)
            {
                // not a pin: ignored below
            }
            _log.Event("settings.pinIgnored", $"{_path}: slots.{slot}.pinned is not {{pid, start}}; ignored");
            return null;
        }
    }

    /// <summary>Writes (or, with null, removes) a slot's pin, keeping the rest of the file.</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="pinned">The pin, or null for Automatic.</param>
    /// <returns>False when the file could not be written, or exists and could not be read (logged; left as it is).</returns>
    public bool SetPinned(SlotId slot, InstanceRef? pinned)
    {
        lock (_gate)
        {
            var root = Read(out var missing);
            if (root is null && !missing)
            {
                _log.Event("settings.notWritten", $"{_path}: the file cannot be read, so it is not written over (what else it holds would be lost); the pin for {slot} is not kept");
                return false;
            }
            root ??= new JsonObject();
            if (root["slots"] is not JsonObject slots)
                root["slots"] = slots = new JsonObject();
            var key = slot.Value ?? throw new ArgumentException("The default SlotId is not a slot.", nameof(slot));
            if (slots[key] is not JsonObject entry)
                slots[key] = entry = new JsonObject();
            if (pinned is null)
                entry.Remove("pinned");
            else
                entry["pinned"] = new JsonObject { ["pid"] = pinned.Pid, ["start"] = pinned.Start.ToString("O", CultureInfo.InvariantCulture) };
            try
            {
                AtomicFile.Write(_path, Encoding.UTF8.GetBytes(root.ToJsonString(Indented)));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Event("settings.notWritten", $"{_path}: {ex.Message}");
                return false;
            }
        }
    }

    internal bool DeveloperExtensions
    {
        get
        {
            lock (_gate)
                return Read(out _)?["developerExtensions"] is JsonValue value && value.TryGetValue<bool>(out var enabled) && enabled;
        }
    }

    internal bool SetDeveloperExtensions(bool enabled)
    {
        lock (_gate)
        {
            var root = Read(out var missing);
            if (root is null && !missing)
                return false;
            root ??= new JsonObject();
            root["developerExtensions"] = enabled;
            try
            {
                AtomicFile.Write(_path, Encoding.UTF8.GetBytes(root.ToJsonString(Indented)));
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _log.Event("settings.notWritten", $"{_path}: {error.Message}");
                return false;
            }
        }
    }

    // The file's object; null with missing = true when there is no file, null with missing = false when it is there and
    // cannot be read (locked, not JSON, not an object), which is logged.
    private JsonObject? Read(out bool missing)
    {
        missing = false;
        try
        {
            if (!File.Exists(_path))
            {
                missing = true;
                return null;
            }
            return JsonNode.Parse(File.ReadAllText(_path, Encoding.UTF8)) as JsonObject
                ?? throw new JsonException("the file is not a JSON object");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            missing = true; // gone between the check and the read
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.Event("settings.unreadable", $"{_path}: {ex.Message}; taken as empty");
            return null;
        }
    }

    private RecycleThresholds ReadRecycle(JsonObject? root)
    {
        var recycle = root?["worker"]?["recycle"];
        var defaults = RecycleThresholds.Default;
        if (recycle is not JsonObject values)
            return defaults;
        try
        {
            return new RecycleThresholds(
                values["privateBytes"]?.GetValue<long>() is { } bytes and > 0 ? bytes : defaults.PrivateBytes,
                values["scriptsLoaded"]?.GetValue<int>() is { } scripts and > 0 ? scripts : defaults.ScriptsLoaded);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            _log.Event("settings.recycleIgnored", $"{_path}: worker.recycle is not {{privateBytes, scriptsLoaded}} numbers ({ex.Message}); the defaults apply");
            return defaults;
        }
    }
}
