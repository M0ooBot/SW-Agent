using SolidWorks.Interop.sldworks;

namespace SwAgent.Host.Documents;

/// <summary>
/// Part and application event counters for a bounded STA observation. Callbacks collect evidence
/// only. They never call SolidWorks, even when COM delivers them reentrantly.
/// </summary>
internal sealed class PartUiObservation : IDisposable
{
    private readonly DSldWorksEvents_Event _app;
    private readonly DPartDocEvents_Event _part;
    private readonly object _gate = new();
    private long _sequence;
    private long _activation;
    private long _selection;
    private long _userSelection;
    private long _selectionNotices;
    private long _userSelectionNotices;

    internal PartUiObservation(ISldWorks app, PartDoc part)
    {
        _app = (DSldWorksEvents_Event)app;
        _part = (DPartDocEvents_Event)part;
        _app.ActiveDocChangeNotify += OnActivation;
        try
        {
            _part.NewSelectionNotify += OnSelection;
            try { _part.UserSelectionPostNotify += OnUserSelection; }
            catch
            {
                _part.NewSelectionNotify -= OnSelection;
                throw;
            }
        }
        catch
        {
            _app.ActiveDocChangeNotify -= OnActivation;
            throw;
        }
    }

    internal readonly record struct Sample(long Activation, long Selection, long UserSelection,
        long SelectionNotices, long UserSelectionNotices)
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
            return new(_activation, _selection, _userSelection, _selectionNotices, _userSelectionNotices);
    }

    private int OnActivation() => Record(ref _activation);
    private int OnSelection() => RecordSelection(ref _selection, ref _selectionNotices);
    private int OnUserSelection() => RecordSelection(ref _userSelection, ref _userSelectionNotices);

    private int Record(ref long signal)
    {
        lock (_gate)
            signal = ++_sequence;
        return 0;
    }

    private int RecordSelection(ref long signal, ref long notices)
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
        try { _part.UserSelectionPostNotify -= OnUserSelection; }
        finally
        {
            try { _part.NewSelectionNotify -= OnSelection; }
            finally { _app.ActiveDocChangeNotify -= OnActivation; }
        }
    }
}
