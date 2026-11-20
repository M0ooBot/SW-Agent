using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

internal interface IHiddenOpenPresentation : IDisposable
{
    IReadOnlyList<JobFinding> Show(string path);
}

/// <summary>Shows only the same document seen in the immediate inventory, and restores activation
/// only if the application's activation notices attribute it to the worker's show.</summary>
internal sealed class HiddenOpenPresentation : IHiddenOpenPresentation
{
    private readonly ISldWorks _app;
    private readonly int _pid;
    private readonly UiDocumentScope _scope = new();
    private readonly Dictionary<string, UiDocument> _captured = new(StringComparer.OrdinalIgnoreCase);

    internal HiddenOpenPresentation(ISldWorks app, int pid)
    {
        _app = app;
        _pid = pid;
    }

    internal void Capture(string path, ModelDoc2 model) => _captured.TryAdd(path, _scope.Identify(model));

    public IReadOnlyList<JobFinding> Show(string path)
    {
        if (!_captured.TryGetValue(path, out var expected))
            return [LeftHidden(path, "Could not confirm the observed document's identity.")];
        var item = _app.GetOpenDocumentByName(path);
        try
        {
            if (item is not ModelDoc2 model || _scope.Identify(model) != expected)
                return [LeftHidden(path, "The document changed before its window could be shown.")];
            if (model.Visible)
                return [];
            if (InteractivePrecheck.FindBusy(_app, _pid) is { } busy)
                return [LeftHidden(path, $"SolidWorks is busy: {busy}.")];

            using var observation = new ActivationObservation(_app);
            var checkpoint = observation.Read();
            var baseline = _scope.Active(_app);
            if (checkpoint != observation.Read())
                return [LeftHidden(path, "The active document changed before its window could be shown.")];

            model.Visible = true;
            if (!model.Visible)
                return [LeftHidden(path, "SolidWorks did not show the document window.")];

            var findings = new List<JobFinding> { new("shownForUser", path, "Shown in SolidWorks after its window opened invisibly.") };
            if (baseline is null)
                return findings;

            var after = observation.Read();
            var active = _scope.Active(_app);
            var stable = after == observation.Read();
            var workerOwnsActivation = stable && active == expected && after == checkpoint + 1;
            var disposition = UiOwnership.DecideActivation(baseline, expected, active,
                workerOwnsActivation ? UiEvidence.UninterruptedWorkerAction : UiEvidence.Unattributed, shownForUser: true);
            if (disposition == UiDisposition.Ambiguous)
                findings.Add(new("activationUncertain", path, "Left the current active document in place because the window switch could not be attributed."));
            else if (disposition == UiDisposition.RestoreWorkerState)
                RestoreActivation(baseline, expected, after, observation, findings);
            return findings;
        }
        finally { ComObjects.Release(item); }
    }

    private void RestoreActivation(UiDocument baseline, UiDocument installed, long checkpoint,
        ActivationObservation observation, List<JobFinding> findings)
    {
        var inventory = _scope.Inventory(_app);
        if (!inventory.Contains(baseline)
            || inventory.Count(doc => StringComparer.OrdinalIgnoreCase.Equals(doc.Title, baseline.Title)) != 1
            || InteractivePrecheck.FindBusy(_app, _pid) is not null
            || _scope.Active(_app) != installed || observation.Read() != checkpoint)
        {
            findings.Add(new("activationUncertain", baseline.Path, "The previous active window could not safely be restored."));
            return;
        }

        var errors = 0;
        var activated = _app.ActivateDoc3(baseline.Title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
        try
        {
            if (errors != 0 || _scope.Active(_app) != baseline)
                findings.Add(new("activationUncertain", baseline.Path, $"SolidWorks did not restore the previous active window (error {errors})."));
        }
        finally { ComObjects.Release(activated); }
    }

    private static JobFinding LeftHidden(string path, string detail) => new("outsideScopeLeftHidden", path, detail);

    public void Dispose() => _scope.Dispose();

    private sealed class ActivationObservation : IDisposable
    {
        private readonly DSldWorksEvents_Event _events;
        private long _activation;

        internal ActivationObservation(ISldWorks app)
        {
            _events = (DSldWorksEvents_Event)app;
            _events.ActiveDocChangeNotify += OnActive;
        }

        internal long Read() => Interlocked.Read(ref _activation);

        private int OnActive()
        {
            Interlocked.Increment(ref _activation);
            return 0;
        }

        public void Dispose() => _events.ActiveDocChangeNotify -= OnActive;
    }
}
