using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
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
    private readonly object _drawingCopyGate = new();
    private bool _drawingCopyAcceptsNotice;
    private int _drawingCopyPropertySeen;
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
            if (active is not ModelDoc2 retained || retained is not (AssemblyDoc or PartDoc or DrawingDoc) ||
                scope.Identify(retained) != scope.Identify(model))
                throw new IOException("The exact qualified document could not be observed.");
            var identity = scope.Identify(retained);
            notices = new ReadSessionNotices(app, applicationEvents: false);
            var observation = new QualifiedCreatedDocumentObservation(scope, identity, retained, notices);
            notices.Track(app, retained, identity, allModelItems: true,
                preparedDrawingProperty: retained is DrawingDoc ? observation.IsNativeCopyProperty : null);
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

    internal void CopyDrawing(ModelDoc2 model, string vacantArchive, bool measuredUnitTransition, Action requireHolding)
    {
        Require(model);
        if (model is not DrawingDoc)
            throw new IOException("The exact drawing is unavailable for an observed native copy.");
        requireHolding();
        lock (_drawingCopyGate)
        {
            _drawingCopyPropertySeen = 0;
            _drawingCopyAcceptsNotice = measuredUnitTransition;
        }
        try { LiveStepSource.SaveNativeCopy(model, vacantArchive); }
        finally
        {
            lock (_drawingCopyGate)
                _drawingCopyAcceptsNotice = false;
        }
        requireHolding();
        Require(model, vacantArchive, "as the synchronous drawing copy returned");
    }

    private bool IsNativeCopyProperty(string property, string configuration, string oldValue, string newValue, int type)
    {
        // SaveAs Copy emits this built-in notice synchronously. The actor still
        // compares the raw and evaluated property and native preference at all endpoints.
        // COM can dispatch the notification on a different managed thread.
        lock (_drawingCopyGate)
        {
            return _drawingCopyAcceptsNotice && property == "SW_UnitsMassPropLength" && configuration == string.Empty &&
                type == (int)swCustomInfoType_e.swCustomInfoNumber &&
                int.TryParse(oldValue, out var oldUnit) && oldUnit == (int)swLengthUnit_e.swINCHES &&
                int.TryParse(newValue, out var newUnit) && newUnit == (int)swLengthUnit_e.swMM &&
                ++_drawingCopyPropertySeen == 1;
        }
    }

    internal void Require(ModelDoc2 model, string? verifiedCopy = null, string stage = "before native archive capture")
    {
        if (_disposed || _notices.Observation.Overflowed || _scope.Identify(model) != _identity)
            throw new IOException($"The qualified document no longer has uninterrupted observation {stage}. Keep the window open.");
        var unexpected = _notices.Notices.Where(notice => notice.Model == _identity.Identity &&
                (notice.Kind != ReadNoticeKind.Save || verifiedCopy is null ||
                 !PathIdentity.Comparer.Equals(notice.Identity, verifiedCopy))).ToArray();
        if (unexpected.Length == 0)
            return;
        var kinds = string.Join(", ", unexpected.Select(notice => notice.SaveKind is { } saveKind
            ? $"{notice.Kind} {saveKind} at {notice.Identity}" : notice.Origin ?? notice.Kind.ToString()).Distinct().Take(8));
        string observedCopy;
        lock (_drawingCopyGate)
            observedCopy = _retained is DrawingDoc ? $" Observed exact property callbacks while copying: {_drawingCopyPropertySeen}." : string.Empty;
        throw new IOException($"The qualified document changed {stage} ({kinds}).{observedCopy} Keep the window open.");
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
