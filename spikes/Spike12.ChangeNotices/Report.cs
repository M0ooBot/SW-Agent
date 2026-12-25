using System.Text;
using System.Text.Json;

namespace SwAgent.Spikes.Spike12;

/// <summary>One document in one case. The event lists are what arrived between the change starting and the check (window),
/// after the check until the full read (late), and while the observer's own baseline read ran (ownRead).</summary>
public sealed record DocResult(string Document, bool WasDirty, bool Content, bool State, bool Cheap, bool Visible, bool Selection, bool FeatureCount,
    bool Membership, string? Unreadable, string[] Window, string[] Late, string[] OwnRead)
{
    /// <summary>The product's full read would report this document as changed.</summary>
    public bool FullSees => Content || State || Cheap || Visible || Selection || Membership || Unreadable is not null;

    /// <summary>The proposal would read this document again: a notice, a changed stamp, flag or configuration, or a new document.</summary>
    public bool Reread => Window.Length > 0 || Cheap || Membership;

    public bool Miss => FullSees && !Reread;

    /// <summary>Still missed when the check also re-reads selection, visibility and feature count.</summary>
    public bool MissWithExtras => Miss && !Selection && !Visible && !FeatureCount;

    public bool FalseAlarm => !FullSees && Reread;

    // Notices a selection or a view switch raises by itself: a change made without selecting might raise none of them.
    private static readonly string[] Incidental =
    [
        "NewSelectionNotify", "ClearSelectionsNotify", "UserSelectionPreNotify", "UserSelectionPostNotify", "DynamicHighlightNotify",
        "ActiveViewChangeNotify",
    ];

    /// <summary>Caught, but by nothing more than an incidental notice.</summary>
    public bool Weak => FullSees && Reread && !Cheap && !Membership && Window.All(Incidental.Contains);

    public string Differences => string.Join("+", new[]
    {
        Content ? "content" : null, State || Cheap ? "stamp/flag/config" : null, Visible ? "visible" : null, Selection ? "selection" : null,
        FeatureCount ? "featureCount" : null, Membership ? "membership" : null, Unreadable is null ? null : "unreadable",
    }.Where(s => s is not null));
}

public sealed record Row(string Case, string Group, string Victim, string State, string Mode, bool Control, string? Failure,
    string Before, string After, double ChangeMs, double? FirstNoticeMs, double? LastNoticeMs, string[] AppEvents, DocResult[] Documents)
{
    public bool Applied => Control || Before != After;

    public DocResult[] Misses => Documents.Where(d => d.Miss).ToArray();

    /// <summary>The change happened and no document's full read differs: the comparison itself is blind to it.</summary>
    public bool Unseen => !Control && Failure is null && Applied && !Documents.Any(d => d.FullSees);

    public string Verdict => Failure is not null && !Applied ? "failed"
        : Misses.Length > 0 ? "MISS"
        : !Applied ? "not-applied"
        : Control ? (Documents.Any(d => d.FalseAlarm) ? "alarm" : "quiet")
        : Unseen ? (Documents.Any(d => d.Reread) ? "full-read-blind" : "nothing-sees")
        : Documents.Any(d => d.Weak) ? "weak"
        : "caught";
}

public static class Report
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    public static readonly JsonSerializerOptions Line = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static List<Row> ReadRows(string jsonl) => File.ReadAllLines(jsonl).Where(l => l.Length > 0)
        .Select(l => JsonSerializer.Deserialize<Row>(l, Line)!).ToList();

    public static string Markdown(IReadOnlyList<Row> rows)
    {
        var text = new StringBuilder("# Change notices against the full read\n\n");
        var misses = rows.SelectMany(r => r.Misses.Select(d => (r, d))).ToList();
        text.AppendLine($"## Misses: {misses.Count} (the full read sees a change; no notice, and stamp, save flag and configuration unchanged)\n");
        if (misses.Count > 0)
        {
            text.AppendLine("| Case | State | Mode | Document | Full read differs in | Caught by also reading selection/visible/feature count | Late notices |");
            text.AppendLine("|---|---|---|---|---|---|---|");
            foreach (var (r, d) in misses)
                text.AppendLine($"| {r.Case} | {r.State} | {r.Mode} | {d.Document} | {d.Differences} | {(d.MissWithExtras ? "no" : "yes")} | {string.Join(", ", d.Late.Distinct())} |");
        }

        text.AppendLine("\n## Caught only by a selection or view notice (weak: the same change made without selecting might be missed)\n");
        text.AppendLine("| Case | State | Mode | Document: notices |\n|---|---|---|---|");
        foreach (var r in rows.Where(r => r.Verdict == "weak"))
            text.AppendLine($"| {r.Case} | {r.State} | {r.Mode} | {string.Join("; ", r.Documents.Where(d => d.Weak).Select(d => d.Document + ": " + string.Join(", ", d.Window.Distinct())))} |");

        text.AppendLine("\n## Changes the full read itself does not see\n");
        text.AppendLine("| Case | State | Mode | Notices on any document | Read back before → after |\n|---|---|---|---|---|");
        foreach (var r in rows.Where(r => r.Unseen))
            text.AppendLine($"| {r.Case} | {r.State} | {r.Mode} | {string.Join(", ", r.Documents.SelectMany(d => d.Window.Distinct().Select(e => d.Document + ":" + e)))} | {Cut(r.Before)} → {Cut(r.After)} |");

        text.AppendLine("\n## Failed or not applied (no evidence either way)\n");
        text.AppendLine("| Case | State | Mode | Why |\n|---|---|---|---|");
        foreach (var r in rows.Where(r => r.Verdict is "failed" or "not-applied"))
            text.AppendLine($"| {r.Case} | {r.State} | {r.Mode} | {Cut(r.Failure ?? "the read-back did not change")} |");

        var columns = rows.Select(r => r.State + "/" + r.Mode).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();
        text.AppendLine("\n## Matrix\n");
        text.AppendLine("| Case | " + string.Join(" | ", columns) + " | Notices on the victim | Other documents changed |");
        text.AppendLine("|---|" + string.Concat(columns.Select(_ => "---|")) + "---|---|");
        foreach (var group in rows.GroupBy(r => r.Case))
        {
            var cells = columns.Select(c => group.FirstOrDefault(r => r.State + "/" + r.Mode == c)?.Verdict ?? "");
            var events = group.SelectMany(r => r.Documents.Where(d => d.Document == r.Victim).SelectMany(d => d.Window)).Distinct().Order(StringComparer.Ordinal);
            var others = group.SelectMany(r => r.Documents.Where(d => d.Document != r.Victim && d.FullSees).Select(d => d.Document)).Distinct();
            text.AppendLine($"| {group.Key} | {string.Join(" | ", cells)} | {string.Join(", ", events)} | {string.Join(", ", others)} |");
        }

        text.AppendLine("\n## False alarms (a document read again although its full read did not differ)\n");
        var controls = rows.Where(r => r.Control && r.Failure is null).ToList();
        text.AppendLine($"No-change controls: {controls.Count} runs, {controls.Count(r => r.Documents.Any(d => d.FalseAlarm))} with an alarm, " +
            $"{controls.Sum(r => r.Documents.Count(d => d.FalseAlarm))} of {controls.Sum(r => r.Documents.Length)} document checks.\n");
        text.AppendLine("| Control | State | Mode | Document: notices |\n|---|---|---|---|");
        foreach (var r in controls.Where(r => r.Documents.Any(d => d.FalseAlarm)))
            text.AppendLine($"| {r.Case} | {r.State} | {r.Mode} | {string.Join("; ", r.Documents.Where(d => d.FalseAlarm).Select(d => d.Document + ": " + string.Join(", ", d.Window.Distinct())))} |");
        var all = rows.Where(r => r.Failure is null).SelectMany(r => r.Documents).ToList();
        text.AppendLine($"\nOver all runs: {all.Count(d => d.FalseAlarm)} of {all.Count} document checks were false alarms; " +
            $"{all.Count(d => d.Reread)} would be read again ({(all.Count == 0 ? 0 : 100.0 * all.Count(d => d.Reread) / all.Count):F0}%).");

        var own = rows.SelectMany(r => r.Documents.SelectMany(d => d.OwnRead)).GroupBy(e => e).OrderByDescending(g => g.Count());
        text.AppendLine("\nNotices raised by the observer's own full read: " + (own.Any() ? string.Join(", ", own.Select(g => $"{g.Key} ×{g.Count()}")) : "none") + ".");
        var late = rows.SelectMany(r => r.Documents.Where(d => d.Late.Length > 0).Select(d => $"{r.Case} {r.State}/{r.Mode} {d.Document}: {string.Join(", ", d.Late.Distinct())}")).ToList();
        text.AppendLine($"\n## Notices that arrived after the check: {late.Count}\n");
        foreach (var line in late)
            text.AppendLine("- " + line);
        return text.ToString();
    }

    private static string Cut(string value) => (value.Length > 120 ? value[..120] + "…" : value).Replace("|", "/").Replace("\r", " ").Replace("\n", " ");

    /// <summary>The rows, the table and one JSON result beside them.</summary>
    public static void Write(string folder, object meta, IReadOnlyList<Row> rows, object? delivery, object? cost)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(new { meta, delivery, cost, rows }, Options));
        var text = new StringBuilder(rows.Count > 0 ? Markdown(rows) : "# Change notices\n");
        foreach (var (name, value) in new[] { ("Delivery", delivery), ("Cost", cost) })
        {
            if (value is not null)
                text.Append("\n## ").Append(name).Append("\n\n```json\n").Append(JsonSerializer.Serialize(value, Options)).Append("\n```\n");
        }
        File.WriteAllText(Path.Combine(folder, "result.md"), text.ToString());
    }
}
