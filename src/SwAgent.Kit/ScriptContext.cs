using SolidWorks.Interop.sldworks;

namespace SwAgent;

/// <summary>
/// What a packaged script or a snippet gets as <c>ctx</c> (DESIGN.md §11.2): the SolidWorks
/// connection, its parameters, dry-run and cancellation, and the calls that report progress and
/// per-file results. Scripts never attach to or launch SolidWorks; they use <see cref="Sw"/>.
/// </summary>
/// <remarks>Phase A publishes this type in the v0 Kit reference assembly; the worker that runs scripts arrives in a later phase.</remarks>
public sealed class ScriptContext
{
    private readonly IScriptReporter _reporter;

    internal ScriptContext(
        ISldWorks sw,
        ScriptParams parameters,
        bool dryRun,
        ModelDoc2? document,
        IScriptReporter reporter,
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
    }

    /// <summary>The worker's SolidWorks connection. Raw API calls need Windows paths.</summary>
    public ISldWorks Sw { get; }

    /// <summary>The script's parameters; paths arrive as Windows paths.</summary>
    public ScriptParams Params { get; }

    /// <summary>When true, write nothing: log what would happen.</summary>
    public bool DryRun { get; }

    /// <summary>For a script declaring <c>newDocument</c>: the document the worker created for the call; otherwise null.</summary>
    public ModelDoc2? Document { get; }

    /// <summary>
    /// Set by <c>sw_cancel</c>. <see cref="Kit"/> functions throw <see cref="OperationCanceledException"/>
    /// once it is set; <see cref="Log"/> never does. Check it between items and stop cleanly.
    /// </summary>
    public CancellationToken Cancel { get; }

    /// <summary>A progress line: to the report, to MCP progress and to <c>sw_change</c>. Never throws.</summary>
    /// <param name="line">The line.</param>
    public void Log(string line) => _reporter.Log(line);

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
