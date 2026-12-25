using System.Text;
using System.Text.Json;

namespace SwAgent.Spikes.Spike12;

/// <summary>
/// One notice on a document. <paramref name="Phase"/>: <c>before</c> the change call, <c>during</c> it, <c>after</c> it and before
/// the first check ended, in the <c>gap</c> between the first check and the mode being restored, or once the mode was
/// <c>restored</c>. <paramref name="Ms"/> is counted from the end of the change call.
/// </summary>
public sealed record NoticeAt(string Event, string Phase, double Ms);

/// <summary>
/// One document in one run. <c>Cheap</c> is what the last check saw of stamp, save flag and configuration against the baseline,
/// <c>CheapFirst</c> what the first check (mode not yet restored) saw. <c>Late</c> arrived after the last check.
/// </summary>
public sealed record DocResult(string Document, bool WasDirty, bool Content, bool State, bool Cheap, bool CheapFirst, bool Visible,
    bool Selection, bool FeatureCount, bool Membership, bool Renamed, string? BaselineError, string? AfterError,
    NoticeAt[] Notices, string[] Late, string[] OwnRead)
{
    /// <summary>The baseline could not be read, so nothing can be said about this document, whatever the second read did.</summary>
    public bool NoEvidence => BaselineError is not null;

    public bool Unreadable => BaselineError is null && AfterError is not null;

    /// <summary>The product's full read would report this document as changed.</summary>
    public bool FullSees => !NoEvidence && (Content || State || Cheap || Visible || Selection || Membership || Renamed || Unreadable);

    /// <summary>The notices that count: none from before the change call.</summary>
    public string[] Counted => Notices.Where(n => n.Phase != "before").Select(n => n.Event).Distinct().ToArray();

    /// <summary>The proposal would read this document again: a notice, a changed stamp, flag or configuration, or a new document.</summary>
    public bool Reread => Counted.Length > 0 || Cheap || Membership;

    public bool Miss => FullSees && !Reread;

    /// <summary>A check made before the mode was restored would have missed it.</summary>
    public bool FirstMiss => FullSees && !(CheapFirst || Membership || Notices.Any(n => n.Phase is "during" or "after"));

    /// <summary>Still missed when the check also re-reads selection, visibility, feature count and path.</summary>
    public bool MissWithExtras => Miss && !Selection && !Visible && !FeatureCount && !Renamed;

    public bool FalseAlarm => !NoEvidence && !FullSees && Reread;

    private bool NoticesOnly => FullSees && !Cheap && !Membership && Counted.Length > 0;

    // Notices a selection or a view switch raises by itself: a change made without selecting might raise none of them.
    private static readonly string[] Incidental =
    [
        "NewSelectionNotify", "ClearSelectionsNotify", "UserSelectionPreNotify", "UserSelectionPostNotify", "DynamicHighlightNotify",
        "ActiveViewChangeNotify",
    ];

    /// <summary>Caught by nothing but notices that the matching no-change control raises too, or a selection or view switch.</summary>
    public bool Weak(IReadOnlySet<string> control) => NoticesOnly && Counted.All(e => control.Contains(e) || Incidental.Contains(e));

    /// <summary>Caught only by events that the worker's sink refuses to subscribe today.</summary>
    public bool ByReferenceOnly => NoticesOnly && Counted.All(Report.ByReference.Contains);

    public bool ModifyOnly => NoticesOnly && Counted.All(e => e == "ModifyNotify");

    /// <summary>Whether the events the worker's unrestricted write route subscribes today, plus the cheap check, would catch it.</summary>
    public bool CaughtByWriteRoute => Cheap || Membership || Counted.Any(Report.WriteRouteEvents.Contains);

    /// <summary>The same with the widest set any part of the worker subscribes today.</summary>
    public bool CaughtByWorker => Cheap || Membership || Counted.Any(Report.WorkerEvents.Contains);

    public string Differences => string.Join("+", new[]
    {
        Content ? "content" : null, State || Cheap ? "stamp/flag/config" : null, Visible ? "visible" : null, Selection ? "selection" : null,
        FeatureCount ? "featureCount" : null, Membership ? "membership" : null, Renamed ? "path" : null, Unreadable ? "unreadable" : null,
    }.Where(s => s is not null));
}

/// <summary>One run of one case. <paramref name="Subject"/> is the document the change is made to and read back from.</summary>
public sealed record Row(string Case, string Group, string Victim, string Subject, string State, string Mode, bool Active, bool Control,
    string? Failure, string Before, string After, double ChangeMs, string[] AppEvents, string? ActiveBefore, string? ActiveAfter,
    DocResult[] Documents)
{
    public string Key => Case + "|" + State + "|" + Mode;

    public bool Applied => Control || Before != After;

    public DocResult[] Misses => Documents.Where(d => d.Miss).ToArray();

    public DocResult? Own => Documents.FirstOrDefault(d => d.Document == Subject);

    /// <summary>A clean run of a real change whose own document the full read does not report: the comparison is blind to it.</summary>
    public bool FullReadMissesOwnChange => !Control && Failure is null && Applied && Own is { NoEvidence: false, FullSees: false };

    public bool Evidence => Failure is null && !Documents.Any(d => d.NoEvidence);
}

public static class Report
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    public static readonly JsonSerializerOptions Line = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public const string Complete = "COMPLETE", Incomplete = "INCOMPLETE", NoConclusion = "NO CONCLUSION";

    public static readonly string[] Verdicts =
    [
        "MISS", "miss-before-restore", "failed", "not-applied", "no-control", "full-read-blind", "nothing-sees", "weak",
        "by-ref-only", "caught", "alarm", "quiet",
    ];

    /// <summary>UnrestrictedEvents' document handlers.</summary>
    public static readonly IReadOnlySet<string> WriteRouteEvents = new HashSet<string>(StringComparer.Ordinal)
    {
        "FileSaveNotify", "FileSaveAsNotify", "FileSaveAsNotify2", "FileSavePostNotify", "DestroyNotify2", "ModifyNotify",
    };

    /// <summary>The above and everything ReadSessionNotices and PartUiObservation subscribe.</summary>
    public static readonly IReadOnlySet<string> WorkerEvents = new HashSet<string>(WriteRouteEvents, StringComparer.Ordinal)
    {
        "DimensionChangeNotify", "ActiveConfigChangePostNotify", "UndoPostNotify", "RedoPostNotify", "ChangeCustomPropertyNotify",
        "AddCustomPropertyNotify", "DeleteCustomPropertyNotify", "RenameItemNotify", "AddItemNotify", "DeleteItemNotify",
        "NewSelectionNotify", "UserSelectionPostNotify", "ComponentConfigurationChangeNotify",
    };

    public static readonly IReadOnlySet<string> ByReference = new[]
        {
            typeof(SolidWorks.Interop.sldworks.DPartDocEvents), typeof(SolidWorks.Interop.sldworks.DAssemblyDocEvents),
            typeof(SolidWorks.Interop.sldworks.DDrawingDocEvents),
        }.SelectMany(Observer.ByReference).ToHashSet(StringComparer.Ordinal);

    public static List<Row> ReadRows(string jsonl) => File.ReadAllLines(jsonl).Where(l => l.Length > 0)
        .Select(l => JsonSerializer.Deserialize<Row>(l, Line)!).ToList();

    private static readonly IReadOnlySet<string> Nothing = new HashSet<string>();

    /// <summary>The notices each document raised in the no-change control that matches a row, or null when there is none.</summary>
    private static Func<Row, Func<string, IReadOnlySet<string>>?> Controls(IReadOnlyList<Row> rows)
    {
        var controls = rows.Where(r => r.Control && r.Case.Contains(".ctl-nothing", StringComparison.Ordinal) && r.Evidence)
            .GroupBy(r => (r.Victim, r.Active, r.State, r.Mode))
            .ToDictionary(g => g.Key, g => g.SelectMany(r => r.Documents).GroupBy(d => d.Document)
                .ToDictionary(d => d.Key, d => (IReadOnlySet<string>)d.SelectMany(x => x.Counted).ToHashSet(StringComparer.Ordinal)));
        return row => controls.TryGetValue((row.Victim, row.Active, row.State, row.Mode), out var found)
            ? document => found.TryGetValue(document, out var events) ? events : Nothing
            : null;
    }

    private static string Verdict(Row r, Func<string, IReadOnlySet<string>>? control)
    {
        if (r.Misses.Length > 0) return "MISS";
        if (r.Documents.Any(d => d.FirstMiss)) return "miss-before-restore";
        if (!r.Evidence) return "failed";
        if (!r.Applied) return "not-applied";
        if (r.Control) return r.Documents.Any(d => d.FalseAlarm) ? "alarm" : "quiet";
        if (control is null) return "no-control";
        if (r.Own is null) return "failed";
        if (!r.Own.FullSees) return r.Own.Reread ? "full-read-blind" : "nothing-sees";
        if (r.Documents.Any(d => d.Weak(control(d.Document)))) return "weak";
        if (r.Documents.Any(d => d.ByReferenceOnly)) return "by-ref-only";
        return "caught";
    }

    /// <summary>Every row's verdict, by <see cref="Row.Key"/>.</summary>
    public static Dictionary<string, string> Classify(IReadOnlyList<Row> rows)
    {
        var controls = Controls(rows);
        return rows.ToDictionary(r => r.Key, r => Verdict(r, controls(r)));
    }

    /// <summary>Whether the rows answer the question the run set out to ask. A null plan is one that was lost.</summary>
    public static string Status(IReadOnlyList<Row> rows, IReadOnlyList<string>? planned)
    {
        if (planned is null)
            return NoConclusion;
        if (planned.Except(rows.Select(r => r.Key)).Any())
            return Incomplete;
        var verdicts = Classify(rows);
        return rows.Any(r => !r.Evidence) || verdicts.Values.Any(v => v is "failed" or "not-applied" or "no-control")
            ? NoConclusion
            : Complete;
    }

    public static string Markdown(IReadOnlyList<Row> rows, IReadOnlyList<string>? planned)
    {
        var text = new StringBuilder("# Change notices against the full read\n\n");
        var status = Status(rows, planned);
        var verdicts = Classify(rows);
        var controlsOf = Controls(rows);
        var missing = planned?.Except(rows.Select(r => r.Key)).ToList() ?? [];
        text.AppendLine($"**{status}**" + (status == Complete ? "" : ": do not read the absence of misses as a result."));
        text.AppendLine($"\nPlanned runs: {planned?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown (no plan.json)"}. " +
            $"Finished: {rows.Count}. Missing: {missing.Count}. Runs with a failure or an unreadable baseline: {rows.Count(r => !r.Evidence)}.\n");
        Table("Verdict|Runs", Verdicts.Select(v => $"{v}|{verdicts.Values.Count(x => x == v)}"));

        var misses = rows.SelectMany(r => r.Misses.Select(d => (r, d))).ToList();
        text.AppendLine($"\n## Misses: {misses.Count} (the full read sees a change; no notice, and stamp, save flag and configuration unchanged)\n");
        Table("Case|State|Mode|Document|Full read differs in|Caught by also reading selection/visible/feature count/path|Late notices|Failure",
            misses.Select(m => $"{m.r.Case}|{m.r.State}|{m.r.Mode}|{m.d.Document}|{m.d.Differences}|{(m.d.MissWithExtras ? "no" : "yes")}|{string.Join(", ", m.d.Late.Distinct())}|{Cut(m.r.Failure ?? "")}"));

        var first = rows.SelectMany(r => r.Documents.Where(d => d.FirstMiss && !d.Miss).Select(d => (r, d))).ToList();
        text.AppendLine($"\n## Missed by a check made before the mode was restored: {first.Count}\n");
        Table("Case|State|Mode|Document|Full read differs in|Notices", first.Select(m => $"{m.r.Case}|{m.r.State}|{m.r.Mode}|{m.d.Document}|{m.d.Differences}|{Phased(m.d)}"));

        text.AppendLine("\n## No evidence (failed, not applied, no control, unreadable baseline)\n");
        Table("Case|State|Mode|Verdict|Why", rows.Where(r => !r.Evidence || verdicts[r.Key] is "not-applied" or "no-control")
            .Select(r => $"{r.Case}|{r.State}|{r.Mode}|{verdicts[r.Key]}|{Cut(Why(r, verdicts[r.Key]))}")
            .Concat(missing.Select(k => k + "|missing|not run or not finished")));

        text.AppendLine("\n## Changes today's full read misses\n\nThe changed document itself is not reported, whatever other documents did.\n");
        Table("Case|State|Mode|Changed document|Stamp/flag/config catches it|Notices catch it|Other documents reported|Read back before → after",
            rows.Where(r => r.FullReadMissesOwnChange).Select(r =>
                $"{r.Case}|{r.State}|{r.Mode}|{r.Subject}|{Yes(r.Own!.Cheap || r.Own.Membership)}|{string.Join(", ", r.Own.Counted)}|{string.Join(", ", r.Documents.Where(d => d.Document != r.Subject && d.FullSees).Select(d => d.Document))}|{Cut(r.Before)} → {Cut(r.After)}"));

        text.AppendLine("\n## Weak: caught only by notices the matching no-change control raises too, or by selection or view notices\n");
        Table("Case|State|Mode|Document: notices", rows.Where(r => verdicts[r.Key] == "weak").Select(r =>
            $"{r.Case}|{r.State}|{r.Mode}|{string.Join("; ", r.Documents.Where(d => d.Weak(controlsOf(r)!(d.Document))).Select(d => d.Document + ": " + Phased(d)))}"));

        text.AppendLine("\n## Caught only by events the worker's sink refuses today (by-reference parameters)\n");
        Table("Case|State|Mode|Document: notices", rows.SelectMany(r => r.Documents.Where(d => d.ByReferenceOnly)
            .Select(d => $"{r.Case}|{r.State}|{r.Mode}|{d.Document}: {string.Join(", ", d.Counted)}")));

        text.AppendLine("\n## Dirty documents caught only by ModifyNotify (documented to fire on the first dirtying only)\n");
        Table("Case|State|Mode|Document", rows.SelectMany(r => r.Documents.Where(d => d.WasDirty && d.ModifyOnly)
            .Select(d => $"{r.Case}|{r.State}|{r.Mode}|{d.Document}")));

        text.AppendLine("\n## Active document changed\n");
        Table("Case|State|Mode|Before|After", rows.Where(r => r.ActiveBefore != r.ActiveAfter)
            .Select(r => $"{r.Case}|{r.State}|{r.Mode}|{r.ActiveBefore}|{r.ActiveAfter}"));

        var columns = rows.Select(r => r.State + "/" + r.Mode).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();
        text.AppendLine("\n## Matrix\n\n\"Own change\": how the full read saw the changed document itself. The last two columns count the runs " +
            "in which a changed document would have been missed with today's subscriptions plus the cheap check.\n");
        Table("Case|" + string.Join("|", columns) + "|Own change seen through|Notices on the changed document|Missed: write route today|Missed: widest worker set today",
            rows.GroupBy(r => r.Case).Select(group =>
            {
                var cells = columns.Select(c => group.FirstOrDefault(r => r.State + "/" + r.Mode == c) is { } r ? verdicts[r.Key] : "");
                var own = group.Where(r => !r.Control && r.Own is { NoEvidence: false }).Select(r => r.State + ": " + (r.Own!.FullSees ? r.Own.Differences : "nothing")).Distinct();
                var events = group.SelectMany(r => r.Own?.Counted ?? []).Distinct().Order(StringComparer.Ordinal);
                var write = group.Count(r => r.Documents.Any(d => d.FullSees && !d.CaughtByWriteRoute));
                var worker = group.Count(r => r.Documents.Any(d => d.FullSees && !d.CaughtByWorker));
                return $"{group.Key}|{string.Join("|", cells)}|{string.Join("; ", own)}|{string.Join(", ", events)}|{write}|{worker}";
            }));

        text.AppendLine("\n## False alarms (a document read again although its full read did not differ)\n");
        var controls = rows.Where(r => r.Control && r.Evidence).ToList();
        text.AppendLine($"No-change controls: {controls.Count} runs, {controls.Count(r => r.Documents.Any(d => d.FalseAlarm))} with an alarm, " +
            $"{controls.Sum(r => r.Documents.Count(d => d.FalseAlarm))} of {controls.Sum(r => r.Documents.Length)} document checks.\n");
        Table("Control|State|Mode|Document: notices", controls.Where(r => r.Documents.Any(d => d.FalseAlarm))
            .Select(r => $"{r.Case}|{r.State}|{r.Mode}|{string.Join("; ", r.Documents.Where(d => d.FalseAlarm).Select(d => d.Document + ": " + Phased(d)))}"));
        var all = rows.Where(r => r.Evidence).SelectMany(r => r.Documents).ToList();
        text.AppendLine($"\nOver all runs with evidence: {all.Count(d => d.FalseAlarm)} of {all.Count} document checks were false alarms; " +
            $"{all.Count(d => d.Reread)} would be read again ({(all.Count == 0 ? 0 : 100.0 * all.Count(d => d.Reread) / all.Count):F0}%).");

        var ownRead = rows.SelectMany(r => r.Documents.SelectMany(d => d.OwnRead)).GroupBy(e => e).OrderByDescending(g => g.Count()).ToList();
        text.AppendLine("\nNotices raised by the observer's own full read: " + (ownRead.Count > 0 ? string.Join(", ", ownRead.Select(g => $"{g.Key} ×{g.Count()}")) : "none") + ".");
        var late = rows.SelectMany(r => r.Documents.Where(d => d.Late.Length > 0).Select(d => $"{r.Case} {r.State}/{r.Mode} {d.Document}: {string.Join(", ", d.Late.Distinct())}")).ToList();
        text.AppendLine($"\n## Notices that arrived after the last check: {late.Count}\n");
        foreach (var line in late)
            text.AppendLine("- " + line);
        return text.ToString();

        void Table(string header, IEnumerable<string> lines)
        {
            text.AppendLine("| " + header + " |");
            text.AppendLine("|" + string.Concat(header.Split('|').Select(_ => "---|")));
            foreach (var line in lines)
                text.AppendLine("| " + line + " |");
        }
    }

    private static string Yes(bool value) => value ? "yes" : "no";

    private static string Phased(DocResult d) => string.Join(", ", d.Notices.Where(n => n.Phase != "before").Select(n => n.Event + " (" + n.Phase + ")").Distinct());

    private static string Why(Row r, string verdict) => r.Failure
        ?? (r.Documents.FirstOrDefault(d => d.NoEvidence) is { } d ? $"{d.Document} unreadable at the baseline: {d.BaselineError}" : null)
        ?? (verdict == "no-control" ? "no usable ctl-nothing run for this victim, state and mode" : "the read-back did not change");

    private static string Cut(string value) => (value.Length > 120 ? value[..120] + "…" : value).Replace("|", "/").Replace("\r", " ").Replace("\n", " ");

    /// <summary>The rows, the table and one JSON result beside them. Returns the status of the matrix.</summary>
    public static string Write(string folder, object meta, IReadOnlyList<Row> rows, IReadOnlyList<string>? planned, object? delivery, object? cost)
    {
        Directory.CreateDirectory(folder);
        // A run without a matrix (cost or delivery alone) plans nothing; its status is not about rows.
        var matrix = planned is null || planned.Count > 0 || rows.Count > 0;
        var status = matrix ? Status(rows, planned) : Complete;
        File.WriteAllText(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(
            new { status, meta, planned, verdicts = Classify(rows), delivery, cost, rows }, Options));
        var text = new StringBuilder(matrix ? Markdown(rows, planned) : "# Change notices: no matrix in this run\n");
        foreach (var (name, value) in new[] { ("Delivery", delivery), ("Cost", cost) })
        {
            if (value is not null)
                text.Append("\n## ").Append(name).Append("\n\n```json\n").Append(JsonSerializer.Serialize(value, Options)).Append("\n```\n");
        }
        File.WriteAllText(Path.Combine(folder, "result.md"), text.ToString());
        return status;
    }
}
