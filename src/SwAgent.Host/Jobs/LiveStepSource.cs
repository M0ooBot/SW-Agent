using System.Diagnostics;
using System.Security.Cryptography;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Sta;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>The single pending approval on this STA holds the actual open document and a detached solid.</summary>
internal sealed class LiveStepSource : IDisposable
{
    // Approval is open for ten minutes. Keep the evidence through the approved job's handoff.
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(11);
    [ThreadStatic]
    private static LiveStepSource? pending;

    private readonly long _created = Stopwatch.GetTimestamp();
    private readonly UiDocumentScope _ui;
    private readonly ClosedStepAct.SessionState _session;
    private readonly LiveStepGeometry _geometry;
    private readonly InstanceRef _instance;
    private readonly ClosedStepInputs _scope;

    private LiveStepSource(AttachedInstance instance, ClosedStepInputs scope, UiDocumentScope ui,
        ClosedStepAct.SessionState session, LiveStepGeometry geometry)
    {
        _instance = new(instance.Pid, instance.Started);
        _scope = scope;
        _ui = ui;
        _session = session;
        _geometry = geometry;
    }

    internal string Token { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    internal static string Offer(AttachedInstance instance, ClosedStepInputs scope, CancellationToken cancel)
    {
        Expire(pending?.Token);
        var app = (ISldWorks)instance.App;
        var revision = app.RevisionNumber();
        var service = scope.ServiceOpenStep;
        if (service is not null && service.Revision != revision)
            throw new IOException("The attached SolidWorks revision does not match the recorded service STEP provenance.");
        if (StepRevisionQualification.Refusal(revision, WriteCapabilities.OpenStepSource, service is not null) is { } refusal)
            throw SafetyRules.Attach(new IOException(refusal),
                StepRevisionQualification.RefusalRule(revision, WriteCapabilities.OpenStepSource, service is not null)!);
        var ui = new UiDocumentScope();
        LiveStepGeometry? geometry = null;
        try
        {
            var session = ClosedStepAct.CaptureSession(app, ui, cancel);
            if (session.Count != 1 || session.Active is not { } active ||
                !PathIdentity.Comparer.Equals(active.Path, scope.Source))
                throw new IOException("Open STEP export requires the standalone source to be the only open document and active.");
            geometry = WithSource(app, scope.Source, model => LiveStepGeometry.Capture((PartDoc)model));
            ClosedStepAct.RequireSession(app, ui, session, cancel);
            if (ReadFile(scope.Source) != scope.SourceState)
                throw new IOException("The saved source changed while capturing the live export baseline.");
            pending = new(instance, scope, ui, session, geometry);
            return pending.Token;
        }
        catch
        {
            geometry?.Dispose();
            ui.Dispose();
            throw;
        }
    }

    internal static LiveStepSource Take(ClosedStepPlan plan, AttachedInstance instance)
    {
        if (pending is not { } source || source.Token != plan.LiveSourceToken)
            throw new IOException("The approved live source is no longer held by this worker. Request a new export approval.");
        pending = null;
        if (Stopwatch.GetElapsedTime(source._created) >= Lifetime ||
            source._instance != new InstanceRef(instance.Pid, instance.Started) ||
            !source.Matches(plan))
        {
            source.Dispose();
            throw new IOException("The approved live source or output scope no longer matches preflight.");
        }
        return source;
    }

    internal static void Expire(string? token)
    {
        if (pending is not { } source || source.Token != token)
            return;
        pending = null;
        source.Dispose();
    }

    internal static void ScheduleExpiry(StaRunner sta, string? token)
    {
        if (token is not null)
            _ = ReleaseAfterDeadline(sta, token);
    }

    private static async Task ReleaseAfterDeadline(StaRunner sta, string token)
    {
        await Task.Delay(Lifetime).ConfigureAwait(false);
        try { await sta.RunAsync(() => Expire(token)).ConfigureAwait(false); }
        catch (ObjectDisposedException) { /* The owning STA has already shut down. */ }
    }

    private bool Matches(ClosedStepPlan plan) =>
        PathIdentity.Comparer.Equals(plan.Source, _scope.Source) && plan.SourceState == _scope.SourceState &&
        PathIdentity.Comparer.Equals(plan.OutputFolder, _scope.OutputFolder) && plan.OutputIdentity == _scope.OutputIdentity &&
        PathIdentity.Comparer.Equals(plan.FileName, _scope.FileName) && plan.ExistingOutput == _scope.ExistingOutput &&
        plan.ServiceOpenStep == _scope.ServiceOpenStep &&
        plan.OutputTree is { } outputTree && _scope.OutputTree is { } approvedTree && outputTree.SequenceEqual(approvedTree);

    private static WriteFileState ReadFile(string path)
    {
        var current = FileFingerprint.Read(path);
        return new(StepOutputInventory.Wire(current.Identity), current.Length, current.Sha256);
    }

    internal void RequireUnchanged(ISldWorks app, CancellationToken cancel)
    {
        ClosedStepAct.RequireSession(app, _ui, _session, cancel);
        WithSource(app, _scope.Source, model =>
        {
            if (!_geometry.Matches((PartDoc)model))
                throw new ClosedStepAct.SessionChangedException(_scope.Source, "The live part geometry changed since export preflight.");
            return 0;
        });
        ClosedStepAct.RequireSession(app, _ui, _session, cancel);
    }

    internal FileFingerprint CaptureNativeCopy(ISldWorks app, string path)
    {
        WithSource(app, _scope.Source, model =>
        {
            SaveNativeCopy(model, path);
            return 0;
        });
        var copy = FileFingerprint.Read(path);
        if (StepOutputInventory.Wire(copy.Identity) == _scope.SourceState.Identity)
            throw new IOException("The private live copy aliases the source file.");
        return copy;
    }

    internal static void SaveNativeCopy(ModelDoc2 model, string path, int expectedWarnings = 0)
    {
        if (Path.Exists(path))
            throw new IOException("The private native copy path must be vacant.");
        var extension = model.Extension;
        try
        {
            var options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent |
                swSaveAsOptions_e.swSaveAsOptions_AvoidRebuildOnSave;
            int errors = 0, warnings = 0;
            if (!extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)options,
                    null, null, ref errors, ref warnings) || errors != 0 || warnings != expectedWarnings)
                throw new IOException($"The private live copy failed (SolidWorks errors {errors}, warnings {warnings}).");
        }
        finally { ComObjects.Release(extension); }
    }

    internal void RequireCopiedGeometry(ModelDoc2 model, string path)
    {
        ClosedPartStepExport.RequireOwnedPart(model, path);
        if (!_geometry.Matches((PartDoc)model))
            throw new IOException("The reopened private copy does not reproduce the approved live solid.");
    }

    private static T WithSource<T>(ISldWorks app, string source, Func<ModelDoc2, T> inspect)
    {
        var document = app.GetOpenDocumentByName(source);
        try
        {
            if (document is not ModelDoc2 model || model is not PartDoc || !model.Visible ||
                !PathIdentity.Comparer.Equals(model.GetPathName(), source) || model.IsOpenedReadOnly() || !model.GetSaveFlag())
                throw new IOException("Open STEP export requires a visible writable saved part with unsaved changes.");
            var extension = model.Extension;
            try
            {
                ClosedPartStepExport.RequireConfiguration(model, extension, "Default");
                if (ComObjects.AsStrings(model.GetConfigurationNames()) is not ["Default"] ||
                    extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt ||
                    extension.GetWhatsWrongCount() != 0 || extension.ListExternalFileReferencesCount() != 0 ||
                    ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length != 0)
                    throw new IOException("Open STEP export requires a fully rebuilt standalone part in its single Default configuration.");
            }
            finally { ComObjects.Release(extension); }
            return inspect(model);
        }
        finally { ComObjects.Release(document); }
    }

    public void Dispose()
    {
        _geometry.Dispose();
        _ui.Dispose();
    }
}
