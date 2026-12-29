using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>When the parts of one run happened, in <see cref="Stopwatch"/> ticks.</summary>
internal sealed record Times(long OwnStart, long OwnEnd, long Start, long End, long FirstCheck, long Restore, long LastCheck, long ReadBack);

/// <summary>Runs the cases: fresh documents, subscribe, baseline read, change, check, restore, check, settle, read back, full read.</summary>
internal sealed class Matrix(Probe p, Fixtures12 fixtures, ChildProcess child, string rowsPath, bool checkFlag = false)
{
    /// <summary>The check's cheap reads, as the worker would make them: with CommandInProgress held when asked for.</summary>
    private T Held<T>(ISldWorks app, Func<T> read)
    {
        if (!checkFlag)
            return read();
        var before = app.CommandInProgress;
        app.CommandInProgress = true;
        try { return read(); }
        finally { app.CommandInProgress = before; }
    }

    private static readonly TimeSpan CallLimit = TimeSpan.FromMinutes(3);
    private Tamper.Pending? _pending;

    public List<Row> Rows { get; } = [];

    public async Task Run(Case test, string state, string mode, int settleMs, Func<Task<Tamper.Changed>>? byHand = null,
        Func<Task>? firstByHand = null, int attempt = 0)
    {
        Observer? observer = null;
        var self = mode is "self" or "self-cip";
        var restores = mode is "cip" or "gfx" or "self-cip";
        try
        {
            await p.Run("case.open", app =>
            {
                Fixtures12.CloseAll(app, p.Log);
                fixtures.Reset();
                fixtures.Open(app, test.Victim);
                fixtures.RequirePristine(app);
                if (test.Active)
                    fixtures.Activate(app, test.Victim);
            });
            // A real edit, not SetSaveFlag(): ModifyNotify is used up, as it is on a document the user has worked on.
            if (state == "dirty")
                await Request("dirty", new { });
            // What a case needs done first (suppress before an unsuppress, and so on), before the subscription and the baseline.
            if (byHand is null)
                await Request("setup", new { test = test.Id });
            else if (firstByHand is not null)
                await firstByHand();
            if (state == "clean" && !Case.KeepsUnsaved.Contains(test.Op))
            {
                await p.Run("case.save", app =>
                {
                    foreach (var model in Observer.Documents(app))
                    {
                        if (model.GetSaveFlag() && model.GetPathName().Length > 0 && !model.IsOpenedReadOnly())
                        {
                            int errors = 0, warnings = 0;
                            model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
                        }
                    }
                });
            }
            long ownStart = 0, ownEnd = 0, partStart = 0, partEnd = 0;
            (AgentWriteAct.PartRead? Read, string? Error) partBefore = (null, null), partAfter = (null, null);
            // The deeper read a live assembly edit makes of the parts it protects: made of every case whose changed document is
            // a part, and of the controls. A part it cannot read is recorded with why, and does not fail the case.
            (AgentWriteAct.PartRead? Read, string? Error) ReadPart(ISldWorks app) => Held<(AgentWriteAct.PartRead?, string?)>(app, () =>
            {
                try
                {
                    var model = fixtures.Find(app, test.Subject);
                    if (model is not PartDoc)
                        return (null, null);
                    return (new AgentWriteAct.PartRead(AgentDocuments.ReadAssemblyPartContent(model,
                        model.ConfigurationManager.ActiveConfiguration.Name, model.GetTitle(), SplineRecord.Exact, p.Cancel),
                        ProtectedPartSettings.Read(model)), null);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    return (null, error.GetType().Name + ": " + error.Message);
                }
            });
            await p.Run("case.subscribe", app =>
            {
                observer = new Observer();
                observer.Watch(app);
                p.Log.Event("sinks", new
                {
                    application = System.Environment.GetEnvironmentVariable("SPIKE12_NO_APP_SINK") != "1",
                    documents = Observer.Documents(app).Count - observer.Failures.Count,
                });
            });
            // Whatever the opening still has to say arrives before the change, not as a notice of it.
            await Task.Delay(500, p.Cancel);
            var (before, cheapBefore, activeBefore) = await p.Run("case.baseline", app =>
            {
                ownStart = Stopwatch.GetTimestamp();
                var rows = Observer.Full(app);
                ownEnd = Stopwatch.GetTimestamp();
                partStart = Stopwatch.GetTimestamp();
                partBefore = ReadPart(app);
                partEnd = Stopwatch.GetTimestamp();
                return (rows, Held(app, () => Observer.Cheap(app)), Observer.Active(app));
            });

            var changed = byHand is not null ? await byHand()
                : self ? await p.Run("case.self", app =>
                {
                    _pending = Tamper.Begin(app, fixtures, test, mode);
                    return _pending.Changed;
                })
                : (await Request("change", new { test = test.Id, mode }))["result"].Deserialize<Tamper.Changed>(Report.Line)!;

            // The check: the first calls after the change returned. The change is read back only later.
            var (first, firstActive) = await p.Run("case.check", app => Held(app, () => (Observer.Cheap(app), Observer.Active(app))));
            var firstCheck = Stopwatch.GetTimestamp();
            long restore = long.MaxValue, lastCheck = firstCheck;
            var (cheap, activeAfter) = (first, firstActive);
            if (restores)
            {
                restore = self
                    ? await p.Run("case.restore", _ => _pending!.Restore())
                    : (await Request("restore", new { }))["result"]!["at"]!.GetValue<long>();
                (cheap, activeAfter) = await p.Run("case.check2", app => Held(app, () => (Observer.Cheap(app), Observer.Active(app))));
                lastCheck = Stopwatch.GetTimestamp();
            }
            await Task.Delay(settleMs, p.Cancel);
            var readBack = Stopwatch.GetTimestamp();
            var afterValue = byHand is not null ? "done by hand" + (changed.Before.Length > 0 ? ": " + changed.Before : "")
                : self ? await p.Run("case.readback", _ => _pending!.ReadBack())
                : (await Request("readback", new { }))["result"]!["value"]!.GetValue<string>();
            var after = await p.Run("case.after", app => Observer.Full(app));
            if (partBefore.Read is not null)
                partAfter = await p.Run("case.partAfter", ReadPart);

            var times = new Times(ownStart, ownEnd, changed.Start, changed.End, firstCheck, restore, lastCheck, readBack);
            var row = Build(test, state, mode, changed, afterValue, byHand is not null, observer!.Failures, before, cheapBefore, first, cheap,
                after, observer.Notices, times, activeBefore, activeAfter) with { Attempt = attempt };
            if (partBefore.Read is not null || partBefore.Error is not null)
            {
                var name = test.Subject;
                var seen = partBefore.Read is not { } was ? null
                    : partAfter.Read is { } now ? AgentWriteAct.ProtectedPartDifference(was, now, dirtyBefore: true, dirtyNow: true, excused: true)
                    : "unreadable after the change: " + partAfter.Error;
                var own = observer.Notices.Where(n => n.At >= partStart && n.At <= partEnd).Select(n => n.Document + ":" + n.Event)
                    .Distinct().ToArray();
                row = row with
                {
                    Documents = row.Documents.Select(d => string.Equals(d.Document, name, StringComparison.OrdinalIgnoreCase)
                        ? d with
                        {
                            PartReadRan = partBefore.Read is not null, PartReadDifference = seen, PartReadError = partBefore.Error,
                            PartReadOwnNotices = own,
                        }
                        : d).ToArray(),
                };
            }
            Add(row);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            p.Log.Event("case.failed", new { test = test.Id, state, mode, error = error.ToString() });
            Add(new(test.Id, test.Group, test.Victim, test.Subject, state, mode, test.Active, test.Control,
                $"{error.GetType().Name}: {error.Message}", "", "", 0, [], null, null, []) { Attempt = attempt });
            // A call that never returned leaves a wedged SolidWorks behind: the run ends here, with this row written.
            if (error is TimeoutException)
                throw;
        }
        finally
        {
            try
            {
                await p.Run("case.end", app =>
                {
                    // A restore not reached because something threw.
                    _pending?.Restore();
                    _pending = null;
                    observer?.Dispose();
                    Probe.Collect();
                });
                await Request("release", new { });
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                p.Log.Event("case.endFailed", new { test = test.Id, error = error.Message });
            }
        }
    }

    private static string Join(string? a, string b) => a is null ? b : a + "; " + b;

    /// <summary>The row of one run from what was read, heard and reported; no SolidWorks call.</summary>
    internal static Row Build(Case test, string state, string mode, Tamper.Changed changed, string afterValue, bool byHand,
        IReadOnlyList<string> subscriptionFailures, List<DocRead> before, List<DocRead> cheapBefore, List<DocRead> first,
        List<DocRead> cheap, List<DocRead> after, Notice[] notices, Times times, string? activeBefore, string? activeAfter)
    {
        var failure = changed.Error;
        var beforeValue = byHand ? "" : changed.Before;
        if (beforeValue.StartsWith(Tamper.Unreadable, StringComparison.Ordinal) || afterValue.StartsWith(Tamper.Unreadable, StringComparison.Ordinal))
            failure = Join(failure, "the read-back failed: " + beforeValue + " / " + afterValue);
        if (subscriptionFailures.Count > 0)
            failure = Join(failure, "subscription: " + string.Join("; ", subscriptionFailures));
        // A step by hand that was not done changed nothing, whatever was heard meanwhile.
        var done = byHand && changed.Error is not null ? beforeValue : afterValue;
        return new(test.Id, test.Group, test.Victim, test.Subject, state, mode, test.Active, test.Control, failure, beforeValue,
            test.Control ? beforeValue : done, Stopwatch.GetElapsedTime(changed.Start, changed.End).TotalMilliseconds,
            notices.Where(n => n.Document == "(app)" && n.At >= changed.Start && n.At <= times.LastCheck).Select(n => n.Event).Distinct().ToArray(),
            activeBefore, activeAfter, Compare(before, cheapBefore, first, cheap, after, notices, times));
    }

    private static DocResult[] Compare(List<DocRead> before, List<DocRead> cheapBefore, List<DocRead> first, List<DocRead> cheap,
        List<DocRead> after, Notice[] notices, Times t)
    {
        // By name; a document saved under another name is found by its COM identity.
        static DocRead? Match(List<DocRead> rows, DocRead x) =>
            rows.FirstOrDefault(d => d.Name == x.Name) ?? rows.FirstOrDefault(d => d.Identity == x.Identity);
        static bool Moved(DocRead a, DocRead b) => a.Stamp != b.Stamp || a.Dirty != b.Dirty || a.Configuration != b.Configuration;

        var opened = cheap.Concat(after).Where(d => Match(before, d) is null).Select(d => d.Name).Distinct();
        var rows = before.Where(x => x.Name != "target").Select(x =>
        {
            // The checks compare cheap reads with cheap reads: a drawing's configuration reads differently through the full path.
            var b = Match(cheapBefore, x);
            var f = Match(first, x);
            var c = Match(cheap, x);
            var y = Match(after, x);
            var membership = b is null || c is null || y is null || b.Identity != c.Identity || x.Identity != y.Identity;
            var flagSet = b is not null && c is not null && !b.Dirty && c.Dirty;
            var stampMoved = b is not null && c is not null && b.Stamp != c.Stamp;
            var configurationMoved = b is not null && c is not null && b.Configuration != c.Configuration;
            return new DocResult(x.Name, x.Dirty,
                x.Content is not null && y?.Content is not null && !x.Content.SameAs(y.Content),
                y is not null && Moved(x, y),
                b is not null && c is not null && Moved(b, c),
                b is not null && f is not null && Moved(b, f),
                y is not null && x.Visible != y.Visible,
                x.Selection is not null && y?.Selection is not null && !SamePicks(x.Selection, y.Selection),
                b is not null && c is not null && b.Features != c.Features,
                membership,
                y is not null && x.Path != y.Path,
                x.Error, y?.Error,
                Phases(notices, x.Name, t),
                notices.Where(n => n.Document == x.Name && n.At > t.LastCheck && n.At <= t.ReadBack).Select(n => n.Event).ToArray(),
                notices.Where(n => n.Document == x.Name && n.At >= t.OwnStart && n.At <= t.OwnEnd).Select(n => n.Event).ToArray())
            { FlagSet = flagSet, StampMoved = stampMoved, ConfigurationMoved = configurationMoved };
        });
        // A document that was not there at the baseline is read by any check: it is new.
        var added = opened.Where(name => name != "target").Select(name => new DocResult(name, false, false, false, false, false, false,
            false, false, true, false, null, null, Phases(notices, name, t), [], []));
        return rows.Concat(added).ToArray();
    }

    private static NoticeAt[] Phases(Notice[] notices, string document, Times t) => notices
        .Where(n => n.Document == document && n.At > t.OwnEnd && n.At <= t.LastCheck)
        .Select(n => new NoticeAt(n.Event,
            n.At >= t.Restore ? "restored" : n.At < t.Start ? "before" : n.At <= t.End ? "during" : n.At <= t.FirstCheck ? "after" : "gap",
            Math.Round(Stopwatch.GetElapsedTime(t.End, n.At).TotalMilliseconds, 1)))
        .ToArray();

    // Each full read makes its own document identities, so only the picks are compared, by type, mark and persistent reference.
    private static bool SamePicks(UiSelection a, UiSelection b) =>
        a.Picks.Count == b.Picks.Count && a.Picks.Zip(b.Picks).All(pair => pair.First.Type == pair.Second.Type &&
            pair.First.Mark == pair.Second.Mark && pair.First.Entity.SequenceEqual(pair.Second.Entity));

    private Task<JsonObject> Request(string command, object args) => child.Request(command, args, CallLimit, p.Cancel);

    private void Add(Row row)
    {
        Rows.Add(row);
        File.AppendAllText(rowsPath, JsonSerializer.Serialize(row, Report.Line) + "\n");
        p.Log.Event("case.done", new
        {
            row.Case, row.State, row.Mode, row.Failure,
            misses = row.Misses.Select(d => d.Document + ":" + d.Differences).ToArray(),
        });
    }
}
