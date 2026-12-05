using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;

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

    internal ReadSessionNotices(ISldWorks app, bool trackSession = true)
    {
        // Long-lived model witnesses need only per-model epochs, with no app-wide subscriptions or retained history.
        if (!trackSession)
            return;
        _notices = [];
        var events = (DSldWorksEvents_Event)app;
        Add(() => events.ActiveDocChangeNotify += Changed, () => events.ActiveDocChangeNotify -= Changed);
        try { Add(() => events.FileOpenPostNotify += Opened, () => events.FileOpenPostNotify -= Opened); }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal long Epoch { get { lock (_gate) return _epoch; } }
    internal long ModelEpoch(Guid identity) { lock (_gate) return _modelEpochs.GetValueOrDefault(identity); }

    /// <summary>The first notice attributed to a tracked model, kept even when session history is not.</summary>
    internal ReadNotice? FirstModelNotice(Guid identity) { lock (_gate) return _firstModelNotices.GetValueOrDefault(identity); }

    internal Checkpoint Observation { get { lock (_gate) return new(_epoch, _overflowed); } }

    internal readonly record struct Checkpoint(long Epoch, bool Overflowed)
    {
        private const string RetentionExceeded = "SolidWorks event observation exceeded its retention limit.";

        internal void RequirePreflightCoverage(long baselineEpoch, string changeMessage)
        {
            if (Overflowed)
                throw new InvalidOperationException(RetentionExceeded);
            if (Epoch != baselineEpoch)
                throw new InvalidOperationException(changeMessage);
        }

        internal void ReportCoverageLoss(Action<VerifiedReadFinding> report)
        {
            if (Overflowed)
                report(new("noticeCoverageLost", "(session)", RetentionExceeded));
        }
    }
    internal ReadNotice[] Notices { get { lock (_gate) return _notices is null ? [] : [.. _notices]; } }

    internal PartUiObservation.Sample? PartSample(Guid identity) =>
        PartObserver(identity)?.Read();

    internal PartUiObservation? PartObserver(Guid identity) => _parts.GetValueOrDefault(identity);

    internal void Track(ISldWorks app, ModelDoc2 model, UiDocument identity, bool allModelItems = false,
        Func<int, string, bool>? preparedSave = null,
        Func<string, string, string, string, int, bool>? preparedDrawingProperty = null, bool trackPartUi = true,
        Func<string, string, bool>? preparedNativeProperty = null)
    {
        var key = string.IsNullOrEmpty(identity.Path) ? "doc:" + identity.Title : identity.Path;
        // Select the event interface for the native document type before probing the COM object.
        var kind = (swDocumentTypes_e)model.GetType();
        switch (kind)
        {
            case swDocumentTypes_e.swDocPART when model is DPartDocEvents_Event events:
                Add(() => events.ModifyNotify += Modified, () => events.ModifyNotify -= Modified);
                Add(() => events.DimensionChangeNotify += DimensionChanged, () => events.DimensionChangeNotify -= DimensionChanged);
                Add(() => events.ActiveConfigChangePostNotify += ConfigurationChanged, () => events.ActiveConfigChangePostNotify -= ConfigurationChanged);
                Add(() => events.UndoPostNotify += ContentChanged, () => events.UndoPostNotify -= ContentChanged);
                Add(() => events.RedoPostNotify += ContentChanged, () => events.RedoPostNotify -= ContentChanged);
                Add(() => events.ChangeCustomPropertyNotify += PropertyChanged, () => events.ChangeCustomPropertyNotify -= PropertyChanged);
                Add(() => events.AddCustomPropertyNotify += PropertyAddedOrDeleted, () => events.AddCustomPropertyNotify -= PropertyAddedOrDeleted);
                Add(() => events.DeleteCustomPropertyNotify += PropertyAddedOrDeleted, () => events.DeleteCustomPropertyNotify -= PropertyAddedOrDeleted);
                Add(() => events.RenameItemNotify += ItemRenamed, () => events.RenameItemNotify -= ItemRenamed);
                Add(() => events.AddItemNotify += ItemAddedOrDeleted, () => events.AddItemNotify -= ItemAddedOrDeleted);
                Add(() => events.DeleteItemNotify += ItemAddedOrDeleted, () => events.DeleteItemNotify -= ItemAddedOrDeleted);
                Add(() => events.FileSavePostNotify += Saved, () => events.FileSavePostNotify -= Saved);
                Add(() => events.NewSelectionNotify += Changed, () => events.NewSelectionNotify -= Changed);
                Add(() => events.DestroyNotify2 += Destroyed, () => events.DestroyNotify2 -= Destroyed);
                break;
            case swDocumentTypes_e.swDocASSEMBLY when model is DAssemblyDocEvents_Event events:
                Add(() => events.ModifyNotify += Modified, () => events.ModifyNotify -= Modified);
                Add(() => events.DimensionChangeNotify += DimensionChanged, () => events.DimensionChangeNotify -= DimensionChanged);
                Add(() => events.ActiveConfigChangePostNotify += ConfigurationChanged, () => events.ActiveConfigChangePostNotify -= ConfigurationChanged);
                Add(() => events.UndoPostNotify += ContentChanged, () => events.UndoPostNotify -= ContentChanged);
                Add(() => events.RedoPostNotify += ContentChanged, () => events.RedoPostNotify -= ContentChanged);
                Add(() => events.ChangeCustomPropertyNotify += PropertyChanged, () => events.ChangeCustomPropertyNotify -= PropertyChanged);
                Add(() => events.AddCustomPropertyNotify += PropertyAddedOrDeleted, () => events.AddCustomPropertyNotify -= PropertyAddedOrDeleted);
                Add(() => events.DeleteCustomPropertyNotify += PropertyAddedOrDeleted, () => events.DeleteCustomPropertyNotify -= PropertyAddedOrDeleted);
                Add(() => events.RenameItemNotify += ItemRenamed, () => events.RenameItemNotify -= ItemRenamed);
                Add(() => events.AddItemNotify += ItemAddedOrDeleted, () => events.AddItemNotify -= ItemAddedOrDeleted);
                Add(() => events.DeleteItemNotify += ItemAddedOrDeleted, () => events.DeleteItemNotify -= ItemAddedOrDeleted);
                Add(() => events.FileSavePostNotify += Saved, () => events.FileSavePostNotify -= Saved);
                Add(() => events.NewSelectionNotify += Changed, () => events.NewSelectionNotify -= Changed);
                Add(() => events.DestroyNotify2 += Destroyed, () => events.DestroyNotify2 -= Destroyed);
                Add(() => events.ComponentConfigurationChangeNotify += ComponentConfigurationChanged, () => events.ComponentConfigurationChangeNotify -= ComponentConfigurationChanged);
                break;
            case swDocumentTypes_e.swDocDRAWING when model is DDrawingDocEvents_Event events:
                Add(() => events.ModifyNotify += Modified, () => events.ModifyNotify -= Modified);
                Add(() => events.DimensionChangeNotify += DimensionChanged, () => events.DimensionChangeNotify -= DimensionChanged);
                Add(() => events.ActiveConfigChangePostNotify += ConfigurationChanged, () => events.ActiveConfigChangePostNotify -= ConfigurationChanged);
                Add(() => events.UndoPostNotify += ContentChanged, () => events.UndoPostNotify -= ContentChanged);
                Add(() => events.RedoPostNotify += ContentChanged, () => events.RedoPostNotify -= ContentChanged);
                Add(() => events.ChangeCustomPropertyNotify += DrawingPropertyChanged, () => events.ChangeCustomPropertyNotify -= DrawingPropertyChanged);
                Add(() => events.AddCustomPropertyNotify += PropertyAddedOrDeleted, () => events.AddCustomPropertyNotify -= PropertyAddedOrDeleted);
                Add(() => events.DeleteCustomPropertyNotify += PropertyAddedOrDeleted, () => events.DeleteCustomPropertyNotify -= PropertyAddedOrDeleted);
                Add(() => events.RenameItemNotify += ItemRenamed, () => events.RenameItemNotify -= ItemRenamed);
                Add(() => events.AddItemNotify += ItemAddedOrDeleted, () => events.AddItemNotify -= ItemAddedOrDeleted);
                Add(() => events.DeleteItemNotify += ItemAddedOrDeleted, () => events.DeleteItemNotify -= ItemAddedOrDeleted);
                Add(() => events.FileSavePostNotify += Saved, () => events.FileSavePostNotify -= Saved);
                Add(() => events.NewSelectionNotify += Changed, () => events.NewSelectionNotify -= Changed);
                Add(() => events.DestroyNotify2 += Destroyed, () => events.DestroyNotify2 -= Destroyed);
                break;
            default:
                throw new InvalidOperationException($"Event observation is unavailable for '{identity.Title}'.");
        }

        if (trackPartUi && kind == swDocumentTypes_e.swDocPART && model is PartDoc part)
        {
            var observer = new PartUiObservation(app, part);
            _detach.Add(observer.Dispose);
            _parts.Add(identity.Identity, observer);
        }

        int Attributed(ReadNoticeKind kind) => Record(new(identity.Identity, key, kind));
        int Modified() => Attributed(ReadNoticeKind.Modified);
        int ContentChanged() => Attributed(ReadNoticeKind.Content);
        int ConfigurationChanged() => Attributed(ReadNoticeKind.Configuration);
        int DimensionChanged(object _) => ContentChanged();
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

    private void Add(Action attach, Action detach)
    {
        attach();
        _detach.Add(detach);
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
