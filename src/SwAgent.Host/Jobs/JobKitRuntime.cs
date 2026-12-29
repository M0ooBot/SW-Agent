using System.Diagnostics.CodeAnalysis;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Safety;
using SwHiddenOpen;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The <see cref="IKitRuntime"/> of one job (SPEC/01 §3, §8.1): the attached SolidWorks, the job's
/// cancellation and caller, and hidden opens through <see cref="HiddenDoc{TDoc}"/> with the journal.
/// Installed on the STA thread for the job's duration through <c>KitRuntime.Install</c>, which only
/// SwAgent.Host can reach; queries cannot.
/// </summary>
internal sealed class JobKitRuntime : IKitRuntime, IKitWalkHolder
{
    public IKitWalkHold? HoldWalk() => KitWalkHold.Take();

    private readonly Func<ISldWorks> _app;
    private readonly Func<ISldWorks, HiddenDoc<ModelDoc2>> _hiddenDoc;
    private readonly CheapReadStamp? _stamp;

    /// <summary>Creates the runtime.</summary>
    /// <param name="app">The attached SolidWorks, read when Kit first asks for it.</param>
    /// <param name="caller">The job's caller.</param>
    /// <param name="hiddenDoc">Makes the hidden-open helper for the attached SolidWorks.</param>
    /// <param name="cancel">The job's cancellation, set by <c>sw_cancel</c>.</param>
    /// <param name="stamp">Optional session observation for ordinary Kit reads.</param>
    public JobKitRuntime(Func<ISldWorks> app, CallerContext caller, Func<ISldWorks, HiddenDoc<ModelDoc2>> hiddenDoc, CancellationToken cancel,
        CheapReadStamp? stamp = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(hiddenDoc);
        _app = app;
        _hiddenDoc = hiddenDoc;
        _stamp = stamp;
        Cancel = cancel;
        Caller = caller;
    }

    /// <inheritdoc/>
    public ISldWorks App
    {
        get
        {
            var app = _app();
            _stamp?.Begin();
            return app;
        }
    }

    /// <summary>The disconnect the read stamp met, if any: whether it lost SolidWorks is the job runner's question.</summary>
    internal Exception? ReadVerificationDisconnect => _stamp?.Disconnect;

    internal void VerifyRead(bool workSucceeded)
    {
        _stamp?.Verify(workSucceeded && !Cancel.IsCancellationRequested, Cancel);
        if (workSucceeded)
            Cancel.ThrowIfCancellationRequested();
    }

    /// <inheritdoc/>
    public CancellationToken Cancel { get; }

    /// <inheritdoc/>
    public CallerContext Caller { get; }

    /// <inheritdoc/>
    /// <remarks>
    /// Refuses a document on the WSL file system again before anything is asked of SolidWorks: Kit's
    /// path resolution refuses it first, and this is the backstop for any path that reaches a hidden
    /// open another way (DESIGN.md §9).
    /// </remarks>
    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(read);
        KitPaths.RequireNotOnWslFileSystem(path, Caller);
        try { return _hiddenDoc(App).With(path.WindowsPath, read, Cancel); }
        catch (HiddenOpenBusyException loaded) when (loaded.LoadedInvisibly)
        {
            // Kit.Read's hidden open is the read path (SPEC/11 §4.1).
            SafetyRules.Attach(loaded, SafetyRules.ScopeReadLoadedInvisibly);
            throw;
        }
    }

    /// <summary>
    /// An observed read's hidden open (SPEC/11 §6.1 item 3): as <see cref="WithHidden{T}"/>, except that dependencies already loaded,
    /// visible or not, stay as their owners left them instead of refusing the open, and a target or dependency an open assembly holds
    /// lightweight refuses the open before it happens.
    /// </summary>
    /// <typeparam name="T">Plain result data.</typeparam>
    /// <param name="path">The closed document.</param>
    /// <param name="read">The work on the open document.</param>
    /// <returns>What <paramref name="read"/> returned.</returns>
    internal T WithHiddenRetainingLoaded<T>(SwPath path, Func<ModelDoc2, T> read)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(read);
        KitPaths.RequireNotOnWslFileSystem(path, Caller);
        try { return _hiddenDoc(App).With(path.WindowsPath, read, Cancel, retainLoadedDependencies: true, refuseLightweightDependencies: true); }
        catch (LightweightComponentException lightweight)
        {
            SafetyRules.Attach(lightweight, SafetyRules.ScopeReadLightweight);
            throw;
        }
        catch (HiddenOpenBusyException loaded) when (loaded.LoadedInvisibly)
        {
            SafetyRules.Attach(loaded, SafetyRules.ScopeReadLoadedInvisibly);
            throw;
        }
    }

    /// <summary>Holds the shared hidden-open claim on a loaded document while <paramref name="work"/> reads it in place.</summary>
    /// <typeparam name="T">Plain result data.</typeparam>
    /// <param name="path">The loaded document's Windows path.</param>
    /// <param name="work">The in-place read.</param>
    /// <returns>What <paramref name="work"/> returned.</returns>
    internal T WithClaim<T>(string path, Func<T> work) => _hiddenDoc(App).WithClaim(path, work, Cancel);

    /// <inheritdoc/>
    public bool TryWithLoadedComponent<T>(SwPath path, Func<ModelDoc2, T> read, [MaybeNullWhen(false)] out T result)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(read);
        KitPaths.RequireNotOnWslFileSystem(path, Caller);
        return _hiddenDoc(App).TryWithLoadedComponent(path, read, Cancel, out result);
    }
}
