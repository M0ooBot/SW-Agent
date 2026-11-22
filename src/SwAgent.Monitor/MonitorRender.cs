using System.Globalization;
using System.Text;
using SwAgent.Core.Ipc;

namespace SwAgent.Monitor;

internal static class MonitorRender
{
    private const string Reset = "\u001b[0m";
    private const string Bright = "\u001b[1;36m";
    private const string Amber = "\u001b[1;33m";
    private const string Dim = "\u001b[2m";
    private const string Selected = "\u001b[7m";

    public static string Draw(MonitorFrame frame, int width, int height)
    {
        var lines = new List<string>();
        width = Math.Max(1, width - 1); // Leave the terminal's last column clear to avoid wrap.
        void Line(string text, string color = "") => lines.Add(color + Clip(text, width) + (color.Length == 0 ? "" : Reset));

        Line("SW-Agent · Activity" + (frame.Paused ? " · paused" : ""), Bright);
        if (frame.Offline is { } offline)
            Line(offline, Amber);
        if (frame.HistoryBreak is { } history)
            Line("History break · " + Friendly(history), Amber);

        if (frame.Status is { } status)
        {
            foreach (var confirmation in status.PendingConfirmations)
            {
                Line($"Confirm {confirmation.Slot} · {confirmation.Agent}", Amber);
                Line($"  {Friendly(confirmation.Stage)} · {confirmation.ChangeId}", Amber);
            }

            foreach (var slot in status.Slots)
            {
                Line($"{Friendly(slot.Slot)} · {Friendly(slot.State)}", Bright);
                if (slot.Running is { } running)
                    Line($"  {running.Tool} · {Friendly(running.Stage)} · {running.SessionLabel ?? running.Service?.Client ?? "unattributed"}");
                if (slot.CurrentWrite is { } change)
                    Line($"  Write · {Friendly(change.Stage)} · {change.Agent}");
            }
            if (!frame.Detail && status.Sessions.Count > 0)
            {
                Line($"{status.Sessions.Count} sessions · {status.FlagCount} flags", Dim);
                foreach (var session in status.Sessions.Take(height > 23 ? 4 : 2))
                    Line($"  {session.Label}" + (session.DisconnectedAt is not null ? " · reconnecting" : ""), Dim);
                var shown = height > 23 ? 4 : 2;
                if (status.Sessions.Count > shown)
                    Line($"  +{status.Sessions.Count - shown} more", Dim);
            }
            if (frame.Flags.FirstOrDefault(flag => flag.CallId is null) is { } flag)
                Line($"Flag · {Friendly(flag.Code)} · {flag.Message ?? flag.Slot ?? "unattributed"}", Amber);
        }

        // Reserve at least four lines for call navigation even in the standard short side pane.
        if (lines.Count > Math.Max(2, height - 5))
            lines.RemoveRange(Math.Max(2, height - 5), lines.Count - Math.Max(2, height - 5));

        if (frame.Detail && frame.Calls.ElementAtOrDefault(frame.Selection) is { } selected)
            Details(selected, Line);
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
                    Line($"  {Friendly(call.Outcome)} · {call.SessionLabel ?? call.Session ?? "unattributed"}");
                    if (flags is not null)
                        Line("  " + flags, Amber);
                }
                else
                {
                    var session = Pad(call.SessionLabel ?? call.Session ?? "unattributed", Math.Min(24, width / 4));
                    var tool = Pad(call.Tool, Math.Min(30, width / 3));
                    Line($"{(index == frame.Selection ? "›" : " ")} {session}  {tool}  {Friendly(call.Outcome)} · {Duration(call.TotalMs)}" +
                        (flags is null ? "" : $" · {flags}"), color);
                }
            }
        }

        if (lines.Count >= height)
            lines.RemoveRange(Math.Max(0, height - 1), lines.Count - Math.Max(0, height - 1));
        Line(frame.Detail ? "↑↓ call · Esc back · Q quit"
            : width < 45 ? "↑↓ · Enter · Space · Q" : "↑↓ move · Enter detail · Space pause · Q quit", Dim);
        return string.Join("\u001b[K\r\n", lines) + "\u001b[K";
    }

    private static void Details(MonitorCall call, Action<string, string> line)
    {
        line($"{call.Tool} · {Friendly(call.Outcome)} · {Duration(call.TotalMs)}", Bright);
        line($"Session · {call.SessionLabel ?? call.Session ?? "unattributed"}", "");
        if (call.JobId is not null)
            line($"Job · {call.JobTool ?? call.Tool} · {call.Slot ?? "unknown slot"} · {call.JobId}", "");
        if (call.Service is { } service)
        {
            line($"Service · {service.Client} · study {service.StudyId ?? "unknown"}", "");
            line($"Initiating session · {service.InitiatingSessionId ?? "unknown"}", "");
        }
        line($"Queue {Duration(call.QueueWaitMs)} · Compile {Duration(call.CompileMs)}", "");
        line($"SolidWorks {Duration(call.SolidWorksMs)} · Serialise {Duration(call.SerialiseMs)}", "");
        line($"Worker {Duration(call.WorkerMs)} · {call.ResultCharacters:N0} chars · ~{Format(call.EstimatedTokens)} tokens", "");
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

    private static string Pad(string text, int columns)
    {
        var clipped = Clip(text, columns);
        return clipped + new string(' ', Math.Max(0, columns - clipped.EnumerateRunes().Sum(CellWidth)));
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
