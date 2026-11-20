using SwAgent.Core.Journal;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;
using SwFm.Core.Sw;
using AgentDoc = SwAgent.Host.Documents.HiddenDoc<ProbeDocument>;
using ManagerDoc = SwFm.Core.Sw.HiddenDoc;

internal static class Program
{
    private const string A = @"C:\Probe.SLDASM";
    private const string B = @"C:\Probe.SLDASM";
    private const string C = @"C:\Probe\c.SLDASM";
    private const string Dep = @"C:\Probe\dep.SLDPRT";
    private const string Foreign = @"C:\Probeoreign.SLDASM";
    private const string Late = @"C:\Probe\late.SLDASM";

    [STAThread]
    private static void Main()
    {
        var session = new ProbeHost();
        var log = new ProbeLog();
        var journal = new ProbeJournal();
        var agent = new AgentDoc(session, journal, new LeftoverDocuments(), new UnrestoredVisibility(), log, TimeProvider.System);
        session.Scope[A] = [Dep];
        session.Scope[B] = [Dep];

        agent.With(A, _ =>
        {
            var same = OnSta(() => ManagerDoc.RunOwned<ProbeDocument, int>(session, () => session.Identity, A, 2, _ => throw UnexpectedWork(), willRebuild: true));
            Check(!same.Ok, "File Manager accepted the Agent's already-loaded target.");
            OnSta(() =>
            {
                try
                {
                    ManagerDoc.RunOwned(session, () => session.Identity, B, 2, (ProbeDocument _) => 42, willRebuild: true);
                    throw new InvalidOperationException("File Manager accepted a dependency claimed by the Agent.");
                }
                catch (TimeoutException) { return true; }
            });
            var peer = OnSta(() => ManagerDoc.RunOwned(session, () => session.Identity, C, 2, _ =>
            {
                Check(session.Has(A), "File Manager did not observe the Agent's independent open.");
                return 42;
            }));
            Check(peer.Ok && session.Has(A) && !session.Has(C), "One app's close interfered with the other's read.");
            session.Add(Late);
            return 42;
        }, CancellationToken.None);
        Check(session.Has(Late) && !session.Has(A), "Agent cleanup closed a late out-of-scope document.");

        session.OnOpen = () => session.Add(Foreign);
        var manager = ManagerDoc.RunOwned(session, () => session.Identity, B, 2, _ =>
        {
            OnSta(() =>
            {
                try
                {
                    agent.With<int>(B, _ => throw UnexpectedWork(), CancellationToken.None);
                    throw new InvalidOperationException("Agent accepted File Manager's invisible target.");
                }
                catch (TimeoutException) { return true; }
            });
            return 42;
        }, willRebuild: true);
        Check(manager.Ok && session.Has(Foreign) && !session.Has(B), "File Manager cleanup closed the unrelated newcomer.");
        session.OnOpen = null;

        session.FailRestoreType = 2;
        try
        {
            agent.With(A, _ => 42, CancellationToken.None);
            throw new InvalidOperationException("Agent accepted failed visibility restoration.");
        }
        catch (VisibilityNotRestoredException) { }
        session.FailRestoreType = 0;
        var repaired = ManagerDoc.RunOwned(session, () => session.Identity, B, 2, _ => 42);
        Check(repaired.Ok && session.Visible[2], "File Manager did not repair the Agent's shared record.");
        session.Visible[2] = false;
        agent.With(A, _ => 42, CancellationToken.None);
        Check(!session.Visible[2], "A stale Agent journal clobbered a default changed after File Manager repaired it.");
        session.Visible[2] = true;

        using (var cancel = new CancellationTokenSource())
        {
            session.OnSuppress = type =>
            {
                if (type == 3)
                {
                    session.Add(A);
                    cancel.Cancel();
                }
            };
            try
            {
                agent.With<int>(A, _ => throw UnexpectedWork(), cancel.Token);
                throw new InvalidOperationException("Agent did not honor cancellation before dispatch.");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token) { }
            Check(session.Has(A), "Agent closed a concurrent same-scope document without dispatching its open.");
            session.Remove(A);
            session.OnSuppress = null;
        }

        session.IgnoreHideType = 3;
        session.OnSuppress = type =>
        {
            if (type == 3)
                session.Add(A);
        };
        var opens = session.Opens;
        try
        {
            ManagerDoc.RunOwned(session, () => session.Identity, A, 2, _ => 42);
            throw new InvalidOperationException("File Manager accepted failed suppression.");
        }
        catch (IOException) when (session.Opens == opens) { }
        Check(session.Visible.Skip(1).All(v => v), "Failed suppression leaked visibility defaults.");
        Check(session.Has(A), "File Manager closed an unrelated document after suppression failed before dispatch.");
        session.Remove(A);
        session.IgnoreHideType = 0;
        session.OnSuppress = null;

        session.WarnAlreadyOpen = true;
        var raced = ManagerDoc.RunOwned<ProbeDocument, int>(session, () => session.Identity, A, 2, _ => throw UnexpectedWork(), willRebuild: true);
        Check(!raced.Ok && session.Has(A), "File Manager closed a race-opened document.");
        session.WarnAlreadyOpen = false;
        session.Remove(A);

        session.TakeoverAfterLoad = true;
        var takeover = ManagerDoc.RunOwned<ProbeDocument, int>(session, () => session.Identity, A, 2, _ => throw UnexpectedWork(), willRebuild: true);
        Check(!takeover.Ok && session.Has(A), "File Manager rebuilt or closed a document taken over by the user.");
        session.TakeoverAfterLoad = false;
        session.Remove(A);

        session.OnOpen = () => session.Held.Add(A);
        var held = ManagerDoc.RunOwned<ProbeDocument, int>(session, () => session.Identity, A, 2, _ => throw UnexpectedWork(), willRebuild: true);
        Check(!held.Ok && session.Has(A), "File Manager rebuilt or closed a document held by a visible document.");
        session.OnOpen = null;
        session.Held.Clear();
        session.Remove(A);

        foreach (var visibleAtCapture in new[] { true, false })
        {
            ArrangeTakeover();
            var declined = ManagerDoc.RunOwned<ProbeDocument, int>(session, () => session.Identity, A, 2,
                _ => throw UnexpectedWork(), willRebuild: true);
            Check(!declined.Ok && session.Has(A), "File Manager took ownership after the document was hidden or its holder released it.");
            session.Remove(A);

            ArrangeTakeover();
            try
            {
                agent.With<int>(A, _ => throw UnexpectedWork(), CancellationToken.None);
                throw new InvalidOperationException("Agent accepted a target that belonged to the user at capture.");
            }
            catch (TimeoutException) { }
            Check(session.Has(A), "Agent closed the document after it was hidden or its holder released it.");
            session.Remove(A);
            session.TakeoverAfterLoad = false;
            session.OnOpen = null;

            void ArrangeTakeover()
            {
                session.TakeoverAfterLoad = visibleAtCapture;
                session.OnOpen = () =>
                {
                    if (visibleAtCapture)
                        session.AfterInventory = () => session.Hide(A);
                    else
                    {
                        session.Held.Add(A);
                        session.AfterHolders = session.Held.Clear;
                    }
                };
            }
        }

        session.OnOpen = () => session.AfterHolders = () => throw new IOException("Holder state unavailable.");
        try
        {
            ManagerDoc.RunOwned(session, () => session.Identity, A, 2, _ => 42);
            throw new InvalidOperationException("File Manager accepted unreadable holder state.");
        }
        catch (IOException) when (session.Has(A)) { }
        session.Remove(A);

        try
        {
            agent.With(A, _ => 42, CancellationToken.None);
            throw new InvalidOperationException("Agent accepted unreadable holder state.");
        }
        catch (IOException) when (session.Has(A)) { }
        Check(journal.Entries.Values.OfType<ScopedHiddenOpenEntry>().Single().OwnedPaths is null,
            "Agent persisted ownership when holder state could not be read.");
        journal.Remove([journal.Entries.Keys.Single()]); // Reset fake state for the unrelated leftover case.
        session.Remove(A);
        session.OnOpen = null;

        session.Stuck = A;
        try
        {
            agent.With(A, _ => 42, CancellationToken.None);
            throw new InvalidOperationException("Agent did not report the leftover.");
        }
        catch (HiddenDocumentsLeftOpenException) { }
        session.Stuck = null;
        session.Remove(A);
        var reopening = ManagerDoc.RunOwned(session, () => session.Identity, A, 2, _ =>
        {
            OnSta(() => agent.With(C, _ => 42, CancellationToken.None));
            Check(session.Has(A), "Agent's leftover retry closed File Manager's replacement document.");
            return 42;
        });
        Check(reopening.Ok && !session.Has(A) && journal.Entries.Count == 0, "The replacement document or original journal entry remained.");

        const string trigger = @"C:\Probe\trigger.SLDPRT";
        session.Scope[A] = [Dep, trigger];
        session.OnOpen = () =>
        {
            session.Add(trigger);
            session.Add(Dep);
        };
        session.OnQuit = name =>
        {
            if (name == trigger)
                session.Held.Clear();
        };
        var managerHandoff = ManagerDoc.RunOwned(session, () => session.Identity, A, 2, _ =>
        {
            session.Held.Add(Dep);
            return 42;
        });
        Check(managerHandoff.Ok && session.Has(Dep) && !session.Has(A) && !session.Has(trigger),
            "File Manager reconsidered a taken-over document after its holder released it.");

        session.Remove(Dep);
        var reopened = false;
        session.OnQuit = name =>
        {
            if (name == trigger && !reopened)
            {
                reopened = true;
                session.Add(Dep);
            }
        };
        var managerReplacement = ManagerDoc.RunOwned(session, () => session.Identity, A, 2, _ => 42);
        Check(managerReplacement.Ok && session.Has(Dep) && !session.Has(A) && !session.Has(trigger),
            "File Manager closed a same-path replacement after confirming the original had closed.");

        session.Remove(Dep);
        session.OnOpen = null;
        session.OnQuit = null;
        var slashPath = ManagerDoc.RunOwned(session, () => session.Identity, "C:/Probe/a.SLDASM", 2, _ => 42);
        Check(slashPath.Ok && !session.Has(A), "SolidWorks returned a backslash path for a slash-spelled hidden open.");

        Console.WriteLine("PASS both product helpers: independent overlap, same target, shared dependency, foreign and late newcomers, visibility suppression, rebuild takeover and stale leftover.");
    }

    private static InvalidOperationException UnexpectedWork() => new("An unowned model reached a production callback.");

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static T OnSta<T>(Func<T> action)
    {
        var task = new Task<T>(action);
        var thread = new Thread(() => task.RunSynchronously()) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
    }
}

internal sealed record ProbeDocument(string Path, bool Visible);

internal sealed class ProbeHost : IHiddenDocHost<ProbeDocument>, IHiddenOpenHost<ProbeDocument>
{
    private readonly List<ProbeDocument> _docs = [];
    public (int Pid, DateTimeOffset Started) Identity { get; } = (Environment.ProcessId, DateTimeOffset.UtcNow);
    public (int Pid, DateTimeOffset Started)? SessionIdentity => Identity;
    public Dictionary<string, string[]> Scope { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool[] Visible { get; } = [true, true, true, true];
    public int IgnoreHideType { get; set; }
    public int FailRestoreType { get; set; }
    public Action? OnOpen { get; set; }
    public Action<string>? OnQuit { get; set; }
    public Action? AfterInventory { get; set; }
    public Action? AfterHolders { get; set; }
    public Action<int>? OnSuppress { get; set; }
    public bool WarnAlreadyOpen { get; set; }
    public bool TakeoverAfterLoad { get; set; }
    public string? Stuck { get; set; }
    public int Opens { get; private set; }

    public void Add(string path) => _docs.Add(new ProbeDocument(path, false));
    public bool Has(string path) => _docs.Any(d => d.Path == path);
    public void Remove(string path) => _docs.RemoveAll(d => d.Path == path);
    public void Hide(string path) => _docs[_docs.FindIndex(d => d.Path == path)] = new ProbeDocument(path, false);
    public bool GetVisible(int type) => Visible[type];
    public bool GetDocumentVisible(int type) => GetVisible(type);
    public void SetVisible(bool visible, int type)
    {
        if (visible ? type != FailRestoreType : type != IgnoreHideType)
            Visible[type] = visible;
        if (!visible)
            OnSuppress?.Invoke(type);
    }

    public void SetDocumentVisible(bool visible, int type) => SetVisible(visible, type);
    public IReadOnlyList<string> Dependencies(string path) => Scope.GetValueOrDefault(path) ?? [];
    public HashSet<string> Held { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> HeldByVisibleDocuments()
    {
        var snapshot = new HashSet<string>(Held, StringComparer.OrdinalIgnoreCase);
        var after = AfterHolders;
        AfterHolders = null;
        after?.Invoke();
        return snapshot;
    }

    public IReadOnlyList<(string, string)> ReferencedByVisibleDocuments() =>
        [.. HeldByVisibleDocuments().Select(path => (path, "visible holder"))];

    public IReadOnlyList<OpenDocument> OpenDocuments() =>
        Inventory(d => new OpenDocument(d.Path, Path.GetFileName(d.Path), d.Visible));

    public IReadOnlyList<HiddenOpenDocument> Documents() =>
        Inventory(d => new HiddenOpenDocument(d.Path, Path.GetFileName(d.Path), d.Visible));

    private List<T> Inventory<T>(Func<ProbeDocument, T> read)
    {
        var snapshot = _docs.Select(read).ToList();
        var after = AfterInventory;
        AfterInventory = null;
        after?.Invoke();
        return snapshot;
    }

    public ProbeDocument Open(string path, int type, out int errors, out int warnings)
    {
        errors = 0;
        warnings = WarnAlreadyOpen ? 128 : 0;
        Opens++;
        var doc = new ProbeDocument(Path.GetFullPath(path), TakeoverAfterLoad);
        _docs.Add(doc);
        OnOpen?.Invoke();
        return doc;
    }

    public string PathOf(ProbeDocument document) => document.Path;
    public void Release(ProbeDocument document) { }
    public void Quit(string name)
    {
        OnQuit?.Invoke(name);
        var doc = _docs.FirstOrDefault(d => d.Path == name || Path.GetFileName(d.Path) == name);
        if (doc is null)
            return;
        if (doc.Visible)
            throw new InvalidOperationException("A visible document reached QuitDoc.");
        if (doc.Path != Stuck)
            _docs.Remove(doc);
    }

    public void QuitDoc(string name) => Quit(name);
    public void CollectReleasedWrappers() { }
}

internal sealed class ProbeJournal : IWorkerJournal
{
    public Dictionary<string, JournalEntry> Entries { get; } = new(StringComparer.Ordinal);

    public void Append(IReadOnlyList<JournalEntry> entries)
    {
        foreach (var entry in entries)
            Entries.Add(entry.Id, entry);
    }

    public HiddenOpenEntry? FindHiddenOpen(string id) => Entries.GetValueOrDefault(id) as HiddenOpenEntry;

    public void Replace(JournalEntry entry) => Entries[entry.Id] = entry;

    public void Remove(IReadOnlyCollection<string> entryIds)
    {
        foreach (var id in entryIds)
            Entries.Remove(id);
    }
}

internal sealed class ProbeLog : IWorkerLog
{
    public void Event(string name, string detail = "") { }
}
