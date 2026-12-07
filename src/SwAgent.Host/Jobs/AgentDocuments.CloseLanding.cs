using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>An open window as a cleanup close sees it: whether SolidWorks would rebuild it if a close activated it (#66).</summary>
internal sealed record CloseWindow(string DocumentRef, string Title, string Path, bool Visible, bool PendingRebuild);

/// <summary>How one artifact closes without SolidWorks rebuilding another open part (#66).</summary>
internal abstract record CloseRoute
{
    private CloseRoute() { }

    /// <summary>No other visible window waits for a rebuild: <c>CloseDoc</c> as it is, whichever window SolidWorks activates.</summary>
    internal sealed record Direct : CloseRoute;

    /// <summary>Activate <paramref name="Landing"/> (unless it is active), then the artifact, then close it: SolidWorks returns to the
    /// landing, which has nothing to rebuild.</summary>
    internal sealed record Steered(CloseWindow Landing) : CloseRoute;

    /// <summary>Every way to close it would activate and rebuild a window that waits for a rebuild.</summary>
    internal sealed record Refused(string Reason) : CloseRoute;
}

internal static partial class AgentDocuments
{
    /// <summary>
    /// Closing a document makes SolidWorks activate another window: the one below the closed one in z-order, or the previously active
    /// one when the closed one was activated just before. Activating a part with a pending rebuild rebuilds it, even through
    /// <c>ActivateDoc3</c> with <c>swDontRebuildActiveDoc</c>, and <c>swRebuildOnActivation</c> does not stop it (2026 SP1.1, #66). So
    /// a close is steered onto a window with nothing to rebuild whenever another visible window waits for one: the active document
    /// when it can be (the user keeps their window), otherwise another visible window, preferring documents this cleanup keeps open.
    /// </summary>
    /// <param name="windows">The open windows.</param>
    /// <param name="activeRef">The active document, or null.</param>
    /// <param name="artifactRef">The artifact to close.</param>
    /// <param name="laterArtifacts">Artifacts this cleanup closes after it.</param>
    /// <returns>The route.</returns>
    internal static CloseRoute PlanClose(IReadOnlyList<CloseWindow> windows, string? activeRef, string artifactRef,
        IReadOnlyCollection<string> laterArtifacts)
    {
        var artifact = windows.Single(window => window.DocumentRef == artifactRef);
        var others = windows.Where(window => window.Visible && window.DocumentRef != artifactRef).ToArray();
        var pending = others.Where(window => window.PendingRebuild).ToArray();
        if (pending.Length == 0)
            return new CloseRoute.Direct();
        var names = string.Join(", ", pending.Select(window => $"'{window.Title}'"));
        if (artifact.PendingRebuild)
            return new CloseRoute.Refused($"'{artifact.Title}' and {names} have changes SolidWorks has not rebuilt yet. Closing '{artifact.Title}' " +
                $"would activate and rebuild it or {names}.");
        // A landing is activated by its title, so it needs a title nothing else open shares.
        var landings = others.Where(window => !window.PendingRebuild && UniqueAlias(windows, window))
            .OrderBy(window => window.DocumentRef == activeRef ? 0 : laterArtifacts.Contains(window.DocumentRef) ? 2 : 1)
            .ToArray();
        return landings.Length != 0 ? new CloseRoute.Steered(landings[0]) : new CloseRoute.Refused(
            $"Closing '{artifact.Title}' would make SolidWorks activate and rebuild {names}, which " +
            (pending.Length == 1 ? "has" : "have") + " changes it has not rebuilt yet, and no other open window can take the focus instead.");
    }

    /// <summary>Refuses a cleanup before it closes anything when a close in its order could only rebuild another open part.</summary>
    /// <param name="windows">The open windows before the first close.</param>
    /// <param name="activeRef">The active document.</param>
    /// <param name="order">The artifacts, in close order.</param>
    /// <exception cref="IOException">A close would rebuild a part that waits for a rebuild.</exception>
    internal static void RequireClosableWithoutRebuild(IReadOnlyList<CloseWindow> windows, string? activeRef, IReadOnlyList<string> order)
    {
        var open = windows.ToList();
        for (var index = 0; index < order.Count; index++)
        {
            var route = PlanClose(open, activeRef, order[index], [.. order.Skip(index + 1)]);
            if (route is CloseRoute.Refused refused)
                throw new IOException(refused.Reason + " Rebuild or save it, then clean up again. Nothing was closed.");
            activeRef = route is CloseRoute.Steered steered ? steered.Landing.DocumentRef : null;
            open.RemoveAll(window => window.DocumentRef == order[index]);
        }
    }

    internal static CloseWindow[] ReadCloseWindows(ISldWorks app)
    {
        var candidates = FindOpen(app);
        try
        {
            return [.. candidates.Select(candidate => new CloseWindow(candidate.State.DocumentRef, candidate.State.Title,
                candidate.State.Path, candidate.State.Visible, candidate.State.Visible && NeedsRebuild(candidate.Model)))];
        }
        finally
        {
            foreach (var candidate in candidates)
                ComObjects.Release(candidate.Model);
        }
    }

    internal static string? ActiveDocumentRef(ISldWorks app)
    {
        var active = app.ActiveDoc;
        try { return active is ModelDoc2 model ? Observe(app, model).DocumentRef : null; }
        finally { ComObjects.Release(active); }
    }

    /// <summary>
    /// Closes an artifact the caller has just verified, by its route: steered closes activate the landing and the artifact first and
    /// require that the activations changed no open document. The open inventory is compared again after the close by the caller.
    /// </summary>
    internal static void CloseWithoutRebuild(ISldWorks app, AgentDocumentState document, IReadOnlySet<AgentDocumentState> expected,
        IReadOnlyCollection<string> laterArtifacts, Action beginClose)
    {
        var route = PlanClose(ReadCloseWindows(app), ActiveDocumentRef(app), document.DocumentRef, laterArtifacts);
        switch (route)
        {
            case CloseRoute.Refused refused:
                throw new IOException(refused.Reason + " Remaining artifacts were kept.");
            case CloseRoute.Steered steered:
                if (ActiveDocumentRef(app) != steered.Landing.DocumentRef)
                    Activate(app, steered.Landing.Title, steered.Landing.DocumentRef);
                Activate(app, document.Title, document.DocumentRef);
                if (!expected.SetEquals(Inventory(app)))
                    throw new IOException($"An open document changed while '{document.Title}' was brought forward to close. Remaining artifacts were kept.");
                break;
        }
        beginClose();
        app.CloseDoc(document.Title);
    }

    private static void Activate(ISldWorks app, string title, string documentRef)
    {
        var errors = 0;
        var activated = app.ActivateDoc3(title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
        ComObjects.Release(activated);
        if (ActiveDocumentRef(app) != documentRef)
            throw new IOException($"SolidWorks did not activate exactly '{title}' (errors {errors}). Remaining artifacts were kept.");
    }

    private static bool NeedsRebuild(ModelDoc2 model)
    {
        var extension = model.Extension;
        try { return extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt; }
        finally { ComObjects.Release(extension); }
    }

    private static bool UniqueAlias(IReadOnlyList<CloseWindow> windows, CloseWindow window)
    {
        var alias = System.IO.Path.GetFileNameWithoutExtension(window.Title);
        return !string.IsNullOrWhiteSpace(alias) && !windows.Any(other => other.DocumentRef != window.DocumentRef &&
            (StringComparer.OrdinalIgnoreCase.Equals(System.IO.Path.GetFileNameWithoutExtension(other.Title), alias) ||
             StringComparer.OrdinalIgnoreCase.Equals(System.IO.Path.GetFileNameWithoutExtension(other.Path), alias)));
    }
}
