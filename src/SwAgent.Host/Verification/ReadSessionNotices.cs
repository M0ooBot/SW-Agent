using System.Collections.Concurrent;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Documents;
using System.Runtime.InteropServices;

namespace SwAgent.Host.Verification;

/// <summary>Epochs invalidate a live-state pass when SolidWorks delivers a notice during it.
/// A missing notice never substitutes for a required comparison.</summary>
internal sealed class ReadSessionNotices : IDisposable
{
    private readonly List<Action> _detach = [];
    private readonly Dictionary<Guid, PartUiObservation> _parts = [];
    private readonly ConcurrentQueue<string> _saves = new();
    private long _epoch;

    internal ReadSessionNotices(ISldWorks app)
    {
        var events = (DSldWorksEvents_Event)app;
        Add(() => events.ActiveDocChangeNotify += Changed, () => events.ActiveDocChangeNotify -= Changed);
        try { Add(() => events.FileOpenPostNotify += Opened, () => events.FileOpenPostNotify -= Opened); }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal long Epoch => Interlocked.Read(ref _epoch);
    internal string[] Saves => _saves.ToArray();

    internal PartUiObservation.Sample? PartSample(Guid identity) =>
        _parts.TryGetValue(identity, out var part) ? part.Read() : null;

    internal void Track(ISldWorks app, ModelDoc2 model, UiDocument identity)
    {
        switch (model)
        {
            case DPartDocEvents_Event events:
                Add(() => events.ModifyNotify += Changed, () => events.ModifyNotify -= Changed);
                Add(() => events.DimensionChangeNotify += DimensionChanged, () => events.DimensionChangeNotify -= DimensionChanged);
                Add(() => events.ActiveConfigChangePostNotify += Changed, () => events.ActiveConfigChangePostNotify -= Changed);
                Add(() => events.UndoPostNotify += Changed, () => events.UndoPostNotify -= Changed);
                Add(() => events.RedoPostNotify += Changed, () => events.RedoPostNotify -= Changed);
                Add(() => events.ChangeCustomPropertyNotify += PropertyChanged, () => events.ChangeCustomPropertyNotify -= PropertyChanged);
                Add(() => events.AddCustomPropertyNotify += PropertyChanged, () => events.AddCustomPropertyNotify -= PropertyChanged);
                Add(() => events.DeleteCustomPropertyNotify += PropertyChanged, () => events.DeleteCustomPropertyNotify -= PropertyChanged);
                Add(() => events.FileSavePostNotify += Saved, () => events.FileSavePostNotify -= Saved);
                Add(() => events.NewSelectionNotify += Changed, () => events.NewSelectionNotify -= Changed);
                Add(() => events.DestroyNotify2 += Destroyed, () => events.DestroyNotify2 -= Destroyed);
                break;
            case DAssemblyDocEvents_Event events:
                Add(() => events.ModifyNotify += Changed, () => events.ModifyNotify -= Changed);
                Add(() => events.DimensionChangeNotify += DimensionChanged, () => events.DimensionChangeNotify -= DimensionChanged);
                Add(() => events.ActiveConfigChangePostNotify += Changed, () => events.ActiveConfigChangePostNotify -= Changed);
                Add(() => events.UndoPostNotify += Changed, () => events.UndoPostNotify -= Changed);
                Add(() => events.RedoPostNotify += Changed, () => events.RedoPostNotify -= Changed);
                Add(() => events.ChangeCustomPropertyNotify += PropertyChanged, () => events.ChangeCustomPropertyNotify -= PropertyChanged);
                Add(() => events.AddCustomPropertyNotify += PropertyChanged, () => events.AddCustomPropertyNotify -= PropertyChanged);
                Add(() => events.DeleteCustomPropertyNotify += PropertyChanged, () => events.DeleteCustomPropertyNotify -= PropertyChanged);
                Add(() => events.FileSavePostNotify += Saved, () => events.FileSavePostNotify -= Saved);
                Add(() => events.NewSelectionNotify += Changed, () => events.NewSelectionNotify -= Changed);
                Add(() => events.DestroyNotify2 += Destroyed, () => events.DestroyNotify2 -= Destroyed);
                break;
            case DDrawingDocEvents_Event events:
                Add(() => events.ModifyNotify += Changed, () => events.ModifyNotify -= Changed);
                Add(() => events.DimensionChangeNotify += DimensionChanged, () => events.DimensionChangeNotify -= DimensionChanged);
                Add(() => events.ActiveConfigChangePostNotify += Changed, () => events.ActiveConfigChangePostNotify -= Changed);
                Add(() => events.UndoPostNotify += Changed, () => events.UndoPostNotify -= Changed);
                Add(() => events.RedoPostNotify += Changed, () => events.RedoPostNotify -= Changed);
                Add(() => events.ChangeCustomPropertyNotify += PropertyChanged, () => events.ChangeCustomPropertyNotify -= PropertyChanged);
                Add(() => events.AddCustomPropertyNotify += PropertyChanged, () => events.AddCustomPropertyNotify -= PropertyChanged);
                Add(() => events.DeleteCustomPropertyNotify += PropertyChanged, () => events.DeleteCustomPropertyNotify -= PropertyChanged);
                Add(() => events.FileSavePostNotify += Saved, () => events.FileSavePostNotify -= Saved);
                Add(() => events.NewSelectionNotify += Changed, () => events.NewSelectionNotify -= Changed);
                Add(() => events.DestroyNotify2 += Destroyed, () => events.DestroyNotify2 -= Destroyed);
                break;
            default:
                throw new InvalidOperationException($"Event observation is unavailable for '{identity.Title}'.");
        }

        if (model is PartDoc part)
        {
            var observer = new PartUiObservation(app, part);
            _detach.Add(observer.Dispose);
            _parts.Add(identity.Identity, observer);
        }

        int Saved(int _, string fileName)
        {
            _saves.Enqueue(string.IsNullOrEmpty(fileName)
                ? string.IsNullOrEmpty(identity.Path) ? "doc:" + identity.Title : identity.Path
                : fileName);
            return Changed();
        }
    }

    private void Add(Action attach, Action detach)
    {
        attach();
        _detach.Add(detach);
    }

    private int Destroyed(int _) => Changed();
    private int Opened(string _) => Changed();
    private int DimensionChanged(object _) => Changed();
    private int PropertyChanged(string _, string _configuration, string _value, int _type) => Changed();
    private int PropertyChanged(string _, string _configuration, string _oldValue, string _newValue, int _type) => Changed();
    private int Changed()
    {
        Interlocked.Increment(ref _epoch);
        return 0;
    }

    public void Dispose()
    {
        Exception? failure = null;
        for (var index = _detach.Count - 1; index >= 0; index--)
        {
            try { _detach[index](); }
            catch (Exception error) when (error is COMException or InvalidComObjectException)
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
