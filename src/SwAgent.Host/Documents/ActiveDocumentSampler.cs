using SolidWorks.Interop.sldworks;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Documents;

/// <summary>
/// Where no application event sink may be advised (<see cref="Interop.SolidWorksEvents.ApplicationSinkAllowed"/>), the switches of
/// the active document are counted by looking: each <see cref="Poll"/> compares the active document with the one seen before.
/// A switch away and back between two polls goes unnoticed. Worker STA only.
/// </summary>
internal sealed class ActiveDocumentSampler : IDisposable
{
    private readonly ISldWorks _app;
    private readonly UiDocumentScope _scope = new();
    private Guid? _active;
    private long _switches;

    internal ActiveDocumentSampler(ISldWorks app)
    {
        _app = app;
        _active = Active();
    }

    /// <summary>How many times a poll found another active document than the poll before it.</summary>
    internal long Poll()
    {
        var active = Active();
        if (active != _active)
        {
            _active = active;
            _switches++;
        }
        return _switches;
    }

    /// <summary>The open documents, identified as this sampler identifies the active one.</summary>
    internal UiDocument[] Inventory() => _scope.Inventory(_app);

    private Guid? Active()
    {
        using var reads = JobCommandScope.Reads();
        return _scope.Active(_app)?.Identity;
    }

    public void Dispose() => _scope.Dispose();
}
