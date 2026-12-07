using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// An open window as a cleanup close sees it (#66). <paramref name="PendingRebuild"/>: SolidWorks would rebuild something if a close
/// activated it, because it or an open document it could depend on waits for a rebuild. <paramref name="Landable"/>: it may take the
/// focus instead: a visible part with nothing pending, no external references and an activation name no other open document shares.
/// Assemblies and drawings are never landings until one is probed live.
/// </summary>
internal sealed record CloseWindow(string DocumentRef, string Title, bool Visible, bool PendingRebuild, bool Landable);

/// <summary>How one artifact closes without SolidWorks rebuilding another open document (#66).</summary>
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
    /// a close is steered onto a landing whenever another visible window waits for a rebuild: the active document when it can be (the
    /// user keeps their window), otherwise a window this cleanup keeps open, then a later artifact.
    /// </summary>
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
            return new CloseRoute.Refused($"'{artifact.Title}' and {names} have changes SolidWorks has not rebuilt yet, so closing " +
                $"'{artifact.Title}' would rebuild one of them.");
        var landings = others.Where(window => window.Landable)
            .OrderBy(window => window.DocumentRef == activeRef ? 0 : laterArtifacts.Contains(window.DocumentRef) ? 2 : 1)
            .ToArray();
        return landings.Length != 0 ? new CloseRoute.Steered(landings[0]) : new CloseRoute.Refused(
            $"Closing '{artifact.Title}' would make SolidWorks activate and rebuild {names}, which " +
            (pending.Length == 1 ? "has" : "have") + " changes it has not rebuilt yet, and no open part without pending changes or " +
            "external references can take the focus instead.");
    }

    /// <summary>Refuses a cleanup before it closes anything when a close in its order could only rebuild another open document.</summary>
    /// <exception cref="IOException">A close would rebuild a document that waits for a rebuild (<see cref="SafetyRules.FloorCleanupRebuildsBystander"/>).</exception>
    internal static void RequireClosableWithoutRebuild(IReadOnlyList<CloseWindow> windows, string? activeRef, IReadOnlyList<string> order)
    {
        var open = windows.ToList();
        for (var index = 0; index < order.Count; index++)
        {
            var route = PlanClose(open, activeRef, order[index], [.. order.Skip(index + 1)]);
            if (route is CloseRoute.Refused refused)
                throw RebuildRefusal(refused.Reason + " Nothing was closed.");
            activeRef = route is CloseRoute.Steered steered ? steered.Landing.DocumentRef : null;
            open.RemoveAll(window => window.DocumentRef == order[index]);
        }
    }

    internal static IOException RebuildRefusal(string message) =>
        SafetyRules.Attach(new IOException(message), SafetyRules.FloorCleanupRebuildsBystander);

    /// <summary>
    /// Every open window with what a close needs to know. A document counts as pending when it, or an open document it could depend on
    /// (<paramref name="references"/>, hidden ones included, followed to the end), waits for a rebuild; a document the map did not
    /// read counts as pending once anything is.
    /// </summary>
    internal static CloseWindow[] ReadCloseWindows(ISldWorks app, IncomingReferenceMap references)
    {
        var candidates = FindOpen(app);
        try
        {
            var rows = candidates.Select(candidate => (candidate.State, OwnPending: NeedsRebuild(candidate.Model),
                External: candidate.State.Type == (int)swDocumentTypes_e.swDocPART ? ExternalReferences(candidate.Model) : -1)).ToArray();
            var pending = PendingClosure([.. rows.Select(row => row.State.DocumentRef)],
                rows.Where(row => row.OwnPending).Select(row => row.State.DocumentRef), references.CouldDependOn);
            return [.. rows.Select(row => new CloseWindow(row.State.DocumentRef, row.State.Title, row.State.Visible,
                pending.Contains(row.State.DocumentRef),
                row.State.Visible && row.External == 0 && !pending.Contains(row.State.DocumentRef) &&
                rows.Count(other => UiCleanup.MatchesActivationName(row.State.Title, new(other.State.Path, other.State.Title, Guid.Empty))) == 1))];
        }
        finally
        {
            foreach (var candidate in candidates)
                ComObjects.Release(candidate.Model);
        }
    }

    /// <summary>
    /// The documents a close must not activate: those that wait for a rebuild themselves and every one that could depend on one of
    /// them, followed to the end. <paramref name="couldDependOn"/> answers null for a pair it cannot tell, which counts as depending.
    /// </summary>
    internal static HashSet<string> PendingClosure(IReadOnlyList<string> documents, IEnumerable<string> ownPending,
        Func<string, string, bool?> couldDependOn)
    {
        var pending = ownPending.ToHashSet(StringComparer.Ordinal);
        for (var grew = pending.Count != 0; grew;)
        {
            grew = false;
            foreach (var document in documents.Where(document => !pending.Contains(document)).ToArray())
            {
                if (pending.Any(target => couldDependOn(document, target) != false))
                    grew = pending.Add(document) || grew;
            }
        }
        return pending;
    }

    internal static string? ActiveDocumentRef(ISldWorks app)
    {
        var active = app.ActiveDoc;
        try { return active is ModelDoc2 model ? Observe(app, model).DocumentRef : null; }
        finally { ComObjects.Release(active); }
    }

    private static bool NeedsRebuild(ModelDoc2 model)
    {
        var extension = model.Extension;
        try { return extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt; }
        finally { ComObjects.Release(extension); }
    }

    private static int ExternalReferences(ModelDoc2 model)
    {
        var extension = model.Extension;
        try { return extension.ListExternalFileReferencesCount(); }
        finally { ComObjects.Release(extension); }
    }

    /// <summary>
    /// One artifact's close, steered when another window waits for a rebuild (#66). <see cref="Prepare"/> runs before the close's final
    /// hold and mutation checks; <see cref="Close"/> after them.
    /// </summary>
    internal sealed class CloseSteer
    {
        private readonly ISldWorks _app;
        private readonly AgentDocumentState _document;
        private readonly CloseRoute _route;
        private readonly string? _originalActive;
        private readonly CloseWindow? _original;
        private readonly Action<JobFinding>? _report;
        private bool _activated;
        private bool _closed;

        private CloseSteer(ISldWorks app, AgentDocumentState document, CloseRoute route, string? originalActive, CloseWindow? original,
            Action<JobFinding>? report)
        {
            _app = app;
            _document = document;
            _route = route;
            _originalActive = originalActive;
            _original = original;
            _report = report;
        }

        /// <summary>Plans the close and, when steered, activates the landing and the artifact without changing any open document.</summary>
        /// <param name="app">SolidWorks.</param>
        /// <param name="document">The artifact, as its final checks will compare it.</param>
        /// <param name="laterArtifacts">Artifacts this cleanup closes after it.</param>
        /// <param name="references">The open documents' references, read once for the pass.</param>
        /// <param name="expected">The open inventory before the close; the activations must leave it as it is.</param>
        /// <param name="busy">SolidWorks' running command or modal window, if any (<see cref="InteractivePrecheck.FindBusy"/>).</param>
        /// <param name="report">Receives a finding when the user's window cannot keep the focus.</param>
        internal static CloseSteer Prepare(ISldWorks app, AgentDocumentState document, IReadOnlyCollection<string> laterArtifacts,
            IncomingReferenceMap references, IReadOnlySet<AgentDocumentState> expected, Func<string?>? busy, Action<JobFinding>? report)
        {
            var windows = ReadCloseWindows(app, references);
            var active = ActiveDocumentRef(app);
            var route = PlanClose(windows, active, document.DocumentRef, laterArtifacts);
            var steer = new CloseSteer(app, document, route, active, windows.FirstOrDefault(window => window.DocumentRef == active), report);
            if (route is CloseRoute.Refused refused)
                throw RebuildRefusal(refused.Reason + " Remaining artifacts were kept.");
            if (route is not CloseRoute.Steered steered)
                return steer;
            if (busy?.Invoke() is { } command)
                throw new IOException($"SolidWorks is busy ({command}), so '{document.Title}' was not brought forward to close. Remaining artifacts were kept.");
            try
            {
                if (active != steered.Landing.DocumentRef)
                {
                    steer._activated = true;
                    Activate(app, steered.Landing.Title, steered.Landing.DocumentRef);
                }
                steer._activated = true;
                Activate(app, document.Title, document.DocumentRef);
                var after = ReadCloseWindows(app, references);
                if (!expected.SetEquals(Inventory(app)) || !PendingSet(after).SetEquals(PendingSet(windows)))
                    throw new IOException($"An open document changed while '{document.Title}' was brought forward to close. Remaining artifacts were kept.");
            }
            catch
            {
                steer.Restore();
                throw;
            }
            if (steer._original is { PendingRebuild: true } waiting && waiting.DocumentRef != document.DocumentRef)
                report?.Invoke(new("cleanupFocusMoved", waiting.Title,
                    $"'{waiting.Title}' waits for a rebuild, so the cleanup left '{steered.Landing.Title}' active instead of activating it again."));
            return steer;
        }

        /// <summary>Closes the artifact; a steered close then checks that SolidWorks returned to the landing.</summary>
        internal void Close(Action beginClose)
        {
            beginClose();
            _closed = true;
            _app.CloseDoc(_document.Title);
            if (_route is CloseRoute.Steered steered && ActiveDocumentRef(_app) != steered.Landing.DocumentRef)
                _report?.Invoke(new("cleanupFocusMoved", steered.Landing.Title,
                    $"SolidWorks did not return to '{steered.Landing.Title}' after closing '{_document.Title}'."));
        }

        /// <summary>After a failure before the close, activates the user's window again when that rebuilds nothing.</summary>
        internal void Restore()
        {
            if (!_activated || _closed || _originalActive is null)
                return;
#pragma warning disable CA1031 // Best effort while a close failure unwinds: the failure stays the one reported.
            try
            {
                if (ActiveDocumentRef(_app) == _originalActive)
                    return;
                if (_original is { PendingRebuild: false, Visible: true })
                {
                    Activate(_app, _original.Title, _original.DocumentRef);
                    return;
                }
            }
            catch (Exception) { }
#pragma warning restore CA1031
            _report?.Invoke(new("cleanupFocusMoved", _original?.Title ?? _originalActive,
                $"The cleanup stopped after bringing '{_document.Title}' forward and could not activate the previously active window again."));
        }

        private static HashSet<string> PendingSet(IEnumerable<CloseWindow> windows) =>
            windows.Where(window => window.PendingRebuild).Select(window => window.DocumentRef).ToHashSet(StringComparer.Ordinal);

        private static void Activate(ISldWorks app, string title, string documentRef)
        {
            var errors = 0;
            var activated = app.ActivateDoc3(title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
            ComObjects.Release(activated);
            if (errors != 0 || ActiveDocumentRef(app) != documentRef)
                throw new IOException($"SolidWorks did not activate exactly '{title}' (errors {errors}). Remaining artifacts were kept.");
        }
    }
}
