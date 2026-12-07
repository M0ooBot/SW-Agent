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
/// Assemblies and drawings are never landings until one is probed live. <paramref name="UniqueName"/>: no other open document answers
/// to its activation name (the user's own window is activated again only then).
/// </summary>
internal sealed record CloseWindow(string DocumentRef, string Title, bool Visible, bool PendingRebuild, bool Landable,
    bool UniqueName = true);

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
                rows.Where(row => row.OwnPending).Select(row => row.State.DocumentRef), references.DependentsOf, references.DependsOnAnything);
            return [.. rows.Select(row =>
            {
                // Only visible windows are ever activated, so only they need the name check.
                var unique = row.State.Visible &&
                    rows.Count(other => UiCleanup.MatchesActivationName(row.State.Title, new(other.State.Path, other.State.Title, Guid.Empty))) == 1;
                var waiting = pending.Contains(row.State.DocumentRef);
                return new CloseWindow(row.State.DocumentRef, row.State.Title, row.State.Visible, waiting,
                    unique && row.External == 0 && !waiting, unique);
            })];
        }
        finally
        {
            foreach (var candidate in candidates)
                ComObjects.Release(candidate.Model);
        }
    }

    /// <summary>
    /// The documents a close must not activate: those that wait for a rebuild themselves and every one that could depend on one of
    /// them, followed to the end (a breadth-first search over the reverse reference edges). A document that could depend on anything
    /// (an unreadable reference, or one the references do not cover) is pending as soon as anything is.
    /// </summary>
    internal static HashSet<string> PendingClosure(IReadOnlyList<string> documents, IEnumerable<string> ownPending,
        Func<string, IReadOnlyCollection<string>> dependentsOf, Func<string, bool> dependsOnAnything)
    {
        var pending = ownPending.ToHashSet(StringComparer.Ordinal);
        if (pending.Count == 0)
            return pending;
        var queue = new Queue<string>(pending);
        foreach (var document in documents.Where(document => !pending.Contains(document) && dependsOnAnything(document)))
        {
            pending.Add(document);
            queue.Enqueue(document);
        }
        while (queue.TryDequeue(out var target))
        {
            foreach (var holder in dependentsOf(target))
            {
                if (pending.Add(holder))
                    queue.Enqueue(holder);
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
        // Only features that rebuild count: a frozen feature's pending rebuild is not done by an activation (or by Ctrl+B).
        try { return (extension.NeedsRebuild2 & (int)swModelRebuildStatus_e.swModelRebuildStatus_NonFrozenFeatureNeedsRebuild) != 0; }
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
        private readonly string? _originalTitle;
        private readonly IncomingReferenceMap _references;
        private readonly Func<string?>? _busy;
        private readonly Func<bool> _inputHeld;
        private readonly Action<JobFinding>? _report;
        private bool _activated;
        private bool _closed;

        private CloseSteer(ISldWorks app, AgentDocumentState document, CloseRoute route, string? originalActive, string? originalTitle,
            IncomingReferenceMap references, Func<string?>? busy, Func<bool> inputHeld, Action<JobFinding>? report)
        {
            _app = app;
            _document = document;
            _route = route;
            _originalActive = originalActive;
            _originalTitle = originalTitle;
            _references = references;
            _busy = busy;
            _inputHeld = inputHeld;
            _report = report;
        }

        /// <summary>Plans the close and, when steered, activates the landing and the artifact without changing any open document.</summary>
        /// <param name="app">SolidWorks.</param>
        /// <param name="document">The artifact, as its final checks will compare it.</param>
        /// <param name="laterArtifacts">Artifacts this cleanup closes after it.</param>
        /// <param name="references">The open documents' references, read once for the pass.</param>
        /// <param name="expected">The open inventory before the close; the activations must leave it as it is.</param>
        /// <param name="busy">SolidWorks' running command or modal window, if any (<see cref="InteractivePrecheck.FindBusy"/>).</param>
        /// <param name="requireHold">Throws when the user's input is no longer held; checked right before the activations.</param>
        /// <param name="inputHeld">Whether the user's input is still held; a focus restore never runs without it.</param>
        /// <param name="report">Receives a finding when the user's window cannot keep the focus.</param>
        internal static CloseSteer Prepare(ISldWorks app, AgentDocumentState document, IReadOnlyCollection<string> laterArtifacts,
            IncomingReferenceMap references, IReadOnlySet<AgentDocumentState> expected, Func<string?>? busy, Action? requireHold,
            Func<bool> inputHeld, Action<JobFinding>? report)
        {
            var windows = ReadCloseWindows(app, references);
            var active = ActiveDocumentRef(app);
            var route = PlanClose(windows, active, document.DocumentRef, laterArtifacts);
            var original = windows.FirstOrDefault(window => window.DocumentRef == active);
            var steer = new CloseSteer(app, document, route, active, original?.Title, references, busy, inputHeld, report);
            if (route is CloseRoute.Refused refused)
                throw RebuildRefusal(refused.Reason + " Remaining artifacts were kept.");
            if (route is not CloseRoute.Steered steered)
                return steer;
            if (busy?.Invoke() is { } command)
                throw new IOException($"SolidWorks is busy ({command}), so '{document.Title}' was not brought forward to close. Remaining artifacts were kept.");
            requireHold?.Invoke();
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
            // The user's window loses the focus for good whenever it is not the landing (and is not the artifact itself).
            if (original is not null && original.DocumentRef != document.DocumentRef && original.DocumentRef != steered.Landing.DocumentRef)
                report?.Invoke(new("cleanupFocusMoved", original.Title, original.PendingRebuild
                    ? $"'{original.Title}' waits for a rebuild, so the cleanup left '{steered.Landing.Title}' active instead of activating it again."
                    : $"'{original.Title}' cannot take the focus back without a proven-safe activation (only a part without pending changes, " +
                      $"external references or a shared name can), so the cleanup left '{steered.Landing.Title}' active."));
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

        /// <summary>
        /// After a failure before the close, activates the user's window again, but only while their input is still held, SolidWorks is
        /// not busy, and a fresh read shows the window has nothing pending and an activation name nothing else shares.
        /// </summary>
        internal void Restore()
        {
            if (!_activated || _closed || _originalActive is null)
                return;
            string why;
#pragma warning disable CA1031 // Best effort while a close failure unwinds: the failure stays the one reported.
            try
            {
                if (ActiveDocumentRef(_app) == _originalActive)
                    return;
                if (!_inputHeld())
                    why = "the user's input was released";
                else if (_busy?.Invoke() is { } command)
                    why = $"SolidWorks is busy ({command})";
                else if (ReadCloseWindows(_app, _references).FirstOrDefault(window => window.DocumentRef == _originalActive) is not
                    { Visible: true, PendingRebuild: false, UniqueName: true } original)
                    why = "activating it again could rebuild it or reach another document of the same name";
                else
                {
                    Activate(_app, original.Title, original.DocumentRef);
                    return;
                }
            }
            catch (Exception error)
            {
                why = error.Message;
            }
#pragma warning restore CA1031
            _report?.Invoke(new("cleanupFocusMoved", _originalTitle ?? _originalActive,
                $"The cleanup stopped after bringing '{_document.Title}' forward and did not activate the previously active window again: {why}."));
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
