using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;

namespace SwAgent;

/// <summary>
/// What a packaged script or a snippet gets as <c>ctx</c> (DESIGN.md §11.2): the SolidWorks
/// connection, its parameters, dry-run and cancellation, and the calls that report progress and
/// per-file results. Use <see cref="Sw"/> for the attached instance and <see cref="Document"/>
/// for a document supplied by the write route. <see cref="SetResult"/> returns plain data
/// to the caller after verification. Classify documents with <c>IPartDoc</c>, <c>IAssemblyDoc</c> or
/// <c>IDrawingDoc</c>: a script that tests or casts against a COM event interface
/// (<c>DPartDocEvents_Event</c> and the other <c>*Events_Event</c>), or names one in <c>typeof</c>, is refused at
/// compile, because .NET answers that cast with <c>FindConnectionPoint</c>, which crashes SolidWorks when the
/// document does not raise those events (#51). Subscribe through the document's own type (<c>PartDoc</c>, ...).
/// In an unrestricted snippet (<c>sw_run_snippet</c> with <c>effects: "unrestricted"</c>: in Auto, or in Ask once the user allowed it), <see cref="Sw"/> is the
/// full <c>ISldWorks</c> with no allowlist, <see cref="Document"/> is the first declared target (or the active document when none
/// is declared), <see cref="Params"/> holds <c>targets</c> and <c>output</c> as resolved Windows paths, and <c>Kit.Read</c> works.
/// The Kit write boundaries work on the declared scope: <c>Kit.Docs.SaveNativePart</c> and <c>Kit.Docs.SaveOpenPart</c> save a
/// declared open target to its own path and check it, <c>Kit.Docs.Export</c> and <c>Kit.Docs.FirstSaveOpenPart</c> write a new file in
/// the declared output folder, and <c>Kit.Batch</c> rebuilds a declared target once. SW-Agent copies every unsaved document before
/// the snippet runs, refuses saves of unsaved documents that are not declared targets and save-as onto existing files that are not,
/// and reports what the snippet saved, closed, opened or dirtied. Nothing is restored automatically.
/// </summary>
public sealed class ScriptContext
{
    private readonly IScriptReporter _reporter;
    private readonly Func<object?, JsonNode?> _captureResult;
    private readonly int _ownerThread = System.Environment.CurrentManagedThreadId;
    private bool _resultAttempted;
    private bool _resultCaptured;
    private bool _resultRepeated;
    private JsonNode? _result;

    internal ScriptContext(
        ISldWorks sw,
        ScriptParams parameters,
        bool dryRun,
        ModelDoc2? document,
        IScriptReporter reporter,
        Func<object?, JsonNode?> captureResult,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(sw);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(reporter);
        Sw = sw;
        Params = parameters;
        DryRun = dryRun;
        Document = document;
        Cancel = cancel;
        _reporter = reporter;
        _captureResult = captureResult ?? throw new ArgumentNullException(nameof(captureResult));
    }

    /// <summary>
    /// The worker's SolidWorks connection. Raw API calls need Windows paths. In an unrestricted snippet it is the whole API: open,
    /// edit and save as needed, and declare every document the snippet saves in <c>targets</c>.
    /// </summary>
    public ISldWorks Sw { get; }

    /// <summary>Parameters from the snippet's <c>params</c> object or the packaged script's declared inputs. Paths arrive as Windows paths.</summary>
    public ScriptParams Params { get; }

    /// <summary>When true, write nothing: log what would happen.</summary>
    public bool DryRun { get; }

    /// <summary>
    /// The worker-created document or the negotiated route's exact live or private part.
    /// For isolated agent-v1 creation, this is the new part to edit. In a read-only snippet or packaged script with exactly one
    /// declared target it is that document, never the active one. In an unrestricted snippet it is the first declared target
    /// when that is open, or the active document when no target is declared. It is <see langword="null"/>
    /// when the route supplies no document.
    /// </summary>
    public ModelDoc2? Document { get; }

    /// <summary>
    /// Set by <c>sw_cancel</c>. <see cref="Kit"/> functions throw <see cref="OperationCanceledException"/>
    /// once it is set; <see cref="Log"/> never does. Check it between items and stop cleanly.
    /// </summary>
    public CancellationToken Cancel { get; }

    /// <summary>A progress line: to the report, to MCP progress and to <c>sw_change</c>. Never throws.</summary>
    /// <param name="line">The line.</param>
    public void Log(string line) => _reporter.Log(line);

    /// <summary>
    /// Sets the script's optional result once. The value is captured as plain JSON data on the
    /// calling thread, including materialization of collections. The worker can release it only
    /// after verification. <c>null</c> is a valid result.
    /// </summary>
    /// <param name="value">Plain JSON-compatible data such as numbers, strings, lists, dictionaries, or measurement records.</param>
    /// <exception cref="InvalidOperationException">Called off the script STA or called more than once.</exception>
    public void SetResult(object? value)
    {
        EnsureResultThread();
        if (_resultAttempted)
        {
            _resultRepeated = true;
            throw new InvalidOperationException("A script may call SetResult only once.");
        }

        _resultAttempted = true;
        _result = _captureResult(value);
        _resultCaptured = true;
        ValidateResult();
    }

    internal void ValidateResult()
    {
        if (_resultAttempted && (!_resultCaptured || _resultRepeated))
            throw new InvalidOperationException("The script's SetResult call was rejected.");
    }

    internal bool TryGetResult(out JsonNode? value)
    {
        ValidateResult();
        value = _result;
        return _resultAttempted;
    }

    private void EnsureResultThread()
    {
        if (System.Environment.CurrentManagedThreadId != _ownerThread || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("SetResult must be called on the script's STA thread.");
    }

    /// <summary>Reports a file the script created.</summary>
    /// <param name="path">The file's Windows path.</param>
    public void Wrote(string path) => _reporter.Wrote(path);

    /// <summary>Reports an existing file the script rewrote.</summary>
    /// <param name="path">The file's Windows path.</param>
    public void Modified(string path) => _reporter.Modified(path);

    /// <summary>Reports a file the script left alone, and why.</summary>
    /// <param name="path">The file's Windows path.</param>
    /// <param name="why">Why it was skipped.</param>
    public void Skipped(string path, string why) => _reporter.Skipped(path, why);

    /// <summary>Reports a file the script failed on, and the error.</summary>
    /// <param name="path">The file's Windows path.</param>
    /// <param name="error">What went wrong.</param>
    public void Failed(string path, string error) => _reporter.Failed(path, error);
}

/// <summary>
/// Where a <see cref="ScriptContext"/>'s reports go; implemented by the worker. Implementations
/// must not throw: <see cref="ScriptContext.Log"/> promises scripts it never does.
/// </summary>
internal interface IScriptReporter
{
    void Log(string line);

    void Wrote(string path);

    void Modified(string path);

    void Skipped(string path, string why);

    void Failed(string path, string error);
}
