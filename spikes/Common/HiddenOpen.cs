using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes;

/// <summary>
/// An open as SW File Manager's HiddenDoc makes it: every document type hidden (<c>DocumentVisible(false)</c>),
/// <c>OpenDoc6</c> silent and read-only, visibility given back, all in one STA work item so no window is left for
/// anyone else's open to fall into. Each type's restore is tried on its own and read back; if any failed, it is retried
/// (<see cref="Restore.Require"/>: loud, and <see cref="RestoreFailedException"/> ends the run if it never comes back)
/// before an exception from the open itself is rethrown, unmasked.
/// The document stays open; the pointer is released.
/// </summary>
public static class HiddenOpen
{
    private const string What = "document visibility";
    private const string Consequence = "files opened in it may open INVISIBLY.";

    /// <summary>What <see cref="OnSta"/> did: the open (null if it threw), the values to give back, the types whose
    /// restore failed, and the open's exception.</summary>
    public sealed record Outcome(OpenResult? Result, IReadOnlyDictionary<int, bool> Before, IReadOnlyList<string> RestoreFailures, Exception? Error);

    /// <summary>The hidden open from start to end: <see cref="OnSta"/>, then <see cref="Settle"/>.</summary>
    public static async Task<OpenResult> Run(SwSession session, JsonLog log, string path, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var outcome = await session.Run(app => OnSta(app, path)).WaitAsync(timeout, ct).ConfigureAwait(false);
        return await Settle(session, log, path, outcome).ConfigureAwait(false);
    }

    /// <summary>
    /// The open itself, for a caller already on the STA that does more in the same work item (read the document, close
    /// it). Never throws once it has hidden anything: failures are in the <see cref="Outcome"/>, which the caller must
    /// pass to <see cref="Settle"/> after the work item.
    /// </summary>
    public static Outcome OnSta(ISldWorks app, string path)
    {
        ArgumentNullException.ThrowIfNull(app);
        var before = Snap.DocTypes.ToDictionary(t => t.Type, t => app.GetDocumentVisible(t.Type)); // nothing changed yet if this throws
        OpenResult? result = null;
        Exception? error = null;
        PendingRestore.Begin(app.GetProcessID(), What, Consequence);
        try
        {
            foreach (var (_, type) in Snap.DocTypes) app.DocumentVisible(false, type);
            result = Docs.Open(app, path, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
        }
        catch (Exception ex)
        {
            error = ex;
        }
        var failures = new List<string>();
        foreach (var (type, visible) in before)
        {
            try
            {
                app.DocumentVisible(visible, type);
                if (app.GetDocumentVisible(type) != visible) failures.Add($"type {type}: set back, but reads {!visible}");
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException)
            {
                failures.Add($"type {type}: 0x{ex.HResult:X8} {ex.Message}");
            }
        }
        if (failures.Count == 0) PendingRestore.End(What);
        return new Outcome(result, before, failures, error);
    }

    /// <summary>Retries a failed restore (loud if it never succeeds), then rethrows the open's own exception, if any.</summary>
    public static async Task<OpenResult> Settle(SwSession session, JsonLog log, string path, Outcome outcome)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.RestoreFailures.Count > 0)
        {
            log.Event("hiddenOpen.restoreFailed", new { path, failures = outcome.RestoreFailures });
            // Throws RestoreFailedException (after the loud warning) if visibility does not come back: the run stops.
            try
            {
                await Restore.Require(session, log, What, Consequence, app =>
                {
                    foreach (var (type, visible) in outcome.Before)
                    {
                        app.DocumentVisible(visible, type);
                        if (app.GetDocumentVisible(type) != visible) throw new InvalidOperationException($"DocumentVisible({type}) did not take.");
                    }
                }).ConfigureAwait(false);
            }
            finally
            {
                PendingRestore.End(What); // back, or warned about loudly
            }
        }
        if (outcome.Error is not null) ExceptionDispatchInfo.Throw(outcome.Error);
        return outcome.Result!;
    }
}
