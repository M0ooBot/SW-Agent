using System.Text.Json.Serialization;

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
    /// <returns>The new journal.</returns>
    /// <exception cref="ArgumentException">An entry with the same id is already in the journal.</exception>
    public JournalDocument WithEntry(int swPid, DateTimeOffset swStart, JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Instances.Any(i => i.Entries.Any(e => e.Id == entry.Id)))
            throw new ArgumentException($"The journal already has an entry '{entry.Id}'.", nameof(entry));
        var section = Find(swPid, swStart);
        var updated = section is null
            ? new JournalInstance(swPid, swStart, [entry])
            : section with { Entries = [.. section.Entries, entry] };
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
public sealed record JournalInstance(int SwPid, DateTimeOffset SwStart, IReadOnlyList<JournalEntry> Entries)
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
