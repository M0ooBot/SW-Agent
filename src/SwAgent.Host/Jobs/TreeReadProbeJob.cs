#if DEBUG
using System.Diagnostics;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// SPEC/12, Debug only: reads the content of every open document by walking its feature tree and from the feature list, twice each,
/// and reports any difference and the time of each. It reads only: it opens, activates, rebuilds and saves nothing.
/// </summary>
internal static class TreeReadProbeJob
{
    internal const string Name = "treeRead";
    private const int Shown = 20;

    internal static JsonObject Run(ISldWorks app, CancellationToken cancel)
    {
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

    private static JsonObject Compare(ModelDoc2 model, CancellationToken cancel)
    {
        var type = model.GetType();
        var configuration = KitReader.ActiveConfigurationOf(model, DocTypes.FromSolidWorks(type));
        var row = new JsonObject { ["title"] = model.GetTitle(), ["type"] = type };
        try
        {
            var walked = Read(listed: false, out var walkMs, out var reused);
            var listed = Read(listed: true, out var listMs, out var listReused);
            var walkedAgain = Read(listed: false, out var secondWalkMs, out _);
            var listedAgain = Read(listed: true, out var secondListMs, out _);
            row["identical"] = walked.SameAs(listed);
            row["walkStable"] = walked.SameAs(walkedAgain);
            row["listStable"] = listed.SameAs(listedAgain);
            row["features"] = new JsonObject { ["walk"] = walked.Features.Length, ["list"] = listed.Features.Length };
            row["dimensions"] = new JsonObject { ["walk"] = walked.Dimensions.Length, ["list"] = listed.Dimensions.Length };
            row["walkMs"] = Math.Round(Math.Min(walkMs, secondWalkMs), 1);
            row["listMs"] = Math.Round(Math.Min(listMs, secondListMs), 1);
            row["repeatedNames"] = walked.Features.Length - walked.Features.Distinct(StringComparer.Ordinal).Count();
            row["visitsReused"] = new JsonObject { ["walk"] = reused, ["list"] = listReused };
            row["onlyWalk"] = Only(walked, listed);
            row["onlyList"] = Only(listed, walked);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            row["error"] = error.Message;
        }
        return row;

        ReadModelContent Read(bool listed, out double milliseconds, out int reused)
        {
            ReadModelContent.FromFeatureList = listed;
            try
            {
                var started = Stopwatch.GetTimestamp();
                var content = ReadModelContent.Capture(model, configuration, cancel);
                milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                reused = ReadModelContent.LastReused;
                return content;
            }
            finally { ReadModelContent.FromFeatureList = false; }
        }
    }

    // The feature names and dimensions one reading has more of than the other, with their counts, so a repeated visit shows.
    private static JsonArray Only(ReadModelContent content, ReadModelContent other)
    {
        static IEnumerable<string> Rows(ReadModelContent value) => value.Features.Select(name => "feature " + name)
            .Concat(value.Dimensions.Select(row => FormattableString.Invariant($"dimension {row.Name}={row.Value:R}")));
        var remaining = Rows(other).GroupBy(row => row, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(),
            StringComparer.Ordinal);
        var extra = new JsonArray();
        foreach (var row in Rows(content))
        {
            if (remaining.TryGetValue(row, out var count) && count > 0)
                remaining[row] = count - 1;
            else if (extra.Count < Shown)
                extra.Add(row);
        }
        return extra;
    }
}
#endif
