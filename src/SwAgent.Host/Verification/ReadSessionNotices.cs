using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Interop;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Verification;

internal enum ReadNoticeKind { Modified, Content, Configuration, Save, Closed, Opened }

internal sealed record ReadNotice(Guid? Model, string Identity, ReadNoticeKind Kind, int? SaveKind = null, string? Origin = null);

/// <summary>Document content and inventory notices are sticky. Selection notices only
/// invalidate an in-flight comparison. Snapshots remain required.</summary>
internal sealed class ReadSessionNotices : IDisposable
{
    private readonly List<Action> _detach = [];
    private readonly Dictionary<Guid, PartUiObservation> _parts = [];
    private readonly object _gate = new();
    private readonly HashSet<ReadNotice>? _notices;
    private readonly Dictionary<Guid, long> _modelEpochs = [];
    private readonly Dictionary<Guid, ReadNotice> _firstModelNotices = [];
    private const int NoticeLimit = 512;
    private long _epoch;
    private bool _overflowed;
    private string? _lost;

    private readonly bool _applicationEvents;
    private readonly ActiveDocumentSampler? _sampler;
    private readonly HashSet<Guid> _known = [];
    private long _switches;

    /// <param name="app">SolidWorks.</param>
    /// <param name="trackSession">Whether to keep the notices and hear of opens and window switches; false keeps only counts.</param>
    /// <param name="applicationEvents">False for an owner that reads only its documents' notices: nothing is advised on the
    /// application, for the session or for a tracked part. On SolidWorks 2024 such a sink can crash SolidWorks when documents
    /// are closed (spike 14), so there none is advised for anyone, and <see cref="Sample"/> looks instead.</param>
    internal ReadSessionNotices(ISldWorks app, bool trackSession = true, bool applicationEvents = true)
    {
        // Long-lived model witnesses need only per-model epochs, with no app-wide subscriptions or retained history.
        if (!trackSession)
            return;
        _notices = [];
        _applicationEvents = applicationEvents;
        if (!applicationEvents)
            return;
        if (!SolidWorksEvents.ApplicationSinkAllowed(app))
        {
            _applicationEvents = false;
            _sampler = new(app);
            _detach.Add(_sampler.Dispose);
            foreach (var document in _sampler.Inventory())
                _known.Add(document.Identity);
            return;
        }
        _detach.Add(SolidWorksEvents.Subscribe(app, typeof(DSldWorksEvents),
            [("ActiveDocChangeNotify", (Func<int>)Changed), ("FileOpenPostNotify", (Func<string, int>)Opened)],
            error => Lost(null, error)).Dispose);
    }

    /// <summary>
    /// Where no application sink may be advised, looks at the active document and the open documents and records what the sink
    /// would have said of the difference: a switch moves the epoch, a document not seen before was opened. Call it, on the STA,
    /// wherever a comparison is about to be made; elsewhere it does nothing. A document opened and closed again between two
    /// samples, and a switch away and back, go unnoticed.
    /// </summary>
    internal void Sample()
    {
        if (_sampler is null)
            return;
        try
        {
            using var reads = JobCommandScope.Reads();
            CountSwitches();
            foreach (var document in _sampler.Inventory())
            {
                if (!_known.Add(document.Identity))
                    continue;
                // An untitled document is new, not opened from a file: no notice of an open would have named it.
                if (document.Path.Length != 0)
                    Opened(document.Path);
                else
                    Changed();
            }
        }
#pragma warning disable CA1031 // A sample that could not be taken is lost coverage, as a notice that could not be read is.
        catch (Exception error) when (!ComErrors.IsDisconnect(error))
#pragma warning restore CA1031
        {
            Lost(null, error);
        }
    }

    /// <summary>
    /// The active document alone, for a temporary UI borrow: it walks no document. An open that takes the window is seen as a
    /// switch; any other is found by the next <see cref="Sample"/>.
    /// </summary>
    internal void SampleActive()
    {
        if (_sampler is null)
            return;
        try
        {
            using var reads = JobCommandScope.Reads();
            CountSwitches();
        }
#pragma warning disable CA1031
        catch (Exception error) when (!ComErrors.IsDisconnect(error))
#pragma warning restore CA1031
        {
            Lost(null, error);
        }
    }

    private void CountSwitches()
    {
        var switches = _sampler!.Poll();
        if (switches == _switches)
            return;
        _switches = switches;
        Changed();
    }

    internal long Epoch { get { lock (_gate) return _epoch; } }
    internal long ModelEpoch(Guid identity) { lock (_gate) return _modelEpochs.GetValueOrDefault(identity); }

    /// <summary>The first notice attributed to a tracked model, kept even when session history is not.</summary>
    internal ReadNotice? FirstModelNotice(Guid identity) { lock (_gate) return _firstModelNotices.GetValueOrDefault(identity); }

    internal Checkpoint Observation { get { lock (_gate) return new(_epoch, _overflowed, _lost); } }

    /// <param name="Epoch">The session's notice count when sampled.</param>
    /// <param name="Overflowed">Whether retained notices exceeded their limit.</param>
    /// <param name="Lost">Why event delivery failed (a handler threw, or SolidWorks' arguments could not be decoded),
    /// once it has: notices may be missing from then on.</param>
    internal readonly record struct Checkpoint(long Epoch, bool Overflowed, string? Lost = null)
    {
        private const string RetentionExceeded = "SolidWorks event observation exceeded its retention limit.";

        internal void RequirePreflightCoverage(long baselineEpoch, string changeMessage)
        {
            if (Overflowed)
                throw new InvalidOperationException(RetentionExceeded);
            if (Lost is not null)
                throw new InvalidOperationException(Lost);
            if (Epoch != baselineEpoch)
                throw SafetyRules.Attach(new InvalidOperationException(changeMessage), SafetyRules.ProofReadBaselineChanged);
        }

        internal void ReportCoverageLoss(Action<VerifiedReadFinding> report)
        {
            if (Overflowed)
                report(new("noticeCoverageLost", "(session)", RetentionExceeded));
            if (Lost is not null)
                report(new("noticeCoverageLost", "(session)", Lost));
        }
    }
    internal ReadNotice[] Notices { get { lock (_gate) return _notices is null ? [] : [.. _notices]; } }

    internal PartUiObservation.Sample? PartSample(Guid identity) =>
        PartObserver(identity)?.Read();

    internal PartUiObservation? PartObserver(Guid identity) => _parts.GetValueOrDefault(identity);

    internal void Track(ISldWorks app, ModelDoc2 model, UiDocument identity, bool allModelItems = false,
        Func<int, string, bool>? preparedSave = null,
        Func<string, string, string, string, int, bool>? preparedDrawingProperty = null, bool trackPartUi = true,
        Func<string, string, bool>? preparedNativeProperty = null, bool reloads = false, bool sketchSolves = false)
    {
        var key = string.IsNullOrEmpty(identity.Path) ? "doc:" + identity.Title : identity.Path;
        var events = SolidWorksEvents.DocumentInterface(model)
            ?? throw new InvalidOperationException($"Event observation is unavailable for '{identity.Title}'.");
        // One sink per document (#51): never one += per event on an assembly.
        List<(string, Delegate)> handlers =
        [
            ("ModifyNotify", (Func<int>)Modified),
            ("DimensionChangeNotify", (Func<object, int>)DimensionChanged),
            ("ActiveConfigChangePostNotify", (Func<int>)ConfigurationChanged),
            ("UndoPostNotify", (Func<int>)ContentChanged),
            ("RedoPostNotify", (Func<int>)ContentChanged),
            ("ChangeCustomPropertyNotify", events == typeof(DDrawingDocEvents)
                ? (Func<string, string, string, string, int, int>)DrawingPropertyChanged
                : (Func<string, string, string, string, int, int>)PropertyChanged),
            ("AddCustomPropertyNotify", (Func<string, string, string, int, int>)PropertyAddedOrDeleted),
            ("DeleteCustomPropertyNotify", (Func<string, string, string, int, int>)PropertyAddedOrDeleted),
            ("RenameItemNotify", (Func<int, string, string, int>)ItemRenamed),
            ("AddItemNotify", (Func<int, string, int>)ItemAddedOrDeleted),
            ("DeleteItemNotify", (Func<int, string, int>)ItemAddedOrDeleted),
            ("FileSavePostNotify", (Func<int, string, int>)Saved),
            ("NewSelectionNotify", (Func<int>)Changed),
            ("DestroyNotify2", (Func<int, int>)Destroyed),
        ];
        // Only for a witness that judges a document unchanged by its silence: after a reload the object may stay and hold another
        // state, and a change of units changes what is read of it (a property linked to the mass, say) without marking it changed.
        if (reloads)
        {
            handlers.Add(("FileReloadPreNotify", (Func<int>)ContentChanged));
            handlers.Add(("FileReloadNotify", (Func<int>)ContentChanged));
            handlers.Add(("UnitsChangeNotify", (Func<int>)ContentChanged));
        }
        // Deleting a sketch relation with no sketch open changes what the part-content read reads and raises nothing else.
        if (sketchSolves)
            handlers.Add(("SketchSolveNotify", (Func<string, int>)SketchSolved));
        if (events == typeof(DAssemblyDocEvents))
            handlers.Add(("ComponentConfigurationChangeNotify", (Func<string, string, string, int>)ComponentConfigurationChanged));
        _detach.Add(SolidWorksEvents.Subscribe(model, events, handlers, error => Lost(identity.Identity, error)).Dispose);

        if (trackPartUi && events == typeof(DPartDocEvents) && model is PartDoc part)
        {
            var observer = new PartUiObservation(_applicationEvents ? app : null, part, _sampler);
            _detach.Add(observer.Dispose);
            _parts.Add(identity.Identity, observer);
        }

        int Attributed(ReadNoticeKind kind) => Record(new(identity.Identity, key, kind));
        int Modified() => Attributed(ReadNoticeKind.Modified);
        int ContentChanged() => Attributed(ReadNoticeKind.Content);
        int ConfigurationChanged() => Attributed(ReadNoticeKind.Configuration);
        int DimensionChanged(object _) => ContentChanged();
        int SketchSolved(string _) => ContentChanged();
        int PropertyChanged(string name, string configuration, string _oldValue, string _newValue, int _type) =>
            preparedNativeProperty?.Invoke(name, configuration) == true ? 0 : ContentChanged();
        int PropertyAddedOrDeleted(string name, string configuration, string _value, int _type) =>
            preparedNativeProperty?.Invoke(name, configuration) == true ? 0 : ContentChanged();
        int ComponentConfigurationChanged(string _, string _oldValue, string _newValue) => ConfigurationChanged();
        int ItemRenamed(int entity, string _, string _newValue) => ItemAddedOrDeleted(entity, _newValue);
        int ItemAddedOrDeleted(int entity, string _) => (swNotifyEntityType_e)entity switch
        {
            swNotifyEntityType_e.swNotifyFeature or swNotifyEntityType_e.swNotifyComponent or
                swNotifyEntityType_e.swNotifyComponentInternal => ContentChanged(),
            swNotifyEntityType_e.swNotifyConfiguration or swNotifyEntityType_e.swNotifyDerivedConfiguration =>
                ConfigurationChanged(),
            _ when allModelItems => ContentChanged(),
            _ => Changed(),
        };
        int DrawingPropertyChanged(string name, string configuration, string oldValue, string newValue, int type)
        {
            if (preparedDrawingProperty is null)
                return PropertyChanged(name, configuration, oldValue, newValue, type);
            if (preparedDrawingProperty(name, configuration, oldValue, newValue, type))
                return 0;
            string detail = name == "SW_UnitsMassPropLength" && int.TryParse(oldValue, out var oldUnit) && int.TryParse(newValue, out var newUnit)
                ? $", integer values {oldUnit} to {newUnit}" : string.Empty;
            return Record(new(identity.Identity, key, ReadNoticeKind.Content,
                Origin: $"ChangeCustomPropertyNotify ({name}, configuration {configuration ?? "(null)"}, type {type}{detail})"));
        }
        int Destroyed(int _) => Attributed(ReadNoticeKind.Closed);
        int Saved(int kind, string fileName) => preparedSave?.Invoke(kind, fileName) == true ? 0 :
            Record(new(identity.Identity, string.IsNullOrEmpty(fileName) ? key : fileName, ReadNoticeKind.Save, kind));
    }

    private int Opened(string path) => Record(new(null, path, ReadNoticeKind.Opened));

    private int Record(ReadNotice notice)
    {
        lock (_gate)
        {
            if (_notices is not null && !_overflowed)
            {
                if (_notices.Count < NoticeLimit && notice.Identity is { Length: <= 4096 })
                    _notices.Add(notice);
                else if (!_notices.Contains(notice))
                    _overflowed = true;
            }
            _epoch++;
            if (notice.Model is { } model)
            {
                _modelEpochs[model] = _epoch;
                _firstModelNotices.TryAdd(model, notice);
            }
        }
        return 0;
    }

    /// <summary>Event delivery failed: notices may be missing, so coverage is lost for the session and the model's epoch
    /// moves, which invalidates every comparison in flight.</summary>
    internal void Lost(Guid? model, Exception error)
    {
        lock (_gate)
        {
            _lost ??= $"SolidWorks event delivery failed ({error.GetType().Name}: {error.Message}), so notices may be missing.";
            _epoch++;
            if (model is { } identity)
                _modelEpochs[identity] = _epoch;
        }
    }

    private int Changed()
    {
        lock (_gate)
            _epoch++;
        return 0;
    }

    public void Dispose()
    {
        Exception? failure = null;
        for (var index = _detach.Count - 1; index >= 0; index--)
        {
            try { _detach[index](); }
            catch (Exception error) when (error is COMException or InvalidComObjectException or System.Reflection.TargetInvocationException)
            {
                failure ??= error;
            }
        }
        _detach.Clear();
        _parts.Clear();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
