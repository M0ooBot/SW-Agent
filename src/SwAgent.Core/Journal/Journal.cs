using System.Text.Json.Serialization;

namespace SwAgent.Core.Journal;

/// <summary>
/// The worker's write-ahead journal, <c>&lt;data root&gt;\journal.json</c> (DESIGN.md §7.5; Phase A
/// subset, SPEC/01 §6): every SolidWorks-side state the worker changes, recorded before it changes
/// it, for one SolidWorks instance (process id and start time). Immutable; the With methods return
/// a new document for <see cref="JournalStore.Save"/>.
/// </summary>
/// <param name="Version">The schema version (<see cref="CurrentVersion"/>).</param>
/// <param name="SwPid">The SolidWorks process the entries belong to.</param>
/// <param name="SwStart">That process's start time.</param>
/// <param name="Entries">The entries, oldest first.</param>
public sealed record JournalDocument(int Version, int SwPid, DateTimeOffset SwStart, IReadOnlyList<JournalEntry> Entries)
{
    /// <summary>The schema version this build writes and reads.</summary>
    public const int CurrentVersion = 1;

    /// <summary>An empty journal for one SolidWorks instance.</summary>
    /// <param name="swPid">The process id.</param>
    /// <param name="swStart">The process start time.</param>
    /// <returns>The journal.</returns>
    public static JournalDocument Empty(int swPid, DateTimeOffset swStart) => new(CurrentVersion, swPid, swStart, []);

    /// <summary>Whether this journal belongs to the given SolidWorks instance.</summary>
    /// <param name="swPid">The process id.</param>
    /// <param name="swStart">The process start time.</param>
    /// <returns>True when both match.</returns>
    public bool IsFor(int swPid, DateTimeOffset swStart) => SwPid == swPid && SwStart == swStart;

    /// <summary>This journal if it belongs to the instance, else an empty one for it: entries for another instance are dropped.</summary>
    /// <param name="swPid">The process id.</param>
    /// <param name="swStart">The process start time.</param>
    /// <returns>The journal for the instance.</returns>
    public JournalDocument ForInstance(int swPid, DateTimeOffset swStart) =>
        IsFor(swPid, swStart) ? this : Empty(swPid, swStart);

    /// <summary>This journal with one more entry.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The new journal.</returns>
    public JournalDocument WithEntry(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Entries.Any(e => e.Id == entry.Id))
            throw new ArgumentException($"The journal already has an entry '{entry.Id}'.", nameof(entry));
        return this with { Entries = [.. Entries, entry] };
    }

    /// <summary>This journal without an entry (state restored normally).</summary>
    /// <param name="entryId">The entry's id.</param>
    /// <returns>The new journal; unchanged when there is no such entry.</returns>
    public JournalDocument WithoutEntry(string entryId) =>
        this with { Entries = [.. Entries.Where(e => e.Id != entryId)] };
}

/// <summary>One journaled state change. The <c>kind</c> property names the entry type.</summary>
/// <param name="Id">A unique id, used to remove the entry when the state is restored.</param>
/// <param name="At">When it was written.</param>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(DocumentVisibleEntry), "documentVisible")]
[JsonDerivedType(typeof(HiddenOpenEntry), "hiddenOpen")]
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
/// <param name="OpenBefore">The Windows paths of the documents open before the open.</param>
public sealed record HiddenOpenEntry(string Id, DateTimeOffset At, string Path, IReadOnlyList<string> OpenBefore) : JournalEntry(Id, At);

/// <summary>Source-generated JSON metadata for the journal.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    AllowOutOfOrderMetadataProperties = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(JournalDocument))]
internal sealed partial class JournalJsonContext : JsonSerializerContext;
