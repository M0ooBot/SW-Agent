using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SwAgent.Core.Ipc;

/// <summary>How many times one rule was relaxed (SPEC/11 §9 item 4).</summary>
/// <param name="RuleId">The rule's registry id.</param>
/// <param name="Count">How many waived changes, or observed reads, relaxed it.</param>
public sealed record MonitorRuleCount(string RuleId, long Count);

/// <summary>
/// The SPEC/11 measures for one local day (SPEC/11 §9 item 4): the direct-COM advisories the shell hooks showed, the changes that
/// ran with a waived rule and the observed reads, each relaxed rule counted by id. A falling direct-COM count is the measure of
/// success of the safety modes.
/// </summary>
/// <param name="Day">The local day counted, the day of the timing log they come from.</param>
/// <param name="DirectCom">Direct-COM advisories shown.</param>
/// <param name="WaivedChanges">Changes whose act ran with at least one waived rule.</param>
/// <param name="ObservedReads">Observed reads that ran.</param>
/// <param name="Waived">The waived changes' rules, most frequent first.</param>
/// <param name="Observed">The observed reads' rules, most frequent first.</param>
public sealed record MonitorSafety(DateOnly Day, long DirectCom, long WaivedChanges, long ObservedReads,
    IReadOnlyList<MonitorRuleCount> Waived, IReadOnlyList<MonitorRuleCount> Observed)
{
    /// <summary>Nothing counted yet on <paramref name="day"/>.</summary>
    /// <param name="day">The day.</param>
    /// <returns>The empty counts.</returns>
    public static MonitorSafety Empty(DateOnly day) => new(day, 0, 0, 0, [], []);
}

/// <summary>
/// Counts the SPEC/11 measures (SPEC/11 §9 item 4) from timing-log lines or as they happen. The bridge appends one
/// <see cref="Kind"/> line per waived change and per observed read to the timing log, beside the <see cref="DirectComFlag"/> flag
/// lines, so the live monitor and <c>SwAgent.Smoke --timing-report</c> count the same records. Each change, read and advisory is
/// counted once, by its id. Not thread-safe.
/// </summary>
public sealed class SafetyTally
{
    /// <summary>The timing-log <c>kind</c> of a safety line.</summary>
    public const string Kind = "safety";

    /// <summary>The <c>event</c> of a change whose act ran with at least one waived rule.</summary>
    public const string WaivedChange = "waived_change";

    /// <summary>The <c>event</c> of an observed read that ran.</summary>
    public const string ObservedRead = "observed_read";

    /// <summary>The flag a shell hook's direct-COM advisory records (DESIGN.md §13.3).</summary>
    public const string DirectComFlag = "direct_com";

    private readonly HashSet<string> _advisories = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _waived = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _observed = new(StringComparer.Ordinal);

    /// <summary>Direct-COM advisories counted.</summary>
    public long DirectCom { get; private set; }

    /// <summary>Waived changes counted.</summary>
    public long WaivedChanges => _changes.Count;

    /// <summary>Observed reads counted.</summary>
    public long ObservedReads => _reads.Count;

    /// <summary>Counts an advisory, once per source id (an advisory without one is always counted).</summary>
    /// <param name="sourceId">The advisory file's id, or null.</param>
    /// <returns>Whether it was counted now.</returns>
    public bool AddDirectCom(string? sourceId)
    {
        if (sourceId is { Length: > 0 } && !_advisories.Add(sourceId))
            return false;
        DirectCom++;
        return true;
    }

    /// <summary>Counts a waived change and its rules, once per change id.</summary>
    /// <param name="id">The change id.</param>
    /// <param name="ruleIds">The rules it waived.</param>
    /// <returns>Whether it was counted now.</returns>
    public bool AddWaivedChange(string id, IEnumerable<string> ruleIds) => Add(_changes, _waived, id, ruleIds);

    /// <summary>Counts an observed read and its rules, once per read id.</summary>
    /// <param name="id">The read id.</param>
    /// <param name="ruleIds">The rules it relaxed.</param>
    /// <returns>Whether it was counted now.</returns>
    public bool AddObservedRead(string id, IEnumerable<string> ruleIds) => Add(_reads, _observed, id, ruleIds);

    /// <summary>
    /// Counts one timing-log line when it is a <see cref="DirectComFlag"/> flag or a <see cref="Kind"/> line. Returns false for any
    /// other line, a malformed one included.
    /// </summary>
    /// <param name="line">One JSON line of the timing log.</param>
    /// <returns>Whether the line was a safety measure (counted now or before).</returns>
    public bool TryAddLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line) ||
            !line.Contains(DirectComFlag, StringComparison.Ordinal) && !line.Contains(Kind, StringComparison.Ordinal))
            return false;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            switch (Text(root, "kind"))
            {
                case "flag" when Text(root, "flag") == DirectComFlag:
                    AddDirectCom(Text(root, "sourceId"));
                    return true;
                case Kind when Text(root, "id") is { Length: > 0 } id:
                    var rules = root.TryGetProperty("ruleIds", out var values) && values.ValueKind == JsonValueKind.Array
                        ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToArray()
                        : [];
                    switch (Text(root, "event"))
                    {
                        case WaivedChange:
                            AddWaivedChange(id, rules);
                            return true;
                        case ObservedRead:
                            AddObservedRead(id, rules);
                            return true;
                        default:
                            return false;
                    }
                default:
                    return false;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The counts, as the monitor carries them.</summary>
    /// <param name="day">The day they cover.</param>
    /// <returns>The snapshot.</returns>
    public MonitorSafety Snapshot(DateOnly day) => new(day, DirectCom, WaivedChanges, ObservedReads, Counts(_waived), Counts(_observed));

    /// <summary>The timing report's section: the direct-COM count, then the waived changes and observed reads by rule id.</summary>
    /// <returns>The section's lines, each ending in a new line.</returns>
    public string Render()
    {
        var text = new StringBuilder();
        text.AppendLine("Safety modes (SPEC/11)");
        Row("direct-COM advisories", DirectCom);
        Row("waived changes", WaivedChanges);
        foreach (var rule in Counts(_waived))
            Row("  " + rule.RuleId, rule.Count);
        Row("observed reads", ObservedReads);
        foreach (var rule in Counts(_observed))
            Row("  " + rule.RuleId, rule.Count);
        return text.ToString();

        void Row(string label, long count) => text.AppendLine(CultureInfo.InvariantCulture, $"  {label,-44} {count,6}");
    }

    private static bool Add(HashSet<string> ids, Dictionary<string, long> rules, string id, IEnumerable<string> ruleIds)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(ruleIds);
        if (!ids.Add(id))
            return false;
        foreach (var rule in ruleIds.Where(rule => rule.Length > 0).Distinct(StringComparer.Ordinal))
            rules[rule] = rules.GetValueOrDefault(rule) + 1;
        return true;
    }

    private static MonitorRuleCount[] Counts(Dictionary<string, long> rules) =>
        [.. rules.OrderByDescending(rule => rule.Value).ThenBy(rule => rule.Key, StringComparer.Ordinal).Select(rule => new MonitorRuleCount(rule.Key, rule.Value))];

    private static string? Text(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
