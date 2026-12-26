#if DEBUG
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Journal;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// SPEC/12, Debug only: reads every open document with each reader and with the cheaper one that may replace it, twice each, and
/// reports every difference, the time of each, and a hash of what the cheaper one read, so a caller can tell whether it moved
/// after a change. It reads only: it opens, activates, rebuilds and saves nothing.
/// </summary>
internal static class CheapReadsJob
{
    internal const string Name = "cheapReads";
    private const int Shown = 200;

    internal static JsonObject Run(ISldWorks app, CancellationToken cancel)
    {
        // As the reads of a write are made (SPEC/12). Without it each call costs several times more with many documents open.
        using var flag = JobCommandScope.Reads();
        var documents = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var rows = new JsonArray();
            foreach (var model in documents.OfType<ModelDoc2>())
                rows.Add(Compare(model, cancel));
            return new JsonObject { ["documents"] = rows };
        }
        finally
        {
            foreach (var document in documents)
                ComObjects.Release(document);
        }
    }

    internal static JsonObject Compare(ModelDoc2 model, CancellationToken cancel)
    {
        var type = DocTypes.FromSolidWorks(model.GetType());
        var configuration = KitReader.ActiveConfigurationOf(model, type);
        var row = new JsonObject
        {
            ["title"] = model.GetTitle(), ["path"] = model.GetPathName(), ["type"] = type.ToString(),
        };

        // The capture's content: the tree walk, and the listed top level.
        // As a write's capture decides it: a drawing keeps the tree walk.
        var listed = ReadModelContent.ListsTopLevel(type);
        row["featureList"] = Attempt(FeatureList);
        row["featureList"]!["listed"] = listed;
        row["topLevel"] = Attempt(() => TopLevel(model));
        row["kinds"] = Attempt(() => Kinds(model, cancel));
        if (type == DocType.Part && configuration is not null)
        {
            row["oneWalk"] = Attempt(OneWalk);
            row["sketchArrays"] = Attempt(SketchArrays);
        }

        if (type == DocType.Assembly)
        {
            row["mateTable"] = Attempt(MateTable);
            // Again with every face end sent to the part's face list, both readers alike.
            AgentAssemblySnapshot.SearchFaceLists = true;
            try { row["mateTableFaces"] = Attempt(MateTable); }
            finally { AgentAssemblySnapshot.SearchFaceLists = false; }
        }

        return row;

        // A listed read that got no list walked the tree instead, and read nothing of its own.
        JsonObject FeatureList()
        {
            var before = ReadModelContent.ListFallbacks;
            var result = Both(
                () => Serialized(ReadModelContent.Capture(model, configuration, cancel)),
                () => Serialized(ReadModelContent.Capture(model, configuration, cancel, topLevelList: listed)));
            return FailFallbacks(result, ReadModelContent.ListFallbacks - before);
        }

        static JsonObject FailFallbacks(JsonObject result, int fellBack)
        {
            result["fellBack"] = fellBack;
            if (fellBack != 0 && result["refused"] is null)
                result["same"] = false;
            return result;
        }

        // A walk that gave way to the two walks read nothing of its own, so where the two walks read the document that fails.
        JsonObject OneWalk()
        {
            var before = AgentDocuments.OneWalkFallbacks;
            var old = "";
            var result = Both(() => old = Checkpoint(CheaperRead.None), () => Checkpoint(CheaperRead.OneWalk));
            result["movedSinceLast"] = MovedSinceLast(model.GetPathName(), old);
            return FailFallbacks(result, AgentDocuments.OneWalkFallbacks - before);
        }

        JsonObject MateTable()
        {
            // Only the table's own reads are counted: the old reader searches the faces too.
            var searches = 0;
            var result = Both(() => Snapshot(CheaperRead.None), () =>
            {
                var before = AgentAssemblySnapshot.FaceListSearches;
                var read = Snapshot(CheaperRead.MateTable);
                searches += AgentAssemblySnapshot.FaceListSearches - before;
                return read;
            });
            result["faceListSearches"] = searches;
            return result;
        }

        string Checkpoint(CheaperRead reader)
        {
            using var use = CheaperReads.Use(reader);
            return AgentDocuments.ReadCheckpointContent(model, configuration!, cancel, ownedArtifact: true);
        }

        string Snapshot(CheaperRead reader)
        {
            using var use = CheaperReads.Use(reader);
            var snapshot = AgentAssemblySnapshot.Read(model, cancel);
            // The bytes the fingerprint is taken of.
            return JsonSerializer.Serialize(snapshot, AgentWritePreflight.Wire);
        }

        // The array reading writes its rows in another form, so it is not compared with the object reading as text. The report
        // reads every covered sketch both ways instead.
        JsonObject SketchArrays()
        {
            string Protected(bool arrays)
            {
                using var use = CheaperReads.Use(CheaperRead.None);
                return AgentDocuments.ReadAssemblyPartContent(model, configuration!, model.GetTitle(), SplineRecord.Exact, cancel, arrays);
            }

            var (old, oldMs) = Timed(() => Protected(false));
            var (oldAgain, oldAgainMs) = Timed(() => Protected(false));
            var (read, newMs) = Timed(() => Protected(true));
            var (again, againMs) = Timed(() => Protected(true));
            var report = LivePartStructure.ArrayReport = new();
            string checkedRead;
            try { checkedRead = Timed(() => Protected(true)).Read; }
            finally { LivePartStructure.ArrayReport = null; }
            var byObject = new JsonObject();
            foreach (var (sketch, reason) in report.ByObject)
                byObject[sketch] = reason;
            var unstable = Refused(read) || Refused(again) ? (Count: 0, Paths: new JsonArray()) : Differences(read, again);
            return new JsonObject
            {
                ["same"] = report.DifferenceCount == 0 && Refused(old) == Refused(read) && (!Refused(old) || old == read),
                ["refused"] = Refused(old) ? old : null,
                ["oldStable"] = old == oldAgain,
                ["newStable"] = read == again && read == checkedRead,
                ["oldMs"] = Math.Min(oldMs, oldAgainMs),
                ["newMs"] = Math.Min(newMs, againMs),
                ["oldHash"] = Hash(old),
                ["newHash"] = Hash(read),
                ["sketchesByArray"] = new JsonArray([.. report.ByArray.Select(name => (JsonNode)name)]),
                ["sketchesByObject"] = byObject,
                ["differenceCount"] = report.DifferenceCount,
                ["differences"] = new JsonArray([.. report.Differences.Select(text => (JsonNode)text)]),
                ["unstableRows"] = unstable.Paths,
            };
        }
    }

    // What the reader in use last read of each saved part in this worker, to name a value that moves between two comparisons.
    private static readonly Dictionary<string, string> LastRead = new(StringComparer.OrdinalIgnoreCase);

    private static string? MovedSinceLast(string path, string read)
    {
        if (path.Length == 0 || Refused(read))
            return null;
        var moved = LastRead.TryGetValue(path, out var last) && last != read
            ? AgentDocuments.FirstContentDifference(last, read, includeSketchName: true)
            : null;
        LastRead[path] = read;
        return moved;
    }

    // Which kinds of thing the document holds, so that a live run can require each kind to have been compared.
    private static JsonObject Kinds(ModelDoc2 model, CancellationToken cancel)
    {
        var types = new SortedSet<string>(StringComparer.Ordinal);
        Walk(model.FirstFeature(), sub: false, depth: 0);
        var row = new JsonObject { ["featureTypes"] = new JsonArray([.. types.Select(type => (JsonNode)type)]) };
        if (model is PartDoc part)
        {
            var sheets = ComObjects.AsArray(part.GetBodies2((int)SolidWorks.Interop.swconst.swBodyType_e.swSheetBody, false));
            row["surfaceBodies"] = sheets.Length;
            foreach (var body in sheets)
                ComObjects.Release(body);
        }

        if (model is AssemblyDoc assembly)
        {
            var components = ComObjects.AsArray(assembly.GetComponents(false));
            row["suppressedComponents"] = components.OfType<Component2>().Count(component => component.GetSuppression2() == 0);
            foreach (var component in components)
                ComObjects.Release(component);
        }

        return row;

        void Walk(object? current, bool sub, int depth)
        {
            while (current is Feature feature && depth < 64)
            {
                cancel.ThrowIfCancellationRequested();
                types.Add(feature.GetTypeName2());
                Walk(feature.GetFirstSubFeature(), sub: true, depth + 1);
                current = sub ? feature.GetNextSubFeature() : feature.GetNextFeature();
                ComObjects.Release(feature);
            }
        }
    }

    // Where the listed top level and the walk's own differ, by name: what explains a difference of the two readings.
    private static JsonObject TopLevel(ModelDoc2 model)
    {
        var walked = new List<string>();
        for (var item = model.FirstFeature() as Feature; item is not null;)
        {
            walked.Add(item.Name);
            var next = item.GetNextFeature() as Feature;
            ComObjects.Release(item);
            item = next;
        }

        var manager = model.FeatureManager;
        object?[] listed = [];
        try
        {
            listed = ComObjects.AsArray(manager.GetFeatures(true));
            var names = listed.OfType<Feature>().Select(feature => feature.Name).ToList();
            return new JsonObject
            {
                ["walkOnly"] = new JsonArray([.. walked.Except(names, StringComparer.Ordinal).Select(name => (JsonNode)name)]),
                ["listOnly"] = new JsonArray([.. names.Except(walked, StringComparer.Ordinal).Select(name => (JsonNode)name)]),
            };
        }
        finally
        {
            foreach (var item in listed)
                ComObjects.Release(item);
            ComObjects.Release(manager);
        }
    }

    private static JsonObject Attempt(Func<JsonObject> read)
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return new JsonObject { ["error"] = error.Message };
        }
    }

    private static string Serialized(ReadModelContent content) => JsonSerializer.Serialize(content);

    // Old and new in turn, twice; the best time of each, so what SolidWorks does once on a first read is not counted.
    private static JsonObject Both(Func<string> old, Func<string> cheaper)
    {
        var (first, oldMs) = Timed(old);
        var (read, newMs) = Timed(cheaper);
        var (second, oldAgainMs) = Timed(old);
        var (again, newAgainMs) = Timed(cheaper);
        var differences = !Refused(first) && !Refused(read) ? Differences(first, read)
            : first == read ? (0, new JsonArray()) : (1, new JsonArray((JsonNode)$"{Short(first)} -> {Short(read)}"));
        return new JsonObject
        {
            ["same"] = first == read,
            ["oldStable"] = first == second,
            ["newStable"] = read == again,
            ["oldMs"] = Math.Min(oldMs, oldAgainMs),
            ["newMs"] = Math.Min(newMs, newAgainMs),
            ["oldHash"] = Hash(first),
            ["newHash"] = Hash(read),
            ["differenceCount"] = differences.Item1,
            ["differences"] = differences.Item2,
            // A reader that refuses the document: the cheaper one must refuse it in the same words.
            ["refused"] = Refused(first) ? first : null,
        };

        static string Short(string text) => text.Length <= 300 ? text : text[..300] + "...";
    }

    private const string RefusalPrefix = "refused: ";

    private static bool Refused(string read) => read.StartsWith(RefusalPrefix, StringComparison.Ordinal);

    private static (string Read, double Ms) Timed(Func<string> read)
    {
        var started = Stopwatch.GetTimestamp();
        string text;
        try { text = read(); }
        catch (Exception error) when (error is IOException or InvalidOperationException) { text = RefusalPrefix + error.Message; }
        return (text, Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1));
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Every place where two JSON texts differ, the first <see cref="Shown"/> of them listed with both values.</summary>
    internal static (int Count, JsonArray Paths) Differences(string old, string cheaper)
    {
        var (count, paths) = (0, new JsonArray());
        Walk(JsonNode.Parse(old), JsonNode.Parse(cheaper), "$");
        return (count, paths);

        void Walk(JsonNode? left, JsonNode? right, string path)
        {
            if (left is JsonObject before && right is JsonObject after)
            {
                foreach (var key in before.Select(pair => pair.Key).Union(after.Select(pair => pair.Key), StringComparer.Ordinal))
                    Walk(before[key], after[key], path + "." + key);
            }
            else if (left is JsonArray first && right is JsonArray second)
            {
                for (var index = 0; index < Math.Max(first.Count, second.Count); index++)
                    Walk(index < first.Count ? first[index] : null, index < second.Count ? second[index] : null,
                        FormattableString.Invariant($"{path}[{index}]"));
            }
            else if (!JsonNode.DeepEquals(left, right) && ++count <= Shown)
            {
                paths.Add($"{path}: {Text(left)} -> {Text(right)}");
            }
        }

        static string Text(JsonNode? node)
        {
            var text = node?.ToJsonString() ?? "nothing";
            return text.Length <= 120 ? text : text[..120] + "...";
        }
    }
}
#endif
