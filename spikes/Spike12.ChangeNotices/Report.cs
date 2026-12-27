using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
    /// <summary>The save flag, the stamp and the configuration, each by itself, at the last check against the baseline.</summary>
    public bool FlagSet { get; init; }

    /// <summary>Whether the deeper read of a protected part (content and settings) was made, what it saw, and what it raised itself.
    /// Only a no-change control's verdict uses it.</summary>
    public bool PartReadRan { get; init; }
    public string? PartReadDifference { get; init; }
    public string? PartReadError { get; init; }
    public IReadOnlyList<string>? PartReadOwnNotices { get; init; }

    public bool StampMoved { get; init; }

    public bool ConfigurationMoved { get; init; }

    /// <summary>
    /// How the narrower rule (SPEC/12: a document clean at the start is proven untouched by no notice and unchanged cheap checks;
    /// every other one is read in full) would learn of this change: <c>flag</c> the save flag alone says so, <c>cheap</c> another
    /// cheap check, <c>notice</c> only a notice, <c>MISSED</c> nothing. <c>dirty</c> is read in full anyway.
    /// </summary>
    public string Narrow => NoEvidence ? "no evidence" : !FullSees ? "not seen" : WasDirty ? "dirty" : FlagSet ? "flag"
        : StampMoved || ConfigurationMoved || Membership || Visible || Selection || Renamed ? "cheap"
        : Counted.Length > 0 ? "notice" : "MISSED";

    /// <summary>The baseline could not be read, so nothing can be said about this document, whatever the second read did.</summary>
    public bool NoEvidence => BaselineError is not null;

    public bool Unreadable => BaselineError is null && AfterError is not null;

    /// <summary>The product's full read would report this document as changed.</summary>
    public bool FullSees => !NoEvidence && (Content || State || Cheap || Visible || Selection || Membership || Renamed || Unreadable);

    /// <summary>What a no-change control must not show about this document, or null.</summary>
    public string? ControlDifference
    {
        get
        {
            var found = new[]
            {
                BaselineError is null ? null : "unreadable at the baseline: " + BaselineError,
                FullSees ? "the full read differs in " + Differences : null,
                PartReadDifference is null ? null : "the part read differs: " + PartReadDifference,
                PartReadError is null ? null : "the part read failed: " + PartReadError,
            }.Where(s => s is not null).ToList();
            return found.Count == 0 ? null : string.Join("; ", found);
        }
    }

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

    // Notices a selection or a view switch raises by itself: a change made without selecting might raise none of them.
    private static readonly string[] Selecting = ["NewSelectionNotify", "ClearSelectionsNotify", "UserSelectionPostNotify"];
    private static readonly string[] Incidental = [.. Selecting, "UserSelectionPreNotify", "DynamicHighlightNotify", "ActiveViewChangeNotify"];

    private bool PureSelection => Selection && !(Content || State || Cheap || Visible || Membership || Renamed || Unreadable || FeatureCount);

    /// <summary>
    /// The notices that say something about this change: without those the matching no-change control raises too, those of a
    /// selection or view switch (kept where the selection is all that changed) and events the interface does not name.
    /// </summary>
    public string[] Telling(IReadOnlySet<string> control) => Counted.Where(e => !e.StartsWith("dispid ", StringComparison.Ordinal) &&
        (PureSelection && Selecting.Contains(e) || !control.Contains(e) && !Incidental.Contains(e))).ToArray();

    /// <summary>
    /// What is wrong with a catch that rests on notices alone: <c>weak</c> (no telling notice), <c>by-ref-only</c> (only events
    /// the worker's sink refuses today), <c>modify-only</c> (a document said to be dirty heard from ModifyNotify alone, which is
    /// documented to fire on the first dirtying). Null for a proper catch, and where notices are not what catches it.
    /// </summary>
    public string? Judge(IReadOnlySet<string> control)
    {
        if (!FullSees || Cheap || Membership || Counted.Length == 0)
            return null;
        var telling = Telling(control);
        return telling.Length == 0 ? "weak"
            : telling.All(Report.ByReference.Contains) ? "by-ref-only"
            : WasDirty && telling.All(e => e == "ModifyNotify") ? "modify-only"
            : null;
    }

    /// <summary>Whether the events the worker's unrestricted write route subscribes today, plus the cheap check, would catch it.</summary>
    public bool CaughtByWriteRoute(IReadOnlySet<string> control) => Cheap || Membership || Telling(control).Any(Report.WriteRouteEvents.Contains);

    /// <summary>The same with the widest set any part of the worker subscribes today.</summary>
    public bool CaughtByWorker(IReadOnlySet<string> control) => Cheap || Membership || Telling(control).Any(Report.WorkerEvents.Contains);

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
    /// <summary>Above 0 for a miss run again by itself.</summary>
    public int Attempt { get; init; }

    public string Key => Case + "|" + State + "|" + Mode + (Attempt > 0 ? "|again" : "");

    /// <summary>Said to be of a dirty document, and the changed one was not dirty at the baseline.</summary>
    public bool NotDirty => !Control && State == "dirty" && Own is { WasDirty: false } && !Spike12.Case.EndsSaved(Case);

    public bool Applied => Control || Before != After;

    /// <summary>A control changes nothing, so any document that reads differently, and any part read that differs or could not
    /// be made, is a fault of the run.</summary>
    public bool ControlDiffers => Control && Documents.Any(d => d.ControlDifference is not null);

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

    public const string Complete = "COMPLETE", Incomplete = "INCOMPLETE", NoConclusion = "NO CONCLUSION",
        WeakOnly = "WEAK ONLY", SubsetComplete = "SUBSET COMPLETE";

    /// <summary>Every run of the whole matrix; a run of less says it is a subset.</summary>
    public static readonly IReadOnlyList<string> FullPlan =
        (from test in Case.All from state in new[] { "clean", "dirty" } from mode in new[] { "plain", "self-cip", "cip", "gfx", "self" }
         select test.Id + "|" + state + "|" + mode).ToArray();

    public static readonly string[] Verdicts =
    [
        "MISS", "miss-before-restore", "failed", "not-applied", "not-dirty", "no-control", "weak", "by-ref-only", "modify-only",
        "full-read-blind", "nothing-sees", "caught", "alarm", "quiet", "control-differs",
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
        if (r.ControlDiffers) return "control-differs";
        if (r.Misses.Length > 0) return "MISS";
        if (r.Documents.Any(d => d.FirstMiss)) return "miss-before-restore";
        if (!r.Evidence) return "failed";
        if (!r.Applied) return "not-applied";
        if (r.Control) return r.Documents.Any(d => d.FalseAlarm) ? "alarm" : "quiet";
        if (r.NotDirty) return "not-dirty";
        if (control is null) return "no-control";
        if (r.Own is null) return "failed";
        // Every document is judged, whether or not the full read sees the changed one.
        var judged = r.Documents.Select(d => d.Judge(control(d.Document))).ToList();
        foreach (var worst in new[] { "weak", "by-ref-only", "modify-only" })
        {
            if (judged.Contains(worst))
                return worst;
        }
        if (!r.Own.FullSees) return r.Own.Reread ? "full-read-blind" : "nothing-sees";
        return "caught";
    }

    /// <summary>Every row's verdict, by <see cref="Row.Key"/>.</summary>
    public static Dictionary<string, string> Classify(IReadOnlyList<Row> rows)
    {
        var controls = Controls(rows);
        return rows.ToDictionary(r => r.Key, r => Verdict(r, controls(r)));
    }

    /// <summary>Whether the rows answer the question the run set out to ask. A null plan is one that was lost.</summary>
    public static string Status(IReadOnlyList<Row> rows, IReadOnlyList<string>? planned, IReadOnlyList<string>? everything = null)
    {
        if (planned is null)
            return NoConclusion;
        if (planned.Except(rows.Select(r => r.Key)).Any())
            return Incomplete;
        var verdicts = Classify(rows);
        if (rows.Any(r => !r.Evidence) || verdicts.Values.Any(v => v is "failed" or "not-applied" or "not-dirty" or "no-control" or "control-differs"))
            return NoConclusion;
        var changes = rows.Where(r => !r.Control).ToList();
        if (changes.Count > 0 && changes.All(r => verdicts[r.Key] == "weak"))
            return WeakOnly;
        return (everything ?? FullPlan).Except(planned).Any() ? SubsetComplete : Complete;
    }

    /// <summary>A status with nothing wrong in it.</summary>
    public static bool Sound(string status) => status is Complete or SubsetComplete;

    /// <summary>The pilot passes when the full read reports "content" on every changed document.</summary>
    public static string[] PilotFailures(IReadOnlyList<Row> rows) => rows.Where(r => !r.Control && (r.Own is not { Content: true } || !r.Evidence))
        .Select(r => r.Case + ": " + (r.Failure ?? (r.Own is null ? "the changed document was not read" : "differs in [" + r.Own.Differences + "]")))
        .ToArray();

    /// <summary>
    /// The answer of a <c>decide</c> run. Only a content miss that the rerun repeats is a "no"; what the cheap check or the sink
    /// could be extended for is listed apart.
    /// </summary>
    public static (string Answer, string[] Repeated, string[] NotRepeated, string[] Extendable) Decision(IReadOnlyList<Row> rows,
        IReadOnlyList<string>? planned)
    {
        static IEnumerable<string> ContentMisses(Row r) => r.Misses.Where(d => d.Content || d.Unreadable).Select(d => r.Case + " " + r.Mode + ": " + d.Document);
        var first = rows.Where(r => r.Attempt == 0).SelectMany(ContentMisses).Distinct().ToList();
        var again = rows.Where(r => r.Attempt > 0).SelectMany(ContentMisses).ToHashSet();
        var verdicts = Classify(rows);
        var extendable = rows.Where(r => r.Attempt == 0).SelectMany(r =>
            r.Misses.Where(d => !(d.Content || d.Unreadable)).Select(d => $"{r.Case} {r.Mode}: {d.Document} missed, differs in {d.Differences} only")
                .Concat(verdicts[r.Key] is "by-ref-only" or "miss-before-restore" ? [$"{r.Case} {r.Mode}: {verdicts[r.Key]}"] : [])).ToArray();
        var repeated = first.Where(again.Contains).ToArray();
        var answer = repeated.Length > 0 ? "NO: a content miss repeated"
            : !Sound(Status(rows, planned)) ? "NO ANSWER: the run is not sound"
            : "no repeated content miss";
        return (answer, repeated, first.Where(m => !again.Contains(m)).ToArray(), extendable);
    }

    /// <summary>A run of a case in which a clean document's change reached the narrower rule by nothing.</summary>
    public static bool NarrowMiss(Row r) => !r.Control && r.Documents.Any(d => d.Narrow == "MISSED");

    /// <summary>The narrower rule's answer: only a miss the run of the case by itself repeats is a "no".</summary>
    public static (string Answer, string[] Repeated, string[] NotRepeated) NarrowDecision(IReadOnlyList<Row> rows, IReadOnlyList<string>? planned)
    {
        static IEnumerable<string> Missed(Row r) => r.Control ? [] : r.Documents.Where(d => d.Narrow == "MISSED")
            .Select(d => $"{r.Case} {r.State}/{r.Mode}: {d.Document} ({d.Differences})");
        var first = rows.Where(r => r.Attempt == 0).SelectMany(Missed).Distinct().ToList();
        var again = rows.Where(r => r.Attempt > 0).SelectMany(Missed).ToHashSet();
        var repeated = first.Where(again.Contains).ToArray();
        var answer = repeated.Length > 0 ? "NO: a miss repeated"
            : !Sound(Status(rows, planned)) ? "no repeated miss so far, but the run is not sound"
            : "no repeated miss";
        return (answer, repeated, first.Where(m => !again.Contains(m)).ToArray());
    }

    private static string NarrowSection(IReadOnlyList<Row> rows, IReadOnlyList<string>? planned)
    {
        var text = new StringBuilder();
        var changes = rows.Where(r => !r.Control && r.State == "clean" && r.Attempt == 0).ToList();
        if (changes.Count == 0)
            return "";
        var (answer, repeated, notRepeated) = NarrowDecision(rows, planned);
        var documents = changes.SelectMany(r => r.Documents).ToList();
        string Count(string how) => $"{how} {documents.Count(d => d.Narrow == how)}";
        text.AppendLine($"\n## Narrower rule, clean documents: {answer}\n");
        text.AppendLine("A clean document is proven untouched by no notice and unchanged cheap checks; a dirty one is read in full. " +
            $"Changed clean documents, by what tells: {Count("flag")}, {Count("cheap")}, {Count("notice")}, {Count("MISSED")}; " +
            $"changed documents already dirty (read in full): {documents.Count(d => d.Narrow == "dirty")}.\n");
        foreach (var line in repeated.Select(m => "- repeated: " + m).Concat(notRepeated.Select(m => "- not repeated: " + m)))
            text.AppendLine(line);
        text.AppendLine("\n| Case|Mode|Changed document|Clean at start|Save flag set|What tells|Full read differs in|Notices|Other changed documents |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var r in changes)
        {
            var own = r.Own;
            var others = string.Join("; ", r.Documents.Where(d => d.Document != r.Subject && d.FullSees).Select(d => d.Document + ": " + d.Narrow));
            text.AppendLine($"| {r.Case}|{r.Mode}|{r.Subject}|{(own is null ? "?" : Yes(!own.WasDirty))}|{(own is null ? "?" : Yes(own.FlagSet))}|" +
                $"{(!r.Evidence ? "no evidence" : !r.Applied ? "not applied" : own?.Narrow ?? "?")}|{own?.Differences}|{string.Join(", ", own?.Counted ?? [])}|{others} |");
        }
        text.AppendLine("\n### Changes that leave the save flag false on a clean document\n");
        text.AppendLine("| Case|Mode|Full read differs in|What tells |\n|---|---|---|---|");
        foreach (var r in changes.Where(r => r.Evidence && r.Applied && r.Own is { WasDirty: false, FlagSet: false }))
            text.AppendLine($"| {r.Case}|{r.Mode}|{(r.Own!.FullSees ? r.Own.Differences : "nothing")}|{r.Own.Narrow} |");
        return text.ToString();
    }

    public static string Markdown(IReadOnlyList<Row> rows, IReadOnlyList<string>? planned, string? preset = null)
    {
        var text = new StringBuilder("# Change notices against the full read\n\n");
        var status = Status(rows, planned);
        IReadOnlySet<string> Control(Row r, string document) => Controls(rows)(r)?.Invoke(document) ?? Nothing;
        var verdicts = Classify(rows);
        var missing = planned?.Except(rows.Select(r => r.Key)).ToList() ?? [];
        text.AppendLine($"**{status}**" + (status == Complete ? ""
            : status == SubsetComplete ? ": every planned run is evidence, but this is part of the matrix and says nothing about the rest."
            : ": do not read the absence of misses as a result."));
        if (preset == "pilot")
        {
            var failures = PilotFailures(rows);
            text.AppendLine($"\n**PILOT {(failures.Length == 0 && Sound(status) ? "PASSED" : "FAILED: stop here")}**");
            foreach (var failure in failures)
                text.AppendLine("- " + failure);
        }
        if (preset == "decide")
        {
            var (answer, repeated, notRepeated, extendable) = Decision(rows, planned);
            text.AppendLine($"\n**DECIDE: {answer}**");
            foreach (var (heading, lines) in new[]
            {
                ("Repeated content misses", repeated), ("Content misses the rerun did not repeat", notRepeated),
                ("Apart: the cheap check or the sink could be extended (visibility, selection or path only; by-ref-only; miss-before-restore)", extendable),
            })
            {
                text.AppendLine($"\n{heading}: {lines.Length}");
                foreach (var line in lines)
                    text.AppendLine("- " + line);
            }
        }
        text.AppendLine($"\nPlanned runs: {planned?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown (no plan.json)"}. " +
            $"Finished: {rows.Count}. Missing: {missing.Count}. Runs with a failure or an unreadable baseline: {rows.Count(r => !r.Evidence)}.\n");
        Table("Verdict|Runs", Verdicts.Select(v => $"{v}|{verdicts.Values.Count(x => x == v)}"));

        text.Append(NarrowSection(rows, planned));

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

        foreach (var (verdict, heading) in new[]
        {
            ("weak", "Weak: no notice left once those of the control, of selection and view switches and unnamed events are removed"),
            ("by-ref-only", "Caught only by events the worker's sink refuses today (by-reference parameters)"),
            ("modify-only", "Dirty documents caught only by ModifyNotify (documented to fire on the first dirtying only)"),
        })
        {
            text.AppendLine("\n## " + heading + "\n");
            Table("Case|State|Mode|Document: all its notices", rows.Where(r => !r.Control).SelectMany(r => r.Documents
                .Where(d => d.Judge(Control(r, d.Document)) == verdict).Select(d => $"{r.Case}|{r.State}|{r.Mode}|{d.Document}: {Phased(d)}")));
        }

        text.AppendLine("\n## Dirty runs whose changed document was not dirty\n");
        Table("Case|State|Mode|Document", rows.Where(r => r.NotDirty).Select(r => $"{r.Case}|{r.State}|{r.Mode}|{r.Subject}"));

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
                var write = group.Count(r => r.Documents.Any(d => d.FullSees && !d.CaughtByWriteRoute(Control(r, d.Document))));
                var worker = group.Count(r => r.Documents.Any(d => d.FullSees && !d.CaughtByWorker(Control(r, d.Document))));
                return $"{group.Key}|{string.Join("|", cells)}|{string.Join("; ", own)}|{string.Join(", ", events)}|{write}|{worker}";
            }));

        var differing = rows.Where(r => r.ControlDiffers).ToList();
        text.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"\n## No-change controls that differ: {differing.Count}\n");
        foreach (var r in differing)
            foreach (var d in r.Documents.Where(d => d.ControlDifference is not null))
                text.AppendLine("- " + Cut($"{r.Case} {r.State}/{r.Mode} {d.Document}: {d.ControlDifference}"));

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
    public static string Write(string folder, object meta, IReadOnlyList<Row> rows, IReadOnlyList<string>? planned, JsonObject? delivery,
        object? cost, string? preset = null)
    {
        Directory.CreateDirectory(folder);
        // A run without a matrix (cost or delivery alone) plans nothing; its status is not about rows.
        var matrix = planned is null || planned.Count > 0 || rows.Count > 0;
        var status = matrix ? Status(rows, planned) : SubsetComplete;
        File.WriteAllText(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(
            new { status, preset, meta, planned, verdicts = Classify(rows), delivery, cost, rows }, Options));
        var text = new StringBuilder();
        if (delivery is not null)
            text.Append(Delivery.Table(delivery)).Append('\n');
        text.Append(matrix ? Markdown(rows, planned, preset) : "# Change notices: no matrix in this run\n");
        foreach (var (name, value) in new[] { ("Delivery measurements", (object?)delivery), ("Cost", cost) })
        {
            if (value is not null)
                text.Append("\n## ").Append(name).Append("\n\n```json\n").Append(JsonSerializer.Serialize(value, Options)).Append("\n```\n");
        }
        File.WriteAllText(Path.Combine(folder, "result.md"), text.ToString());
        return status;
    }
}
