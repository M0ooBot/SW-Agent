using SolidWorks.Interop.sldworks;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;

namespace SwAgent.Host.Jobs;

/// <summary>Proves a dirty window still belongs to the last verified standalone change in this worker.</summary>
internal sealed class LivePartReleaseWitness(string changeId, UiDocumentScope scope, UiDocument identity,
    ReadSessionNotices notices, int stamp) : IDisposable
{
    [ThreadStatic]
    private static LivePartReleaseWitness? current;

    internal static void Observe(ISldWorks app, string path, string dimension, string id,
        string expected, CancellationToken cancel)
    {
        LivePartState.WithLive(app, path, model =>
        {
            var scope = new UiDocumentScope();
            ReadSessionNotices? notices = null;
            try
            {
                var identity = scope.Identify(model);
                notices = new ReadSessionNotices(app);
                notices.Track(app, model, identity, allModelItems: true);
                var stamp = model.GetUpdateStamp();
                using var live = LivePartState.Capture(model, dimension, cancel, compareStrict: true);
                var witness = new LivePartReleaseWitness(id, scope, identity, notices, stamp);
                if (!live.Dirty || live.NativeContentSha256() != expected || !witness.Matches(model, id))
                    throw new IOException("The dirty result changed before its restore observation could be established.");
                Release();
                current = witness;
            }
            catch
            {
                try { notices?.Dispose(); }
                finally { scope.Dispose(); }
                throw;
            }
            return 0;
        });
    }

    internal static void Require(ModelDoc2 model, string predecessor)
    {
        if (current is not { } observation || !observation.Matches(model, predecessor))
            throw new IOException("The dirty part cannot be safely replaced without uninterrupted observation of the selected change. Its recovery archives remain available.");
    }

    internal static void Release(string? predecessor = null)
    {
        if (current is not { } observation || predecessor is not null && observation.ChangeId != predecessor)
            return;
        current = null;
        observation.Dispose();
    }

    private string ChangeId => changeId;

    private bool Matches(ModelDoc2 model, string expectedChange) =>
        expectedChange == changeId && !notices.Observation.Overflowed &&
        !notices.Notices.Any(notice => notice.Model == identity.Identity) &&
        model.GetUpdateStamp() == stamp && scope.Identify(model) == identity;

    public void Dispose()
    {
        try { notices.Dispose(); }
        finally { scope.Dispose(); }
    }
}
