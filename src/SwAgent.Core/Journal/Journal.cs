using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Ipc;

namespace SwAgent.Core.Journal;

/// <summary>
/// The worker's write-ahead journal, <c>&lt;data root&gt;\journal.json</c> (DESIGN.md §7.5; Phase A
/// subset, SPEC/01 §6): every SolidWorks-side state the worker changes, recorded before it changes
/// it, kept per SolidWorks instance (process id and start time), so entries for two instances
/// coexist and each is replayed against its own instance. Entries of an instance that no longer
/// runs are dropped (<see cref="WithoutInstances"/>). Immutable; the With methods return a new
/// document for <see cref="JournalStore.Save"/>.
/// </summary>
/// <param name="Version">The schema version (<see cref="CurrentVersion"/>).</param>
/// <param name="Instances">The instances with entries, each with its entries oldest first.</param>
public sealed record JournalDocument(int Version, IReadOnlyList<JournalInstance> Instances)
{
    /// <summary>The schema version this build writes and reads (2: entries kept per instance).</summary>
    public const int CurrentVersion = 2;

    /// <summary>A journal with no entries.</summary>
    public static JournalDocument Empty { get; } = new(CurrentVersion, []);

    /// <summary>The section of one instance, or null when it has no entries.</summary>
    /// <param name="swPid">The process id.</param>
    /// <param name="swStart">The process start time.</param>
    /// <returns>The section, or null.</returns>
    public JournalInstance? Find(int swPid, DateTimeOffset swStart) => Instances.FirstOrDefault(i => i.IsFor(swPid, swStart));

    /// <summary>The entries of one instance, oldest first; empty when it has none.</summary>
    /// <param name="swPid">The process id.</param>
    /// <param name="swStart">The process start time.</param>
    /// <returns>The entries.</returns>
    public IReadOnlyList<JournalEntry> EntriesFor(int swPid, DateTimeOffset swStart) => Find(swPid, swStart)?.Entries ?? [];

    /// <summary>This journal with one more entry for an instance.</summary>
    /// <param name="swPid">The instance's process id.</param>
    /// <param name="swStart">The instance's start time.</param>
    /// <param name="entry">The entry.</param>
    /// <param name="swMajor">The instance's SolidWorks major revision, when known: recorded in its section (a section without one gets it).</param>
    /// <returns>The new journal.</returns>
    /// <exception cref="ArgumentException">An entry with the same id is already in the journal.</exception>
    public JournalDocument WithEntry(int swPid, DateTimeOffset swStart, JournalEntry entry, int? swMajor = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Instances.Any(i => i.Entries.Any(e => e.Id == entry.Id)))
            throw new ArgumentException($"The journal already has an entry '{entry.Id}'.", nameof(entry));
        var section = Find(swPid, swStart);
        var updated = section is null
            ? new JournalInstance(swPid, swStart, [entry], swMajor)
            : section with { Entries = [.. section.Entries, entry], SwMajor = section.SwMajor ?? swMajor };
        return this with { Instances = [.. Instances.Where(i => !ReferenceEquals(i, section)), updated] };
    }

    /// <summary>This journal without some of an instance's entries (their state was restored normally); a section left empty goes.</summary>
    /// <param name="swPid">The instance's process id.</param>
    /// <param name="swStart">The instance's start time.</param>
    /// <param name="entryIds">The entries' ids; ids not there are ignored.</param>
    /// <returns>The new journal; unchanged when none of the ids is there.</returns>
    public JournalDocument WithoutEntries(int swPid, DateTimeOffset swStart, IReadOnlyCollection<string> entryIds)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        var section = Find(swPid, swStart);
        if (section is null || !section.Entries.Any(e => entryIds.Contains(e.Id)))
            return this;
        var kept = section.Entries.Where(e => !entryIds.Contains(e.Id)).ToList();
        var others = Instances.Where(i => !ReferenceEquals(i, section));
        return this with { Instances = kept.Count == 0 ? [.. others] : [.. others.Append(section with { Entries = kept })] };
    }

    /// <summary>This journal without the sections <paramref name="gone"/> picks (instances that no longer run).</summary>
    /// <param name="gone">Whether a section's instance is gone.</param>
    /// <returns>The new journal; the same one when nothing is dropped.</returns>
    public JournalDocument WithoutInstances(Func<JournalInstance, bool> gone)
    {
        ArgumentNullException.ThrowIfNull(gone);
        var kept = Instances.Where(i => !gone(i)).ToList();
        return kept.Count == Instances.Count ? this : this with { Instances = kept };
    }
}

/// <summary>One SolidWorks instance's entries.</summary>
/// <param name="SwPid">The instance's process id.</param>
/// <param name="SwStart">The instance's process start time (with the id, it names one process even when ids are reused).</param>
/// <param name="Entries">Its entries, oldest first.</param>
/// <param name="SwMajor">
/// The instance's SolidWorks major revision (the first part of <c>RevisionNumber</c>, 32 for 2024), or null
/// when not known (a Phase A journal never wrote it). Each major keeps its own user preferences, so a
/// preference entry is only ever replayed on an instance of the same major (SPEC/02 §7.2).
/// </param>
public sealed record JournalInstance(
    int SwPid,
    DateTimeOffset SwStart,
    IReadOnlyList<JournalEntry> Entries,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SwMajor = null)
{
    /// <summary>Whether this section belongs to the given instance.</summary>
    /// <param name="swPid">The process id.</param>
    /// <param name="swStart">The process start time.</param>
    /// <returns>True when both match.</returns>
    public bool IsFor(int swPid, DateTimeOffset swStart) => SwPid == swPid && SwStart == swStart;
}

/// <summary>One journaled state change. The <c>kind</c> property names the entry type.</summary>
/// <param name="Id">A unique id, used to remove the entry when the state is restored.</param>
/// <param name="At">When it was written.</param>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(DocumentVisibleEntry), "documentVisible")]
[JsonDerivedType(typeof(HiddenOpenEntry), "hiddenOpen")]
[JsonDerivedType(typeof(ScopedHiddenOpenEntry), "scopedHiddenOpen")]
[JsonDerivedType(typeof(PendingNeutralImportEntry), "pendingNeutralImport")]
[JsonDerivedType(typeof(GraphicsEntry), "graphics")]
[JsonDerivedType(typeof(CommandInProgressEntry), "commandInProgress")]
[JsonDerivedType(typeof(PreferenceEntry), "preference")]
public abstract record JournalEntry(string Id, DateTimeOffset At)
{
    /// <summary>A fresh entry id.</summary>
    /// <returns>A GUID in "N" format.</returns>
    public static string NewId() => Guid.NewGuid().ToString("N");
}

/// <summary>
/// Written before a <c>DocumentVisible</c> toggle; replay sets the old value back.
/// </summary>
/// <param name="Id">The entry id.</param>
/// <param name="At">When it was written.</param>
/// <param name="Type">The document type toggled (<c>swDocumentTypes_e</c> value).</param>
/// <param name="Old">The value before the toggle.</param>
public sealed record DocumentVisibleEntry(string Id, DateTimeOffset At, int Type, bool Old) : JournalEntry(Id, At);

/// <summary>
/// Written before a hidden open; replay closes, with <c>QuitDoc</c>, every document not in
/// <paramref name="OpenBefore"/> that is invisible and not referenced by a visible document
/// (SPEC/01 §6).
/// </summary>
/// <param name="Id">The entry id.</param>
/// <param name="At">When it was written.</param>
/// <param name="Path">The Windows path being opened.</param>
/// <param name="OpenBefore">The Windows paths of the documents open before the open, other than ones the worker itself left open hidden.</param>
public record HiddenOpenEntry(string Id, DateTimeOffset At, string Path, IReadOnlyList<string> OpenBefore) : JournalEntry(Id, At);

/// <summary>A hidden open whose cleanup is limited to its proven file scope and observed inventory.</summary>
/// <param name="Id">The transaction id, shared with the visibility record.</param>
/// <param name="At">When the open was dispatched.</param>
/// <param name="Path">The target's Windows path.</param>
/// <param name="OpenBefore">The paths already open before the open.</param>
/// <param name="Scope">The recorded and search-resolved dependencies plus the target.</param>
/// <param name="OwnedPaths">The observed newcomers within scope, or null while the call is in flight.</param>
public sealed record ScopedHiddenOpenEntry(string Id, DateTimeOffset At, string Path, IReadOnlyList<string> OpenBefore,
    IReadOnlyList<string> Scope, IReadOnlyList<string>? OwnedPaths = null) : HiddenOpenEntry(Id, At, Path, OpenBefore);

/// <summary>
/// Written before importing into an empty instance. Recovery may identify candidates for reporting
/// but never assumes that a document still belongs to a dead worker.
/// </summary>
/// <param name="Id">The entry id.</param>
/// <param name="At">When it was written.</param>
/// <param name="Source">The private STEP input path.</param>
/// <param name="ExpectedTitle">The expected SolidWorks title, for diagnostics only.</param>
public sealed record PendingNeutralImportEntry(string Id, DateTimeOffset At, string Source, string ExpectedTitle)
    : JournalEntry(Id, At);

/// <summary>
/// Written before a graphics or FeatureManager update setting is turned off on a document (SPEC/02 §7.2;
/// <c>Kit.Batch</c> later, the Debug <c>setGraphics</c> test job in Phase B). Replay sets the old values
/// back on that document if it is still open; a closed document needs nothing.
/// </summary>
/// <param name="Id">The entry id.</param>
/// <param name="At">When it was written.</param>
/// <param name="Doc">The document: its Windows path, or its title when it was never saved.</param>
/// <param name="Target">The setting (the JSON name is <c>target</c>: <c>kind</c> names the entry type).</param>
/// <param name="Old">
/// The values before: for <see cref="GraphicsTarget.View"/> one per model view of the document, in
/// order (<c>IModelView.EnableGraphicsUpdate</c>); for the FeatureManager settings exactly one.
/// </param>
public sealed record GraphicsEntry(string Id, DateTimeOffset At, string Doc, GraphicsTarget Target, IReadOnlyList<bool> Old) : JournalEntry(Id, At);

/// <summary>Written before <c>ISldWorks.CommandInProgress</c> is set (SPEC/02 §7.2); replay sets the old value (spike 6: a killed setter's <c>true</c> can stay up to 33 s).</summary>
/// <param name="Id">The entry id.</param>
/// <param name="At">When it was written.</param>
/// <param name="Old">The value before.</param>
public sealed record CommandInProgressEntry(string Id, DateTimeOffset At, bool Old) : JournalEntry(Id, At);

/// <summary>
/// Written before a SolidWorks user preference is changed (SPEC/02 §7.2). Replay sets the old value and
/// reads it back; a value that does not take is left in the journal (replay then ends <c>left_open</c>).
/// </summary>
/// <param name="Id">The entry id.</param>
/// <param name="At">When it was written.</param>
/// <param name="ValueType">Which family of calls (<c>SetUserPreferenceToggle</c>, <c>…IntegerValue</c>, <c>…DoubleValue</c>, <c>…StringValue</c>).</param>
/// <param name="Preference">The preference's id (a <c>swUserPreferenceToggle_e</c>, <c>…IntegerValue_e</c>, <c>…DoubleValue_e</c> or <c>…StringValue_e</c> value).</param>
/// <param name="Old">The value before: a JSON boolean, whole number, number or string, as <paramref name="ValueType"/> says.</param>
/// <param name="Watch">
/// Written around a snippet for a watched option rather than for a change SW-Agent asked for: it is removed when the snippet
/// returns, so one that stays was left by a snippet that failed or a worker that died.
/// </param>
/// <param name="Owed">A restore failed: the user is told, and it is retried while the worker is idle and at each job.</param>
/// <param name="Says">The option in SolidWorks' own words, its old value and where to change it, when SW-Agent knows them.</param>
/// <param name="Left">The value SW-Agent left, when it knows it: it restores only while the option still reads that.</param>
/// <param name="Orphaned">A snippet's entry whose SolidWorks has closed: the option is read and reported, never set.</param>
public sealed record PreferenceEntry(string Id, DateTimeOffset At, PreferenceType ValueType, int Preference, JsonElement Old,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Watch = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Owed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Says = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Left = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Orphaned = false) : JournalEntry(Id, At)
{
    /// <summary>Whether <paramref name="value"/> is a value of <paramref name="type"/>.</summary>
    /// <param name="type">The preference's type.</param>
    /// <param name="value">The value.</param>
    /// <returns>True for a boolean of a toggle, a 32-bit whole number of an integer, a finite number of a double, a string of a string.</returns>
    public static bool IsValueOf(PreferenceType type, JsonElement value) => type switch
    {
        PreferenceType.Toggle => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        PreferenceType.IntegerValue => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
        PreferenceType.DoubleValue => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && double.IsFinite(d),
        PreferenceType.StringValue => value.ValueKind == JsonValueKind.String,
        _ => false,
    };

    /// <summary>Whether two values of <paramref name="type"/> are the same setting (a double read back may differ in its last bits).</summary>
    /// <param name="type">The preference's type.</param>
    /// <param name="a">One value.</param>
    /// <param name="b">The other.</param>
    /// <returns>True when they are equal.</returns>
    public static bool SameValue(PreferenceType type, JsonElement a, JsonElement b)
    {
        if (!IsValueOf(type, a) || !IsValueOf(type, b))
            return false;
        return type switch
        {
            PreferenceType.Toggle => a.GetBoolean() == b.GetBoolean(),
            PreferenceType.IntegerValue => a.GetInt32() == b.GetInt32(),
            PreferenceType.DoubleValue => Math.Abs(a.GetDouble() - b.GetDouble()) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(a.GetDouble()), Math.Abs(b.GetDouble()))),
            _ => string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal),
        };
    }

    /// <summary>A value as JSON.</summary>
    /// <param name="value">A <see cref="bool"/>, <see cref="int"/>, <see cref="double"/> or <see cref="string"/>.</param>
    /// <returns>The JSON value.</returns>
    public static JsonElement ToJson(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = value switch
        {
            bool b => b ? "true" : "false",
            int i => i.ToString(CultureInfo.InvariantCulture),
            double d when double.IsFinite(d) => d.ToString("R", CultureInfo.InvariantCulture),
            string s => JsonSerializer.Serialize(s, JournalJsonContext.Default.String),
            _ => throw new ArgumentException($"A preference value is a bool, an int, a finite double or a string (got {value.GetType().Name}).", nameof(value)),
        };
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}

/// <summary>A graphics or FeatureManager update setting of a document (SPEC/02 §7.2).</summary>
[JsonConverter(typeof(StrictStringEnumConverter<GraphicsTarget>))]
public enum GraphicsTarget
{
    /// <summary><c>IModelView.EnableGraphicsUpdate</c>, on every model view of the document.</summary>
    [JsonStringEnumMemberName("view")]
    View,

    /// <summary><c>IFeatureManager.EnableFeatureTree</c>.</summary>
    [JsonStringEnumMemberName("featureTree")]
    FeatureTree,

    /// <summary><c>IFeatureManager.EnableFeatureTreeWindow</c>.</summary>
    [JsonStringEnumMemberName("featureTreeWindow")]
    FeatureTreeWindow,
}

/// <summary>The type of a SolidWorks user preference, which picks its get and set calls.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<PreferenceType>))]
public enum PreferenceType
{
    /// <summary><c>Get/SetUserPreferenceToggle</c>: a boolean.</summary>
    [JsonStringEnumMemberName("toggle")]
    Toggle,

    /// <summary><c>Get/SetUserPreferenceIntegerValue</c>: a whole number.</summary>
    [JsonStringEnumMemberName("integer")]
    IntegerValue,

    /// <summary><c>Get/SetUserPreferenceDoubleValue</c>: a number.</summary>
    [JsonStringEnumMemberName("double")]
    DoubleValue,

    /// <summary><c>Get/SetUserPreferenceStringValue</c>: a string.</summary>
    [JsonStringEnumMemberName("string")]
    StringValue,
}

/// <summary>Source-generated JSON metadata for the journal.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    AllowOutOfOrderMetadataProperties = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(JournalDocument))]
[JsonSerializable(typeof(string))]
internal sealed partial class JournalJsonContext : JsonSerializerContext;
