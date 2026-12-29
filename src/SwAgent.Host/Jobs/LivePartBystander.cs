using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Read-only observation of one separately owned standalone part throughout a live edit or its inverse.</summary>
internal sealed class LivePartBystander(UiDocument identity, ModelDoc2 model, bool readOnly, ReadModelState baseline,
    WriteFileState disk, FileWriteObservation files, ReadSessionNotices notices) : IDisposable
{
    internal UiDocument Identity { get; } = identity;

    internal static LivePartBystander Capture(ISldWorks app, UiDocumentScope scope, UiDocument identity,
        WriteFileState targetDisk, CancellationToken cancel)
    {
        var open = app.GetOpenDocumentByName(identity.Path);
        FileWriteObservation? files = null;
        ReadSessionNotices? notices = null;
        try
        {
            if (open is not ModelDoc2 model || scope.Identify(model) != identity)
                throw new IOException("The independent open part could not be bound by identity.");
            RequireStandalone(model);
            _ = WritePreflight.ResolveDeclaredPath(identity.Path, "The independent open part");
            files = FileWriteObservation.Arm([identity.Path], cancel);
            files.CaptureBaseline(cancel);
            notices = new ReadSessionNotices(app);
            notices.Track(app, model, identity);
            var epoch = notices.Epoch;
            var baseline = ReadModelState.Capture(model, full: true, cancel);
            var disk = LivePartWritePreflight.ReadFile(identity.Path);
            var readOnly = model.IsOpenedReadOnly();
            notices.Sample();
            notices.Observation.RequirePreflightCoverage(epoch, "The independent part changed while capturing its preflight evidence.");
            if (disk.Identity == targetDisk.Identity || files.Verify(cancel).Count != 0)
                throw new IOException("The separate part's saved identity or file observation could not be established.");
            var result = new LivePartBystander(identity, model, readOnly, baseline, disk, files, notices);
            files = null;
            notices = null;
            open = null;
            return result;
        }
        finally
        {
            try { notices?.Dispose(); }
            finally
            {
                try { files?.Dispose(); }
                finally { ComObjects.Release(open); }
            }
        }
    }

    internal void RequireCurrent(UiDocumentScope scope)
    {
        if (scope.Identify(model) != Identity || model.IsOpenedReadOnly() != readOnly)
            throw new IOException($"The independent part '{Identity.Path}' changed identity or read-only mode.");
        RequireStandalone(model);
    }

    internal void ReportChanges(UiDocumentScope scope, Action<JobFinding> report, CancellationToken cancel)
    {
        var epoch = notices.Epoch;
        RequireCurrent(scope);
        var current = ReadModelState.Capture(model, full: true, cancel);
        var currentDisk = LivePartWritePreflight.ReadFile(Identity.Path);
        var observed = files.Verify(cancel);
        notices.Sample();
        var events = notices.Notices.Where(notice => notice.Model == Identity.Identity).ToArray();
        var coverage = notices.Observation;
        if (coverage.Overflowed || coverage.Epoch != epoch ||
            currentDisk.Identity != disk.Identity || events.Any(notice => notice.Kind == ReadNoticeKind.Closed) ||
            observed.Any(finding => finding.Kind == FileObservationFindingKind.CoverageLost))
            throw new IOException($"The independent part '{Identity.Path}' lost its required comparison evidence.");

        // The reviewed Kit edit cannot call a save or borrow another document. A file signal or
        // SolidWorks save notification identifies a change to this bystander, with no initiator.
        var saved = events.Any(notice => notice.Kind == ReadNoticeKind.Save);
        if (currentDisk != disk || saved)
        {
            report(new("changedDuringJob", Identity.Path,
                "A save or saved-file change was observed on the independent part. The initiator is unknown."));
        }
        else if (observed.Count != 0)
        {
            throw new IOException($"Continuous disk observation for '{Identity.Path}' ended without a verifiable file change.");
        }
        if (!baseline.SameAs(current) || events.Any(notice => notice.Kind is ReadNoticeKind.Content or ReadNoticeKind.Configuration ||
            notice.Kind == ReadNoticeKind.Modified && !baseline.Dirty))
            report(new("changedDuringJob", Identity.Path, "The independent open part's in-memory state changed."));
    }

    private static void RequireStandalone(ModelDoc2 model)
    {
        if (model is not PartDoc || !model.Visible || !Path.IsPathFullyQualified(model.GetPathName()))
            throw new IOException("A bystander must be a visible saved standalone part.");
        var extension = model.Extension;
        try
        {
            if (extension.ListExternalFileReferencesCount() != 0 ||
                ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length != 0)
                throw new IOException("The independent open part has external references.");
        }
        finally { ComObjects.Release(extension); }
    }

    public void Dispose()
    {
        try { notices.Dispose(); }
        finally
        {
            try { files.Dispose(); }
            finally { ComObjects.Release(model); }
        }
    }
}
