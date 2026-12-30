using SwAgent.Host.Connection;
using SwAgent.Host.Interop;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

internal interface IHiddenOpenPresentation : IDisposable
{
    void Show(string path, Action<JobFinding> report);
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

    public void Show(string path, Action<JobFinding> report)
    {
        if (!_captured.TryGetValue(path, out var expected))
        {
            report(LeftHidden(path, "Could not confirm the observed document's identity."));
            return;
        }
        var item = _app.GetOpenDocumentByName(path);
        var shown = false;
        try
        {
            if (item is not ModelDoc2 model || _scope.Identify(model) != expected)
            {
                report(LeftHidden(path, "The document changed before its window could be shown."));
                return;
            }
            if (model.Visible)
                return;
            if (InteractivePrecheck.FindBusy(_app, _pid) is { } busy)
            {
                report(LeftHidden(path, $"SolidWorks is busy: {busy}."));
                return;
            }

            using var observation = new ActivationObservation(_app);
            var checkpoint = observation.Read();
            var baseline = _scope.Active(_app);
            if (checkpoint != observation.Read())
            {
                report(LeftHidden(path, "The active document changed before its window could be shown."));
                return;
            }

            model.Visible = true;
            if (!model.Visible)
            {
                report(LeftHidden(path, "SolidWorks did not show the document window."));
                return;
            }

            shown = true;
            report(new("shownForUser", path, "Shown in SolidWorks after its window opened invisibly."));
            if (baseline is null)
                return;

            RestoreObservedActivation(baseline, expected, checkpoint, observation.Read, () => _scope.Active(_app),
                () => _scope.Inventory(_app), () => InteractivePrecheck.FindBusy(_app, _pid), Activate, report);
        }
        catch (Exception ex) when (shown && ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        {
            report(new("activationUncertain", path, $"The shown window was kept after activation verification failed: {ex.Message}"));
            if (ComErrors.IsDisconnect(ex))
                throw;
        }
        finally { ComObjects.Release(item); }
    }

    internal static void RestoreObservedActivation(UiDocument baseline, UiDocument installed, long beforeShow,
        Func<long> readEvents, Func<UiDocument?> active, Func<IReadOnlyList<UiDocument>> inventory,
        Func<string?> busy, Func<string, int> activate, Action<JobFinding> report)
    {
        var checkpoint = readEvents();
        var shown = active();
        var uninterrupted = checkpoint == readEvents() && shown == installed && checkpoint == beforeShow + 1;
        var disposition = UiOwnership.DecideActivation(baseline, installed, shown,
            uninterrupted ? UiEvidence.UninterruptedWorkerAction : UiEvidence.Unattributed, shownForUser: true);
        if (disposition == UiDisposition.Unchanged)
            return;
        if (disposition != UiDisposition.RestoreWorkerState)
        {
            report(new("activationUncertain", installed.Path, "Left the current active document in place because the window switch could not be attributed."));
            return;
        }

        var open = inventory();
        if (!open.Contains(baseline)
            || open.Count(doc => StringComparer.OrdinalIgnoreCase.Equals(doc.Title, baseline.Title)) != 1
            || busy() is not null || active() != installed || readEvents() != checkpoint)
        {
            report(new("activationUncertain", baseline.Path, "The previous active window could not safely be restored."));
            return;
        }

        var errors = activate(baseline.Title);
        if (errors != 0 || active() != baseline)
            report(new("activationUncertain", baseline.Path, $"SolidWorks did not restore the previous active window (error {errors})."));
    }

    private int Activate(string title)
    {
        var errors = 0;
        var activated = _app.ActivateDoc3(title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
        ComObjects.Release(activated);
        return errors;
    }

    private static JobFinding LeftHidden(string path, string detail) => new("outsideScopeLeftHidden", path, detail);

    public void Dispose() => _scope.Dispose();

    internal sealed class ActivationObservation : IDisposable
    {
        private readonly IDisposable _events;
        private readonly ActiveDocumentSampler? _sampler;
        private long _activation;

        internal ActivationObservation(ISldWorks app)
        {
            if (SolidWorksEvents.ApplicationSinkAllowed(app))
                _events = SolidWorksEvents.Subscribe(app, typeof(DSldWorksEvents), [("ActiveDocChangeNotify", (Func<int>)OnActive)]);
            else
                _events = _sampler = new(app);
        }

        internal long Read() => _sampler?.Poll() ?? Interlocked.Read(ref _activation);

        private int OnActive()
        {
            Interlocked.Increment(ref _activation);
            return 0;
        }

        public void Dispose() => _events.Dispose();
    }
}
