using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Observes only planar locators on the prepared disposable part, on the worker STA.</summary>
internal static class PlanarFaceProbe
{
    internal static JsonObject Sample(ISldWorks app, string path, CancellationToken cancel) =>
        LivePartState.WithLive(app, path, model => Read(app, model, path, cancel));

    internal static JsonObject Read(ISldWorks app, ModelDoc2 model, string path, CancellationToken cancel,
        bool compareStrict = false, bool requireRectangularSolid = false)
    {
        const string dimension = "D1@Boss-Extrude1";
        var stamp = model.GetUpdateStamp();
        var disk = FileFingerprint.Read(path);
        using var source = LivePartState.Capture(model, dimension, cancel, compareStrict: compareStrict);
        var faces = new JsonArray();
        var bodies = ComObjects.AsArray(((PartDoc)model).GetBodies2((int)swBodyType_e.swSolidBody, false));
        var extension = model.Extension;
        try
        {
            if (requireRectangularSolid && bodies.Length != 1)
                throw new IOException("The study geometry profile requires exactly one native solid.");
            foreach (var candidate in bodies)
            {
                if (candidate is not Body2 body)
                    throw new IOException("The probe could not read a SolidWorks solid body.");
                var bodyFaces = ComObjects.AsArray(body.GetFaces());
                try
                {
                    if (requireRectangularSolid && bodyFaces.Length != 6)
                        throw new IOException("The study geometry profile requires exactly six native faces.");
                    foreach (var item in bodyFaces)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (item is not Face2 face)
                            throw new IOException("The probe could not read a SolidWorks solid face.");
                        if (Planar(face, extension) is { } planar)
                            faces.Add(planar);
                    }
                }
                finally
                {
                    foreach (var item in bodyFaces)
                        ComObjects.Release(item);
                }
            }

            if (faces.Count == 0 || model.GetUpdateStamp() != stamp || model.GetSaveFlag() != source.Dirty ||
                FileFingerprint.Read(path) != disk)
                throw new IOException("The fixture changed while its planar faces were being sampled.");
            return new JsonObject
            {
                ["revision"] = app.RevisionNumber(),
                ["path"] = path,
                ["sourceNativeSha256"] = source.NativeContentSha256(),
                ["savedSha256"] = disk.Sha256,
                ["depthMetres"] = source.Metres,
                ["dirty"] = source.Dirty,
                ["updateStamp"] = stamp,
                ["units"] = "m",
                ["frame"] = "SolidWorks model coordinates",
                ["datumMetres"] = new JsonArray(0, 0, 0),
                ["faces"] = faces,
            };
        }
        finally
        {
            foreach (var candidate in bodies)
                ComObjects.Release(candidate);
            ComObjects.Release(extension);
        }
    }

    private static JsonObject? Planar(Face2 face, ModelDocExtension extension)
    {
        var surface = face.GetSurface();
        try
        {
            if (surface is not Surface plane || !plane.IsPlane())
                return null;

            if (face.Normal is not double[] { Length: 3 } normal ||
                face.GetClosestPointOn(0, 0, 0) is not double[] { Length: >= 3 } point)
                throw new IOException("SolidWorks did not return a plane normal and point.");
            var owner = face.GetFeature();
            try
            {
                if (owner is not Feature feature)
                    throw new IOException("SolidWorks did not identify a planar face's owning feature.");
                return new JsonObject
                {
                    ["normal"] = JsonSerializer.SerializeToNode(normal),
                    ["pointMetres"] = new JsonArray(point[0], point[1], point[2]),
                    ["areaSquareMetres"] = face.GetArea(),
                    ["faceReference"] = Reference(extension, face),
                    ["featureReference"] = Reference(extension, feature),
                    ["featureName"] = feature.Name,
                    ["featureType"] = feature.GetTypeName2(),
                };
            }
            finally { ComObjects.Release(owner); }
        }
        finally { ComObjects.Release(surface); }
    }

    private static string Reference(ModelDocExtension extension, object entity) =>
        extension.GetPersistReference3(entity) is byte[] { Length: > 0 } reference
            ? Convert.ToBase64String(reference)
            : throw new IOException("SolidWorks did not return a persistent reference for a fixture entity.");
}
