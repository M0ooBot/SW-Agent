using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes;

/// <summary>Thrown when a step that needs SolidWorks gives up because the instance went away or stopped answering.</summary>
public sealed class SolidWorksUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// The harness's rule for acting on documents (README "Safety rules"): a spike closes, saves or discards a document
/// only while <b>every</b> document open in its instance is provably its own (<see cref="OwnDocuments"/>); a foreign
/// document, or a list that cannot be read completely (unknown counts as foreign), stops the act and the user is asked
/// to save and close theirs (<see cref="SwSession.WaitUntilNoForeignDocuments"/>) before it is tried again. The check
/// and the act run in one STA work item, so nothing the API can see changes between them.
/// </summary>
public static class OwnOnly
{
    /// <summary>
    /// Runs <paramref name="act"/> on the session's STA once every open document is the harness's own. A call that
    /// does not return within <paramref name="timeout"/> (a SolidWorks stuck behind a box) throws
    /// <see cref="TimeoutException"/>; the spike then stops what it was doing and its final Stop asks the user.
    /// </summary>
    public static async Task<T> Run<T>(SwSession session, string context, Func<ISldWorks, T> act, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(act);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (done, result) = await session.Run(app =>
            {
                var snapshot = Snap.Of(app);
                var foreign = snapshot.Pid == session.Pid ? OwnDocuments.ForeignOrUnknown(snapshot) : null;
                return foreign is { Count: 0 } ? (true, act(app)) : (false, default(T)!);
            }).WaitAsync(timeout, ct).ConfigureAwait(false);
            if (done) return result;
            if (!await session.WaitUntilNoForeignDocuments(context).ConfigureAwait(false))
                throw new SolidWorksUnavailableException($"SolidWorks PID {session.Pid} exited while the spike waited ({context}).");
        }
    }

    /// <summary>
    /// For use inside <see cref="Run{T}"/> only: closes without saving every document of the harness's own whose file is
    /// under one of <paramref name="folders"/> (drawings, then assemblies, then parts, so nothing is held by a document
    /// still open), and returns what is still open there. Give every spelling of a folder SolidWorks may report (a
    /// <c>\\wsl$\</c> path and its <c>\\wsl.localhost\</c> twin, say), and every folder an open may have dragged files in from.
    /// </summary>
    public static IReadOnlyList<string> CloseUnder(ISldWorks app, params string[] folders)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(folders);
        var roots = folders.Select(f => Path.GetFullPath(f).TrimEnd('\\') + "\\").ToList();
        bool Mine(Snapshot s, DocState d) =>
            d.Path.Length > 0 && OwnDocuments.IsOwnIn(d, s.Pid)
            && roots.Any(r => Path.GetFullPath(d.Path).StartsWith(r, StringComparison.OrdinalIgnoreCase));

        foreach (var type in new[] { swDocumentTypes_e.swDocDRAWING, swDocumentTypes_e.swDocASSEMBLY, swDocumentTypes_e.swDocPART })
        {
            var now = Snap.Of(app);
            foreach (var d in now.Documents.Where(d => d.Type == (int)type && Mine(now, d)))
            {
                try { app.QuitDoc(d.Title); }
                catch (COMException) { /* reported below as still open */ }
            }
        }
        var after = Snap.Of(app);
        return after.Documents.Where(d => Mine(after, d)).Select(d => d.Title).ToList();
    }
}
