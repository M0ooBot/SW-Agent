using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike09;

internal static class QualificationMateDiagnostics
{
    private const int ProbeLimit = 128;

    internal static void Log(ISldWorks app, ModelDoc2 model, JsonLog log)
    {
        using var com = new ComScope();
        var extension = com.Add(model.Extension);
        LogOrdinaryFeatures();
        int remaining = ProbeLimit;
        for (var group = com.Add(model.IFirstFeature()); group is not null; group = com.Add(group.IGetNextFeature()))
        {
            CheckLimit();
            if (group.GetTypeName2() != "MateGroup") continue;
            for (var feature = com.Add(group.IGetFirstSubFeature()); feature is not null;
                 feature = com.Add(feature.IGetNextSubFeature()))
            {
                CheckLimit();
                if (com.Add(feature.GetSpecificFeature2()) is not Mate2 mate) continue;
                int count = mate.GetMateEntityCount();
                for (int index = 0; index < count; index++)
                {
                    CheckLimit();
                    var endpoint = com.Add(mate.MateEntity(index));
                    if (endpoint is null) continue;
                    var raw = com.Add(endpoint.Reference);
                    var owner = com.Add(endpoint.ReferenceComponent);
                    string kind = Kind(raw);
                    if (raw is not Face2 || owner is null || com.Add(owner.GetModelDoc2()) is not ModelDoc2 { } child || child is not PartDoc part)
                    {
                        log.Event("qualificationFixture.mateEndpoint", new { mate = feature.Name, index, endpoint.ReferenceType2,
                            kind, owner = owner?.Name2, assemblyToken = TokenLength(extension, raw) });
                        continue;
                    }
                    var childExtension = com.Add(child.Extension);
                    int childBodies = 0, occurrenceBodies = 0;
                    var direct = new[]
                    {
                        Mapping("assembly-to-source-entity", () => extension.GetCorrespondingEntity2(raw)),
                        Mapping("assembly-to-source-object", () => extension.GetCorresponding2(raw)),
                        Mapping("source-extension-to-source-entity", () => childExtension.GetCorrespondingEntity2(raw)),
                        Mapping("source-extension-to-source-object", () => childExtension.GetCorresponding2(raw)),
                    };
                    object? bodyInfo = null;
                    var source = Faces(Track(() => part.GetBodies2((int)swBodyType_e.swAllBodies, false)), ref childBodies);
                    var occurrence = Faces(Track(() => owner.GetBodies3((int)swBodyType_e.swAllBodies, out bodyInfo)), ref occurrenceBodies);
                    log.Event("qualificationFixture.mateEndpoint", new { mate = feature.Name, index, endpoint.ReferenceType2, kind,
                        owner = owner.Name2, rawContext = Context(raw), assemblyToken = TokenLength(extension, raw),
                        childToken = TokenLength(childExtension, raw), childBodies, occurrenceBodies, direct,
                        source = source.Select((face, faceIndex) => new
                        {
                            faceIndex, original = Compare(raw, face), context = Context(face),
                            mapped = Mapping("source-to-occurrence", () => owner.GetCorrespondingEntity(face)),
                        }).ToArray(),
                        occurrence = occurrence.Select((face, faceIndex) => new
                        {
                            faceIndex, original = Compare(raw, face), context = Context(face),
                            mapped = Mapping("occurrence-to-source", () => extension.GetCorrespondingEntity2(face)),
                        }).ToArray(),
                    });

                    object Mapping(string direction, Func<object?> native)
                    {
                        try
                        {
                            var mapped = Track(native);
                            return new { direction, kind = Kind(mapped), context = Context(mapped), original = Compare(raw, mapped),
                                assemblyToken = TokenLength(extension, mapped), childToken = TokenLength(childExtension, mapped),
                            };
                        }
                        catch (COMException error) { return new { direction, error.ErrorCode }; }
                    }

                    object? Compare(object left, object? right)
                    {
                        if (right is null) return null;
                        return new { comWrapper = ReferenceEquals(left, right),
                            nativeObject = Call(() => app.IsSame(left, right)),
                            nativeFace = Call(() => left is Face2 face ? face.IsSame(right) : null),
                            assemblyId = Call(() => PersistentEquals(extension, left, right)),
                            sourceId = Call(() => PersistentEquals(childExtension, left, right)),
                        };
                    }
                }
            }
        }

        object? Track(Func<object?> native) => com.Add(native());

        void LogOrdinaryFeatures()
        {
            int budget = ProbeLimit;
            var rows = new List<object>();
            for (var feature = com.Add(model.IFirstFeature()); feature is not null; feature = com.Add(feature.IGetNextFeature()))
            {
                if (feature.GetTypeName2() is "Reference" or "MateGroup") continue;
                Walk(feature, "", 0);
            }
            log.Event("qualificationFixture.ordinaryFeatures", new { rows,
                annotationCount = Call(() => extension.GetAnnotationCount()),
                annotationTypes = Call(() => com.Add(extension.GetAnnotations()) is object[] annotations
                    ? annotations.Select(item => com.Add(item) is Annotation annotation ? annotation.GetType() : -1).ToArray() : []),
                lightSourceCount = Call(() => model.GetLightSourceCount()),
            });

            void Walk(Feature feature, string parent, int depth)
            {
                if (depth > 16 || --budget < 0)
                    throw new IOException("The disposable feature diagnostic exceeded its finite inventory budget.");
                string name = feature.Name;
                rows.Add(new { parent, name, type = feature.GetTypeName2(),
                    definition = Call(() => com.Add(feature.GetDefinition()) is not null),
                    specific = Call(() => com.Add(feature.GetSpecificFeature2()) is not null),
                    parents = Call(() => (com.Add(feature.GetParents()) as object[])?.Length ?? 0),
                    children = Call(() => (com.Add(feature.GetChildren()) as object[])?.Length ?? 0),
                    firstDisplayDimension = Call(() => com.Add(feature.GetFirstDisplayDimension()) is not null),
                    light = Call(() => com.Add(feature.GetSpecificFeature2()) is Light light ? new
                    {
                        id = light.GetID(), propertyCount = (model.LightSourcePropertyValues[light.GetID()] as double[])?.Length,
                    } : null),
                });
                for (var child = com.Add(feature.IGetFirstSubFeature()); child is not null; child = com.Add(child.IGetNextSubFeature()))
                    Walk(child, parent + "/" + name, depth + 1);
            }
        }

        Face2[] Faces(object? native, ref int bodyCount)
        {
            if (native is not object[] bodies) return [];
            bodyCount = bodies.Length;
            var faces = new List<Face2>();
            foreach (var body in bodies)
            {
                CheckLimit();
                if (com.Add(body) is not Body2 item || com.Add(item.GetFaces()) is not object[] bodyFaces) continue;
                foreach (var face in bodyFaces)
                {
                    CheckLimit();
                    if (com.Add(face) is Face2 typed) faces.Add(typed);
                }
            }
            return faces.ToArray();
        }

        object? Context(object? item) => Call(() => (item as Entity)?.IGetComponent2() is { } component ? com.Add(component).Name2 : null);

        void CheckLimit()
        {
            if (--remaining < 0) throw new IOException("The disposable mate endpoint diagnostic exceeded its finite inventory budget.");
        }

        static string Kind(object? candidate) => candidate switch
        {
            null => "null",
            Face2 => "face",
            RefPlane => "datum",
            Feature feature => feature.GetTypeName2(),
            _ => "other",
        };

        static object? TokenLength(ModelDocExtension document, object? item) => item is null ? null :
            Call(() => (document.GetPersistReference3(item) as byte[])?.Length);

        static int? PersistentEquals(ModelDocExtension document, object a, object b) =>
            document.GetPersistReference3(a) is byte[] left && document.GetPersistReference3(b) is byte[] right
                ? document.IsSamePersistentID(left, right) : null;

        static object? Call(Func<object?> native)
        {
            try { return native(); }
            catch (COMException error) { return new { error.ErrorCode }; }
        }
    }
}
