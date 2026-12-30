using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal sealed record ActiveReadDocument(string Path, string UntitledTitle, bool Visible)
{
    internal string DisplayName => Path.Length == 0 ? UntitledTitle : Path;

    internal bool SameDocument(ActiveReadDocument? other) => other is not null
        && StringComparer.OrdinalIgnoreCase.Equals(Path, other.Path)
        && StringComparer.OrdinalIgnoreCase.Equals(UntitledTitle, other.UntitledTitle);
}

internal sealed record ReadSessionStamp(int OpenCount, ActiveReadDocument? Active)
{
    // No document enumeration or retained COM reference. The attached instance is pinned by the
    // job runtime, so an untitled title is scoped to that PID/start time.
    internal static ReadSessionStamp Capture(ISldWorks app)
    {
        var count = app.GetDocumentCount();
        var active = app.ActiveDoc;
        try
        {
            if (active is null)
                return new(count, null);
            if (active is not ModelDoc2 model)
                throw new InvalidOperationException("SolidWorks returned an unrecognized active document.");
            var path = model.GetPathName() ?? string.Empty;
            var title = path.Length == 0 ? model.GetTitle() ?? string.Empty : string.Empty;
            return new(count, new(path, title, model.Visible));
        }
        finally { ComObjects.Release(active); }
    }
}

internal sealed class ReadCleanupVerificationException(string message, Exception? cause = null)
    : InvalidOperationException(message, cause);

/// <summary>
/// Brackets an ordinary read's COM work on the STA. Inventory changes are observational. Ownership
/// and the visibility preference read-back come from each hidden open, which can check its actual
/// resources without confusing a peer's later visibility toggle with the current job's cleanup.
/// </summary>
internal sealed class CheapReadStamp(Func<ReadSessionStamp> capture, List<JobFinding> findings)
{
    private ReadSessionStamp? _before;
    private bool _verified;

    internal Exception? Disconnect { get; private set; }

    internal void Begin() => _before ??= capture();

    internal void Verify(bool workSucceeded, CancellationToken cancel = default)
    {
        if (_before is null || _verified)
            return;
        _verified = true;

        try
        {
            Compare(_before, capture(), findings);
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or InvalidOperationException)
        {
            Disconnect = ComErrors.IsDisconnect(ex) ? ex : null;
            findings.Add(new("readStampUnavailable", string.Empty, $"Could not verify SolidWorks after the read: {ex.Message}"));
            if (workSucceeded)
            {
                if (Disconnect is not null)
                    throw;
                cancel.ThrowIfCancellationRequested();
                throw new ReadCleanupVerificationException("Could not verify SolidWorks after the read. Check sw_status before retrying.", ex);
            }
        }

        if (!workSucceeded)
            return;

        cancel.ThrowIfCancellationRequested();
        if (findings.Any(finding => finding.Kind is "ownedDocumentLeftOpen" or "hiddenCleanupUncertain"
            or "visibilityNotRestored" or "activationUncertain" or "activeDocumentUncertain" or "outsideScopeUncertain"))
            throw new ReadCleanupVerificationException("SolidWorks read cleanup could not be verified. See the cleanup findings.");
    }

    private static void Compare(ReadSessionStamp before, ReadSessionStamp after, List<JobFinding> findings)
    {
        if (after.OpenCount != before.OpenCount)
        {
            findings.Add(new("openDocumentCountChanged", string.Empty, FormattableString.Invariant(
                $"SolidWorks reported {before.OpenCount} open documents before the read and {after.OpenCount} afterward.")));
        }

        var previous = before.Active;
        var current = after.Active;
        if (current is null && previous is null || current?.SameDocument(previous) == true && current.Visible == previous!.Visible)
            return;

        if (current is { Visible: false })
        {
            findings.Add(new("activeDocumentUncertain", current.Path,
                $"The active document is now invisible ('{current.DisplayName}'). Its ownership could not be confirmed during final verification."));
            return;
        }

        if (current is not null && previous is null && findings.Any(finding => finding.Kind == "shownForUser"
            && StringComparer.OrdinalIgnoreCase.Equals(finding.Path, current.Path)))
            return;

        var from = previous is null ? "no active document" : $"'{previous.DisplayName}'";
        var to = current is null ? "no active document" : $"'{current.DisplayName}'";
        findings.Add(new("activeDocumentChanged", current?.Path ?? previous?.Path ?? string.Empty,
            $"SolidWorks went from {from} to {to} during the read. The final active document was kept."));
    }
}
