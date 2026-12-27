using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Tracks the exact dirty window from verification or scoped recovery inspection until the next write.</summary>
internal sealed class LivePartReleaseWitness(string changeId, UiDocumentScope scope, UiDocument identity,
    ModelDoc2 retainedModel, ReadSessionNotices notices, int stamp, string nativeContent, WriteFileState saved,
    bool recoveryOnly) : IDisposable
{
    [ThreadStatic]
    private static LivePartReleaseWitness? current;
    private sealed record PreparedSave(int Kind, string Path);
    private PreparedSave? _preparedSave;

    internal static void Observe(ISldWorks app, string path, string dimension, string id,
        string expected, WriteFileState saved, CancellationToken cancel, bool recoveryOnly = false) =>
        Observe(app, path, dimension, id, expected, saved, visible: true, recoveryOnly, cancel);

    internal static void ObserveLoaded(ISldWorks app, string path, string dimension, string id,
        string expected, WriteFileState saved, CancellationToken cancel) =>
        Observe(app, path, dimension, id, expected, saved, visible: false, recoveryOnly: false, cancel);

    private static void Observe(ISldWorks app, string path, string dimension, string id,
        string expected, WriteFileState saved, bool visible, bool recoveryOnly, CancellationToken cancel)
    {
        var open = app.GetOpenDocumentByName(path);
        UiDocumentScope? scope = new();
        ReadSessionNotices? notices = null;
        try
        {
            if (open is not ModelDoc2 model || model is not PartDoc || model.Visible != visible || model.IsOpenedReadOnly() ||
                !PathIdentity.Comparer.Equals(model.GetPathName(), path))
                throw new IOException("The dirty result no longer has its expected writable model.");
            var identity = scope.Identify(model);
            notices = new ReadSessionNotices(app, applicationEvents: false);
            var stamp = model.GetUpdateStamp();
            var witness = new LivePartReleaseWitness(id, scope, identity, model, notices, stamp, expected, saved, recoveryOnly);
            notices.Track(app, model, identity, allModelItems: true, preparedSave: witness.IsPreparedSaveNotice);
            using var live = LivePartState.Capture(model, dimension, cancel, compareStrict: true);
            if (!live.Dirty || live.NativeContentSha256() != expected || !witness.Matches(model, id))
                throw new IOException("The dirty result changed before its restore observation could be established.");
            Release();
            current = witness;
            open = null;
            scope = null;
            notices = null;
        }
        finally
        {
            try { notices?.Dispose(); }
            finally
            {
                try { scope?.Dispose(); }
                finally { ComObjects.Release(open); }
            }
        }
    }

    internal static void Require(ModelDoc2 model, string predecessor)
    {
        if (current is not { } observation)
            throw new IOException("The dirty part no longer has uninterrupted observation of the selected change. Its recovery archives remain available.");
        if (!observation.Matches(model, predecessor))
            throw new IOException($"The dirty part no longer matches the observed result of the selected change. {observation.Diagnose(model)}");
    }

    internal static void RequireForSave(ModelDoc2 model, LivePartState state, WriteFileState disk)
    {
        if (current is not { RecoveryOnly: false } observation)
            throw new IOException("This save requires a dirty result continuously observed from a verified edit or restore in this worker.");
        if (!observation.Matches(model, observation.ChangeId) ||
            !observation.MatchesKnownContent(state, disk))
            throw new IOException($"The dirty part no longer matches the verified result eligible for save. {observation.Diagnose(model)}");
    }

    private bool MatchesKnownContent(LivePartState state, WriteFileState disk) =>
        state.NativeContentSha256() == nativeContent && disk == saved;

    internal static void SavePrivateCopy(ModelDoc2 model, string path)
    {
        if (current is not { } observation || !observation.Matches(model, observation.ChangeId))
            throw new IOException("The dirty part changed before its guarded private backup.");
        observation.WithPreparedSave(swFileSaveTypes_e.swFileSaveAsCopy, path, () => LiveStepSource.SaveNativeCopy(model, path));
    }

    internal static void SaveCurrentPath(ModelDoc2 model, string path, Action save)
    {
        if (current is not { } observation || !observation.Matches(model, observation.ChangeId))
            throw new IOException("The dirty part changed before its approved in-place save.");
        observation.WithPreparedSave(swFileSaveTypes_e.swFileSave, path, save);
    }

    internal static void RequireSavedResult(ModelDoc2 model)
    {
        if (current is not { } observation || !observation.StillObserved(model))
            throw new IOException("The part received an independent change while verifying its save.");
    }

    private void WithPreparedSave(swFileSaveTypes_e kind, string path, Action run)
    {
        Volatile.Write(ref _preparedSave, new((int)kind, path));
        try { run(); }
        finally { Volatile.Write(ref _preparedSave, null); }
    }

    private bool IsPreparedSaveNotice(int kind, string path) =>
        Volatile.Read(ref _preparedSave) is { } own && own.Kind == kind && PathIdentity.Comparer.Equals(own.Path, path);

    internal static void Release(string? predecessor = null)
    {
        if (current is not { } observation || predecessor is not null && observation.ChangeId != predecessor)
            return;
        current = null;
        observation.Dispose();
    }

    private string ChangeId => changeId;
    private bool RecoveryOnly => recoveryOnly;

    private bool Matches(ModelDoc2 model, string expectedChange) =>
        expectedChange == changeId && model.GetUpdateStamp() == stamp && StillObserved(model);

    private bool StillObserved(ModelDoc2 model) =>
        !notices.Observation.Overflowed && !notices.Notices.Any(notice => notice.Model == identity.Identity) &&
        scope.Identify(model) == identity;

    private string Diagnose(ModelDoc2 model)
    {
        var recorded = notices.Notices.Where(notice => notice.Model == identity.Identity)
            .Select(notice => $"{notice.Kind}{(notice.SaveKind is { } kind ? $" ({kind})" : "")} for '{notice.Identity}'");
        return $"Update stamp {stamp} → {model.GetUpdateStamp()}. Notices: {string.Join(", ", recorded)}. Recovery archives remain available.";
    }

    public void Dispose()
    {
        try { notices.Dispose(); }
        finally
        {
            try { scope.Dispose(); }
            finally { ComObjects.Release(retainedModel); }
        }
    }
}
