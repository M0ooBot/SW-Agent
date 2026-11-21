using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Detects later changes even where SolidWorks repeats a clean save flag and update stamp.</summary>
internal sealed class QualifiedCreatedDocumentObservation : IDisposable
{
    private readonly UiDocumentScope _scope;
    private readonly UiDocument _identity;
    private readonly ModelDoc2 _retained;
    private readonly ReadSessionNotices _notices;
    private bool _disposed;

    private QualifiedCreatedDocumentObservation(UiDocumentScope scope, UiDocument identity, ModelDoc2 retained, ReadSessionNotices notices)
        => (_scope, _identity, _retained, _notices) = (scope, identity, retained, notices);

    internal static QualifiedCreatedDocumentObservation Start(ISldWorks app, ModelDoc2 model)
    {
        var active = app.ActiveDoc;
        UiDocumentScope? scope = new();
        ReadSessionNotices? notices = null;
        try
        {
            if (active is not ModelDoc2 retained || retained is not (AssemblyDoc or PartDoc) ||
                scope.Identify(retained) != scope.Identify(model))
                throw new IOException("The exact qualified document could not be observed.");
            var identity = scope.Identify(retained);
            notices = new ReadSessionNotices(app);
            notices.Track(app, retained, identity, allModelItems: true);
            var observation = new QualifiedCreatedDocumentObservation(scope, identity, retained, notices);
            observation.Require(model);
            active = null;
            scope = null;
            notices = null;
            return observation;
        }
        finally
        {
            try { notices?.Dispose(); }
            finally
            {
                try { scope?.Dispose(); }
                finally { ComObjects.Release(active); }
            }
        }
    }

    internal void Require(ModelDoc2 model, string? verifiedCopy = null)
    {
        if (_disposed || _notices.Observation.Overflowed || _scope.Identify(model) != _identity ||
            _notices.Notices.Any(notice => notice.Model == _identity.Identity &&
                (notice.Kind != ReadNoticeKind.Save || verifiedCopy is null ||
                 !PathIdentity.Comparer.Equals(notice.Identity, verifiedCopy))))
            throw new IOException("The qualified document changed after creation or no longer has uninterrupted observation. Keep the window open.");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _notices.Dispose(); }
        finally
        {
            try { _scope.Dispose(); }
            finally { ComObjects.Release(_retained); }
        }
    }

    internal void DisposeAfterNativeClose()
    {
        try { Dispose(); }
        catch (Exception error) when (error is COMException or InvalidComObjectException or
            TargetInvocationException { InnerException: COMException or InvalidComObjectException })
        {
            // A user may close the independently retained window before the next write.
        }
    }
}
