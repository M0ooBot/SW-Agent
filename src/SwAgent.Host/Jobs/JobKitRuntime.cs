using SolidWorks.Interop.sldworks;
using SwAgent.Host.Documents;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The <see cref="IKitRuntime"/> of one job (SPEC/01 §3, §8.1): the attached SolidWorks, the job's
/// cancellation and caller, and hidden opens through <see cref="HiddenDoc{TDoc}"/> with the journal.
/// Installed on the STA thread for the job's duration through <c>KitRuntime.Install</c>, which only
/// SwAgent.Host can reach; queries cannot.
/// </summary>
internal sealed class JobKitRuntime : IKitRuntime
{
    private readonly Func<ISldWorks> _app;
    private readonly Func<ISldWorks, HiddenDoc<ModelDoc2>> _hiddenDoc;

    /// <summary>Creates the runtime.</summary>
    /// <param name="app">The attached SolidWorks, read when Kit first asks for it.</param>
    /// <param name="caller">The job's caller.</param>
    /// <param name="hiddenDoc">Makes the hidden-open helper for the attached SolidWorks.</param>
    /// <param name="cancel">The job's cancellation, set by <c>sw_cancel</c>.</param>
    public JobKitRuntime(Func<ISldWorks> app, CallerContext caller, Func<ISldWorks, HiddenDoc<ModelDoc2>> hiddenDoc, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(hiddenDoc);
        _app = app;
        _hiddenDoc = hiddenDoc;
        Cancel = cancel;
        Caller = caller;
    }

    /// <inheritdoc/>
    public ISldWorks App => _app();

    /// <inheritdoc/>
    public CancellationToken Cancel { get; }

    /// <inheritdoc/>
    public CallerContext Caller { get; }

    /// <inheritdoc/>
    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(read);
        return _hiddenDoc(App).With(path.WindowsPath, read, Cancel);
    }
}
