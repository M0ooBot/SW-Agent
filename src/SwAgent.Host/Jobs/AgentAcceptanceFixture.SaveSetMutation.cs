#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static partial class AgentAcceptanceFixture
{
    private const string RelationSketchName = "U2 Acceptance Relation";
    private const string SketchName = "U2 Acceptance Equation";
    private const string InitialExpression = "0.01*t";
    private const string ChangedExpression = "t*0.01";
    private const string InitialGearExpression = "10*t";
    private const string ChangedGearExpression = "t*10";

    internal static void SubstituteSaveSetTitle(ISldWorks app, ModelDoc2 original, AgentDocumentState expectedOriginal,
        ModelDoc2 decoy, AgentDocumentState expectedDecoy, Func<bool> holding, CancellationToken cancel)
    {
        if (original is not PartDoc source || decoy is not PartDoc ||
            expectedOriginal.Path.Length != 0 || expectedDecoy.Path.Length != 0 ||
            expectedDecoy == expectedOriginal || expectedDecoy.Title == expectedOriginal.Title)
            throw new IOException("The title substitution needs two distinct untitled part fixtures.");
        var seed = source.FeatureByName(SketchName);
        try
        {
            if (seed is not Feature)
                throw new IOException("The original disposable equation fixture was not found.");
        }
        finally { ComObjects.Release(seed); }

        var displaced = "U2 Displaced " + expectedOriginal.Title;
        cancel.ThrowIfCancellationRequested();
        if (!holding() || AgentDocuments.Inventory(app).Any(row => row.Title.Equals(displaced, StringComparison.OrdinalIgnoreCase)) ||
            !original.SetTitle2(displaced))
            throw new IOException("The original fixture could not take the disposable title.");
        var moved = AgentDocuments.Observe(app, original);
        if (moved.DocumentRef != expectedOriginal.DocumentRef || moved.Title != displaced)
            throw new IOException("The exact original fixture did not take its disposable title.");
        cancel.ThrowIfCancellationRequested();
        if (!holding() || !decoy.SetTitle2(expectedOriginal.Title))
            throw new IOException("The decoy could not reuse the approved title.");
        var impostor = AgentDocuments.Observe(app, decoy);
        if (impostor.DocumentRef != expectedDecoy.DocumentRef || impostor.Title != expectedOriginal.Title)
            throw new IOException("The exact decoy fixture did not reuse the approved title.");
    }

    internal static void ChangeSaveSetPart(ModelDoc2 model, PartDoc part, string mutation, Func<bool> holding,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!holding())
            throw new IOException("The input hold ended before the disposable edit.");
        switch (mutation)
        {
            case "dimension":
                const string name = "D1@U2 Acceptance Boss";
                if (!LivePartDimension.SameValue(LivePartDimension.Read(model, name), .01))
                    throw new IOException("The disposable driving depth does not match the seeded value.");
                LivePartDimension.Set(model, name, .012);
                if (!holding())
                    throw new IOException("The input hold ended before rebuilding the disposable part.");
                LivePartDimension.Rebuild(model);
                break;
            case "relation":
                SuppressSaveSetRelation(model, part, holding, cancel);
                break;
            case "equation":
                ChangeSaveSetEquation(part, holding, InitialExpression, ChangedExpression, cancel);
                break;
            case "gear-equation":
                if (AgentDocuments.BodyCount(part) != 1 || ReleasedBevelFixture.ReadPatternCount(model) != 25)
                    throw new IOException("The changed fixture is not the disposable single-solid 25-tooth gear.");
                ChangeSaveSetEquation(part, holding, InitialGearExpression, ChangedGearExpression, cancel);
                break;
            default:
                throw new IOException("Unsupported disposable mutation.");
        }
    }

    private static void SuppressSaveSetRelation(ModelDoc2 model, PartDoc part, Func<bool> holding,
        CancellationToken cancel)
    {
        RequireNoSketchEdit();
        var feature = part.FeatureByName(RelationSketchName);
        SketchManager? sketchManager = null;
        try
        {
            if (feature is not Feature named || named.GetTypeName2() != "ProfileFeature")
                throw new IOException("The disposable 2D relation sketch was not found.");
            sketchManager = model.SketchManager;
            RequireHold();
            if (!named.Select2(false, 0))
                throw new IOException("The disposable relation sketch could not be selected.");

            Exception? editError = null;
            try
            {
                RequireHold();
                model.EditSketch();
                var active = model.GetActiveSketch2();
                try
                {
                    if (active is not Sketch sketch || !IsFixtureSketch(sketch))
                        throw new IOException("The exact disposable 2D relation sketch did not enter edit mode.");
                    CheckRelation(sketch, expectSuppressed: false, suppress: true);
                }
                finally { ComObjects.Release(active); }
            }
            catch (Exception error)
            {
                editError = error;
                throw;
            }
            finally
            {
                // If the edit fails, finish only the sketch this fixture opened and preserve the edit failure.
                if (holding())
                {
                    try
                    {
                        var active = model.GetActiveSketch2();
                        try
                        {
                            if (active is Sketch sketch && IsFixtureSketch(sketch) && holding())
                                sketchManager.InsertSketch(true);
                        }
                        finally { ComObjects.Release(active); }
                        if (holding())
                            model.ClearSelection2(true);
                    }
                    catch (Exception cleanupError) when (editError is not null)
                    {
                        editError.Data["relationSketchCleanupError"] = cleanupError.Message;
                    }
                }
            }
        }
        finally
        {
            ComObjects.Release(sketchManager);
            ComObjects.Release(feature);
        }

        RequireNoSketchEdit();
        RequireHold();
        LivePartDimension.Rebuild(model);

        // Reacquire the relation after the sketch has closed and the model has solved the edit.
        var rebuilt = part.FeatureByName(RelationSketchName);
        object? specific = null;
        try
        {
            if (rebuilt is not Feature named || (specific = named.GetSpecificFeature2()) is not Sketch sketch ||
                !IsFixtureSketch(sketch))
                throw new IOException("The disposable 2D relation sketch was not found after rebuilding.");
            CheckRelation(sketch, expectSuppressed: true, suppress: false);
        }
        finally
        {
            ComObjects.Release(specific);
            ComObjects.Release(rebuilt);
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!holding())
                throw new IOException("The input hold ended before completing the disposable relation edit.");
        }

        void RequireNoSketchEdit()
        {
            var active = model.GetActiveSketch2();
            try
            {
                if (active is not null)
                    throw new IOException("The disposable relation edit requires the part to be outside sketch edit mode.");
            }
            finally { ComObjects.Release(active); }
        }

        static bool IsFixtureSketch(Sketch sketch) =>
            !sketch.Is3D() && sketch is Feature named && named.Name == RelationSketchName;

        void CheckRelation(Sketch sketch, bool expectSuppressed, bool suppress)
        {
            var manager = sketch.RelationManager;
            object?[] rows = [];
            try
            {
                const int all = (int)swSketchRelationFilterType_e.swAll;
                rows = ComObjects.AsArray(manager?.GetRelations(all));
                if (manager is null || manager.GetRelationsCount(all) != 1 || rows is not [SketchRelation relation] ||
                    relation.GetRelationType() != (int)swConstraintType_e.swConstraintType_HORIZONTAL ||
                    relation.Suppressed != expectSuppressed)
                    throw new IOException("The disposable relation sketch does not carry the expected horizontal relation.");
                if (suppress)
                {
                    RequireHold();
                    relation.Suppressed = true;
                }
            }
            finally
            {
                foreach (var row in rows)
                    ComObjects.Release(row);
                ComObjects.Release(manager);
            }
        }
    }

    private static JsonObject ObserveSaveSetGearDrift(ISldWorks app, string instance, string documentRef)
    {
        if (!AgentSaveSetAcceptance.MatchesGearDriftPin(instance, FixtureGeneration.Read(app)))
            throw new IOException("Use the exact private gear drift generation.");
        using var live = AgentDocuments.Resolve(app, documentRef);
        if (live.Model is not PartDoc part || live.State is not { Dirty: true, Visible: true, Path.Length: 0 } ||
            !AgentDocuments.IsOriginatingDocument(documentRef) || AgentDocuments.BodyCount(part) != 1 ||
            ReleasedBevelFixture.ReadPatternCount(live.Model) != 25)
            throw new IOException("The exact owned dirty 25-tooth fixture and solid could not be independently observed.");
        var feature = part.FeatureByName(SketchName);
        object? specific = null;
        object?[] segments = [];
        try
        {
            if (feature is not Feature named || (specific = named.GetSpecificFeature2()) is not Sketch sketch || sketch.Is3D())
                throw new IOException("The disposable gear's independent 2D equation sketch was not found.");
            segments = ComObjects.AsArray(sketch.GetSketchSegments());
            if (segments is not [SketchSpline spline] || segments[0] is not SketchSegment entity ||
                entity.GetID() is not int[] { Length: 2 } segmentId || spline.IsStyleSpline ||
                !spline.GetEquationParameters2(out var x, out var y, out var z, out var start, out var end,
                    out var angular, out var rotation, out var dx, out var dy, out var lockStart, out var lockEnd) ||
                x is not (InitialGearExpression or ChangedGearExpression))
                throw new IOException("The independently observed gear probe is not the exact equation-driven segment.");
            return JsonSerializer.SerializeToNode(new
            {
                document = live.State, toothCount = 25, bodyCount = 1, sketch = named.Name, featureId = named.GetID(), segmentId,
                equation = new { x, y, z, start, end, angular, rotation, dx, dy, lockStart, lockEnd },
            }, JsonSerializerOptions.Web)!.AsObject();
        }
        finally
        {
            foreach (var segment in segments)
                ComObjects.Release(segment);
            ComObjects.Release(specific);
            ComObjects.Release(feature);
        }
    }

    private static void ChangeSaveSetEquation(PartDoc part, Func<bool> holding, string initialExpression,
        string changedExpression, CancellationToken cancel)
    {
        var feature = part.FeatureByName(SketchName);
        object? specific = null;
        object?[] segments = [];
        try
        {
            if (feature is not Feature named || (specific = named.GetSpecificFeature2()) is not Sketch sketch ||
                sketch.Is3D())
                throw new IOException("The disposable 2D equation sketch was not found.");
            segments = ComObjects.AsArray(sketch.GetSketchSegments());
            if (segments is not [SketchSpline spline] || spline.IsStyleSpline ||
                !spline.GetEquationParameters2(out var x, out var y, out var z, out _, out _,
                    out var angle, out var rotation, out var dx, out var dy, out var lockStart, out var lockEnd) ||
                x != initialExpression)
                throw new IOException("The disposable equation sketch does not match the seeded expression.");
            cancel.ThrowIfCancellationRequested();
            if (!holding() ||
                !spline.SetEquationParameters2(changedExpression, y, z, 0, 1, angle, rotation, dx, dy, lockStart, lockEnd) ||
                !spline.GetEquationParameters2(out var actual, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _) ||
                actual != changedExpression)
                throw new IOException("The disposable equation edit could not be verified.");
        }
        finally
        {
            foreach (var segment in segments)
                ComObjects.Release(segment);
            ComObjects.Release(specific);
            ComObjects.Release(feature);
        }
    }
}
#endif
