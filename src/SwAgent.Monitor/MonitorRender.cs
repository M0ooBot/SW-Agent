using System.Globalization;
using System.Text;
using SwAgent.Core.Ipc;

namespace SwAgent.Monitor;

internal sealed record MonitorScreen(string Text, int DetailMax = 0, int DetailPage = 1);

internal static class MonitorRender
{
    private const string Reset = "\u001b[0m";
    private const string Bright = "\u001b[1;36m";
    private const string Amber = "\u001b[1;33m";
    private const string Dim = "\u001b[2m";
    private const string Selected = "\u001b[7m";

    public static MonitorScreen Draw(MonitorFrame frame, int width, int height)
    {
        var lines = new List<string>();
        width = Math.Max(1, width - 1); // Leave the terminal's last column clear to avoid wrap.
        void Line(string text, string color = "") => lines.Add(color + Clip(text, width) + (color.Length == 0 ? "" : Reset));

        var detailMax = 0;
        var detailPage = 1;
        var heading = frame.HistoryBreak is not null && height < 9 ? "History break · CAD" : "SW-Agent · Activity";
        Line(heading + (frame.Paused ? " · paused" : ""), Bright);
        if (frame.Offline is { } offline)
            Line(frame.Status is null ? offline : "Offline · last known state", Amber);
        if (frame.HistoryBreak is { } history && height >= 9)
            Line("History break · " + Friendly(history), Amber);

        if (frame.Status is { } status)
        {
            // Place all urgent rows and both slot summaries before optional rows.
            foreach (var confirmation in status.PendingConfirmations)
                Line($"Confirm {confirmation.Slot} · {confirmation.Agent}", Amber);
            foreach (var slot in status.Slots)
            {
                var suffix = slot.Running is { } running ? " · " + running.Tool : "";
                Line($"{Friendly(slot.Slot)} · {Friendly(slot.State)}{suffix}", Bright);
            }

            foreach (var call in status.ExtensionCalls ?? [])
            {
                if (lines.Count >= height - 5)
                    break;
                Line($"{call.ExtensionId} · {call.Tool} · {Friendly(call.Stage)} · {call.Client}");
            }
            if (!frame.Detail)
            {
                var optionalLimit = Math.Max(lines.Count, height - 6);
                foreach (var slot in status.Slots)
                {
                    if (lines.Count < optionalLimit && slot.Running is { } running)
                        Line($"  {Friendly(running.Stage)} · {running.Service?.Extension ?? running.SessionLabel ?? running.Service?.Client ?? "unattributed"}");
                    if (lines.Count < optionalLimit && slot.CurrentWrite is { } change && change.Stage != "confirming")
                        Line($"  Write · {Friendly(change.Stage)} · {change.Agent}");
                }
                if (lines.Count < optionalLimit)
                    Line($"{status.Sessions.Count} sessions · {status.FlagCount} flags", Dim);
                // SPEC/11 §9 item 4: today's direct-COM advisories beside the waived changes and observed reads, then their rules by id.
                if (lines.Count < optionalLimit && status.Safety is { } counted)
                {
                    var safety = frame.Today is { } today && counted.Day != today ? MonitorSafety.Empty(today) : counted;
                    Line($"Today · direct COM {safety.DirectCom} · waived {safety.WaivedChanges} · observed reads {safety.ObservedReads}",
                        safety.DirectCom > 0 ? Amber : Dim);
                    if (lines.Count < optionalLimit && safety.Waived.Count > 0)
                        Line("  waived · " + RuleCounts(safety.Waived), Dim);
                    if (lines.Count < optionalLimit && safety.Observed.Count > 0)
                        Line("  observed · " + RuleCounts(safety.Observed), Dim);
                }
                if (lines.Count < optionalLimit && frame.Flags.FirstOrDefault(flag => flag.CallId is null) is { } flag)
                    Line($"Flag · {Friendly(flag.Code)} · {flag.Message ?? flag.Slot ?? "unattributed"}", Amber);
                foreach (var session in status.Sessions.Take(Math.Min(4, Math.Max(0, optionalLimit - lines.Count))))
                    Line("  " + SessionLabel(session.Label, session.SessionId, width - 2) +
                        (session.DisconnectedAt is not null ? " · reconnecting" : ""), Dim);
            }
        }

        if (frame.Detail && frame.Calls.ElementAtOrDefault(frame.Selection) is { } selected)
        {
            Line($"{selected.Tool} · {Friendly(selected.Outcome)} · {Duration(selected.TotalMs)}", Bright);
            var detail = new List<(string Value, string Style)>();
            Details(selected, (value, style) =>
            {
                foreach (var segment in Wrap(value, width))
                    detail.Add((segment, style));
            });
            detailPage = Math.Max(1, height - lines.Count - 1);
            detailMax = Math.Max(0, detail.Count - detailPage);
            var offset = Math.Clamp(frame.DetailOffset, 0, detailMax);
            foreach (var (value, style) in detail.Skip(offset).Take(detailPage))
                Line(value, style);
        }
        else
        {
            Line("Recent calls", Bright);
            if (frame.Calls.Length == 0)
                Line("No calls in this history.", Dim);
            var max = Math.Max(1, height - lines.Count - 1);
            var rowSize = width < 74 ? 3 : 1;
            var rows = Math.Max(1, max / rowSize);
            var start = Math.Max(0, frame.Selection - rows + 1);
            for (var index = start; index < Math.Min(frame.Calls.Length, start + rows); index++)
            {
                var call = frame.Calls[index];
                var color = index == frame.Selection ? Selected : "";
                var flags = call.Flags is { Count: > 0 } ? string.Join(", ", call.Flags.Select(Friendly)) : null;
                if (width < 74)
                {
                    Line($"{(index == frame.Selection ? "›" : " ")} {call.Tool} · {Duration(call.TotalMs)}", color);
                    var outcome = Friendly(call.Outcome);
                    Line($"  {outcome} · {SessionLabel(call.SessionLabel, call.Session, width - outcome.Length - 5)}");
                    if (flags is not null)
                        Line("  " + flags, Amber);
                }
                else
                {
                    var columns = Math.Min(24, width / 4);
                    var session = Pad(SessionLabel(call.SessionLabel, call.Session, columns), columns);
                    var tool = Pad(call.Tool, Math.Min(30, width / 3));
                    Line($"{(index == frame.Selection ? "›" : " ")} {session}  {tool}  {Friendly(call.Outcome)} · {Duration(call.TotalMs)}" +
                        (flags is null ? "" : $" · {flags}"), color);
                }
            }
        }

        if (lines.Count >= height)
            lines.RemoveRange(Math.Max(0, height - 1), lines.Count - Math.Max(0, height - 1));
        Line(frame.Detail ? "PgUp/PgDn · Esc back · Q"
            : width < 45 ? "↑↓ · Enter · Space · Q" : "↑↓ move · Enter detail · Space pause · Q quit", Dim);
        return new MonitorScreen(string.Join("\u001b[K\r\n", lines) + "\u001b[K", detailMax, detailPage);
    }

    private static string RuleCounts(IEnumerable<MonitorRuleCount> rules) =>
        string.Join(", ", rules.Select(rule => string.Create(CultureInfo.InvariantCulture, $"{rule.RuleId} {rule.Count}")));

    private static void Details(MonitorCall call, Action<string, string> line)
    {
        line($"Session · {call.SessionLabel ?? call.Session ?? "unattributed"}", "");
        if (call.Session is { } sessionId)
            line("Session ID · " + SessionSuffix(call.SessionLabel, sessionId), "");
        if (call.JobId is not null)
        {
            line($"Job · {call.JobTool ?? call.Tool} · {call.Slot ?? "unknown slot"}", "");
            line($"  {call.JobId}", "");
        }
        if (call.WorkerJobId is { } workerId && workerId != call.JobId)
            line($"Worker job · {workerId}", "");
        if (call.WorkerTool is { } workerTool && workerTool != call.Tool)
            line($"Worker stage · {workerTool}", "");
        if (call.ChangeId is { } change)
            line($"Change · {change}", "");
        if (call.JobSessionId is { } submitting && submitting != call.Session)
            line($"Submitting session · {submitting}", "");
        if (call.Service is { } service)
        {
            if (service.Extension is { } extension)
                line($"Extension · {extension}", "");
            line($"Service · {service.Client}", "");
            line($"Study · {service.StudyId ?? "unknown"}", "");
            line($"Initiating session · {service.InitiatingSessionId ?? "unknown"}", "");
        }
        line($"Queue wait · {Duration(call.QueueWaitMs)}", "");
        line($"Compile · {Duration(call.CompileMs)}", "");
        line($"SolidWorks · {Duration(call.SolidWorksMs)}", "");
        line($"Serialise · {Duration(call.SerialiseMs)}", "");
        line($"Total worker · {Duration(call.WorkerMs)}", "");
        var size = call.IsWorkerObservation ? "—" : Format(call.ResultCharacters);
        line($"Delivered · {size} chars", "");
        line($"Estimated · {Format(call.EstimatedTokens)} tokens", "");
        if (call.SlowMember is { } slow)
            line($"Slow member · {slow} · {Duration(call.SlowMemberMs)}", Amber);
        if (call.Turn is { } turn)
            line($"Turn {turn} · {Duration(call.TurnElapsedMs)} · estimated idle/model {Duration(call.EstimatedIdleMs)}", "");
        if (call.Flags is { Count: > 0 })
            line("Flags · " + string.Join(", ", call.Flags.Select(Friendly)), Amber);
    }

    private static string Friendly(string text) => text.Replace('_', ' ').Replace('-', ' ');

    private static string Duration(long? milliseconds) => milliseconds is { } ms
        ? ms >= 1000 ? (ms / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " s" : ms.ToString(CultureInfo.InvariantCulture) + " ms"
        : "—";

    private static string Format(int? number) => number?.ToString("N0", CultureInfo.InvariantCulture) ?? "—";

    private static string SessionLabel(string? label, string? id, int columns)
    {
        if (label is null && id is null)
            return Clip("unattributed", Math.Max(0, columns));
        label ??= id!;
        if (label.EnumerateRunes().Sum(CellWidth) <= columns)
            return label;
        var suffix = SessionSuffix(label, id);
        if (columns < suffix.Length)
        {
            var digest = suffix.LastIndexOf('/');
            if (digest >= 0)
                suffix = suffix[(digest + 1)..];
        }
        if (columns <= suffix.Length + 2)
            return Clip(suffix, Math.Max(0, columns));
        return Clip(label, columns - suffix.Length - 2).TrimEnd() + " ·" + suffix;
    }

    private static string SessionSuffix(string? label, string? id)
    {
        var split = label?.LastIndexOf(" · ", StringComparison.Ordinal) ?? -1;
        if (split >= 0)
            return label![(split + 3)..];
        return id is { Length: > 8 } ? id[..8] : id ?? "unknown";
    }

    private static string Pad(string text, int columns)
    {
        var clipped = Clip(text, columns);
        return clipped + new string(' ', Math.Max(0, columns - clipped.EnumerateRunes().Sum(CellWidth)));
    }

    private static IEnumerable<string> Wrap(string text, int width)
    {
        var result = new StringBuilder();
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsControl(rune))
                continue;
            var cells = CellWidth(rune);
            if (used > 0 && used + cells > width)
            {
                yield return result.ToString();
                result.Clear();
                used = 0;
            }
            result.Append(rune);
            used += cells;
        }
        if (result.Length > 0)
            yield return result.ToString();
    }

    private static string Clip(string text, int limit)
    {
        var result = new StringBuilder();
        var remaining = limit;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsControl(rune))
                continue;
            var cells = CellWidth(rune);
            if (remaining < cells)
                break;
            result.Append(rune);
            remaining -= cells;
        }
        return result.ToString();
    }

    private static int CellWidth(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark
        ? 0 : rune.Value is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3
            or >= 0xF900 and <= 0xFAFF or >= 0xFF01 and <= 0xFF60 or >= 0x1F300 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFD ? 2 : 1;
}
