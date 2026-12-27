using SolidWorks.Interop.sldworks;
using SwAgent.Host.Interop;

namespace SwAgent.Host.Documents;

/// <summary>
/// Part and application event counters for a bounded STA observation. Callbacks collect evidence
/// only. They never call SolidWorks, even when COM delivers them reentrantly.
/// </summary>
internal sealed class PartUiObservation : IDisposable
{
    private readonly IDisposable? _app;
    private readonly IDisposable _part;
    private readonly object _gate = new();
    private long _sequence;
    private long _activation;
    private long _activationNotices;
    private long _selection;
    private long _userSelection;
    private long _selectionNotices;
    private long _userSelectionNotices;

    /// <param name="app">SolidWorks, to count window switches; null for an owner that reads only the part's selections.</param>
    /// <param name="part">The part.</param>
    internal PartUiObservation(ISldWorks? app, PartDoc part)
    {
        // Through the worker's shared sinks (#51), with the part's other subscribers.
        _app = app is null ? null : SolidWorksEvents.Subscribe(app, typeof(DSldWorksEvents), [("ActiveDocChangeNotify", (Func<int>)OnActivation)]);
        try
        {
            _part = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
                [("NewSelectionNotify", (Func<int>)OnSelection), ("UserSelectionPostNotify", (Func<int>)OnUserSelection)]);
        }
        catch
        {
            _app?.Dispose();
            throw;
        }
    }

    internal readonly record struct Sample(long Activation, long Selection, long UserSelection,
        long SelectionNotices, long UserSelectionNotices, long ActivationNotices = 0)
    {
        // A generic notification after an interactive pick might represent a raw mutation.
        internal bool ShowsInteractivePickAfter(Sample checkpoint) =>
            UserSelection > checkpoint.UserSelection && UserSelection >= Selection;

        // Same-document window changes invalidate a checkpoint too.
        internal bool ShowsActiveTakeoverAfter(Sample checkpoint) =>
            ShowsInteractivePickAfter(checkpoint) && Activation > checkpoint.Activation && UserSelection > Activation;
    }

    internal Sample Read()
    {
        lock (_gate)
            return new(_activation, _selection, _userSelection, _selectionNotices, _userSelectionNotices, _activationNotices);
    }

    private int OnActivation() => Record(ref _activation, ref _activationNotices);
    private int OnSelection() => Record(ref _selection, ref _selectionNotices);
    private int OnUserSelection() => Record(ref _userSelection, ref _userSelectionNotices);

    private int Record(ref long signal, ref long notices)
    {
        lock (_gate)
        {
            signal = ++_sequence;
            notices++;
        }
        return 0;
    }

    public void Dispose()
    {
        try { _part.Dispose(); }
        finally { _app?.Dispose(); }
    }
}
