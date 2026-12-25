using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>What one change did, as the process that made it reports it.</summary>
public sealed record Changed(string Before, string After, long Start, long End, string? Error);

/// <summary>Runs the cases: fresh documents, subscribe, baseline read, change from the child, check, settle, full read.</summary>
internal sealed class Matrix(Probe p, Fixtures12 fixtures, ChildProcess child, string rowsPath)
{
    private static readonly TimeSpan CallLimit = TimeSpan.FromMinutes(3);
    public List<Row> Rows { get; } = [];

    public async Task Run(Case test, string state, string mode, int settleMs, Func<Task<Changed>>? byHand = null)
    {
        Observer? observer = null;
        try
        {
            await p.Run("case.open", app =>
            {
                Probe.CloseAllOwn(app, p.Log);
                fixtures.Reset();
                fixtures.Open(app);
                if (test.Active)
                    fixtures.Activate(app, test.Victim);
            });
            // What a case needs done first (suppress before an unsuppress, and so on), before the subscription and the baseline.
            if (byHand is null)
                await Request("setup", new { test = test.Id });
            await p.Run("case.state", app =>
            {
                foreach (var model in Observer.Documents(app))
                {
                    if (state == "dirty")
                        model.SetSaveFlag();
                    else if (test.Op is not ("undo" or "reload" or "close-reopen" or "save") && model.GetSaveFlag() && model.GetPathName().Length > 0)
                    {
                        int errors = 0, warnings = 0;
                        model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
                    }
                }
            });
            long ownStart = 0, ownEnd = 0;
            await p.Run("case.subscribe", app =>
            {
                observer = new Observer();
                observer.Watch(app);
            });
            // Whatever the opening still has to say arrives before the change, not as a notice of it.
            await Task.Delay(500, p.Cancel);
            var (before, cheapBefore, activeBefore) = await p.Run("case.baseline", app =>
            {
                ownStart = Stopwatch.GetTimestamp();
                var rows = Observer.Full(app);
                ownEnd = Stopwatch.GetTimestamp();
                return (rows, Observer.Cheap(app), Observer.Active(app));
            });

            var changed = byHand is not null ? await byHand()
                : mode == "self" ? await p.Run("case.self", app => Self(app, test))
                : (await Request("change", new { test = test.Id, mode }))["result"].Deserialize<Changed>(Report.Line)!;

            // The check: the first calls after the change returned. Whatever has arrived when they are done is what a rule would see.
            var (cheap, activeAfter) = await p.Run("case.check", app => (Observer.Cheap(app), Observer.Active(app)));
            var checkedAt = Stopwatch.GetTimestamp();
            await Task.Delay(settleMs, p.Cancel);
            var fullAt = Stopwatch.GetTimestamp();
            var after = await p.Run("case.after", _ => Observer.Full(_));

            var notices = observer!.Notices;
            var row = Compare(test, state, mode, changed, before, cheapBefore, cheap, after, notices, ownStart, ownEnd, checkedAt, fullAt);
            if (observer.Failures.Count > 0)
                row = row with { Failure = Join(row.Failure, "subscription: " + string.Join("; ", observer.Failures)) };
            if (activeBefore != activeAfter)
                row = row with { AppEvents = [.. row.AppEvents, $"active {activeBefore} -> {activeAfter}"] };
            Add(row);
        }
        catch (Exception error) when (error is not OperationCanceledException and not TimeoutException)
        {
            p.Log.Event("case.failed", new { test = test.Id, state, mode, error = error.ToString() });
            Add(new(test.Id, test.Group, test.Victim, state, mode, test.Control, $"{error.GetType().Name}: {error.Message}", "", "", 0, null, null, [], []));
        }
        finally
        {
            await p.Run("case.end", app =>
            {
                observer?.Dispose();
                Probe.Collect();
            });
            await Request("release", new { });
        }
    }

    private Changed Self(ISldWorks app, Case test)
    {
        var r = Tamper.Run(app, fixtures, test, "plain");
        return new(r.Before, r.After, r.Start, r.End, r.Error);
    }

    private static string Join(string? a, string b) => a is null ? b : a + "; " + b;

    private static Row Compare(Case test, string state, string mode, Changed changed, List<DocRead> before, List<DocRead> cheapBefore,
        List<DocRead> cheap, List<DocRead> after, Notice[] notices, long ownStart, long ownEnd, long checkedAt, long fullAt)
    {
        // A setup made between subscribing and the change would count here; setup runs before subscribing.
        var window = notices.Where(n => n.At >= changed.Start && n.At <= checkedAt).ToList();
        var documents = before.Select(b => b.Name).Union(cheap.Select(c => c.Name)).Where(name => name != "target").Select(name =>
        {
            var x = before.FirstOrDefault(d => d.Name == name);
            var c = cheap.FirstOrDefault(d => d.Name == name);
            var y = after.FirstOrDefault(d => d.Name == name);
            // The check compares cheap reads with cheap reads: a drawing's configuration reads differently through the full path.
            var b = cheapBefore.FirstOrDefault(d => d.Name == name);
            var membership = x is null || y is null || c is null || b is null || b.Identity != c.Identity;
            string[] Events(long from, long to) => notices.Where(n => n.Document == name && n.At > from && n.At <= to).Select(n => n.Event).ToArray();
            var content = x?.Content is not null && y?.Content is not null && !x.Content.SameAs(y.Content);
            // The full read's own stamp, flag and configuration: a value that moves only after the check is one the check misses.
            var later = x is not null && y is not null && (x.Stamp != y.Stamp || x.Dirty != y.Dirty || x.Configuration != y.Configuration);
            var selection = x?.Selection is not null && y?.Selection is not null && !SamePicks(x.Selection, y.Selection);
            var cheapDiff = b is not null && c is not null &&
                (b.Stamp != c.Stamp || b.Dirty != c.Dirty || b.Configuration != c.Configuration);
            return new DocResult(name, x?.Dirty ?? false, content, later, cheapDiff,
                x is not null && y is not null && x.Visible != y.Visible, selection,
                b is not null && c is not null && b.Features != c.Features, membership,
                y?.Error is { } e && e != x?.Error ? e : null,
                window.Where(n => n.Document == name).Select(n => n.Event).ToArray(), Events(checkedAt, fullAt), Events(ownStart - 1, ownEnd));
        }).ToArray();
        double Ms(long ticks) => Stopwatch.GetElapsedTime(changed.End, ticks).TotalMilliseconds;
        var mine = window.Where(n => n.Document != "(app)").ToList();
        return new(test.Id, test.Group, test.Victim, state, mode, test.Control, changed.Error, changed.Before, changed.After,
            Stopwatch.GetElapsedTime(changed.Start, changed.End).TotalMilliseconds,
            mine.Count > 0 ? Ms(mine.Min(n => n.At)) : null, mine.Count > 0 ? Ms(mine.Max(n => n.At)) : null,
            window.Where(n => n.Document == "(app)").Select(n => n.Event).Distinct().ToArray(), documents);
    }

    // Each full read makes its own document identities, so only the picks are compared, by type, mark and persistent reference.
    private static bool SamePicks(SwAgent.Host.Documents.UiSelection a, SwAgent.Host.Documents.UiSelection b) =>
        a.Picks.Count == b.Picks.Count && a.Picks.Zip(b.Picks).All(pair => pair.First.Type == pair.Second.Type &&
            pair.First.Mark == pair.Second.Mark && pair.First.Entity.SequenceEqual(pair.Second.Entity));

    private Task<JsonObject> Request(string command, object args) => child.Request(command, args, CallLimit, p.Cancel);

    private void Add(Row row)
    {
        Rows.Add(row);
        File.AppendAllText(rowsPath, JsonSerializer.Serialize(row, Report.Line) + "\n");
        p.Log.Event("case.done", new
        {
            row.Case, row.State, row.Mode, row.Verdict, row.Failure,
            misses = row.Misses.Select(d => d.Document + ":" + d.Differences).ToArray(),
        });
    }
}
