#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Disposable timing fixture and independent COM baselines, on the worker STA.</summary>
internal static class AssemblyTimingJob
{
    private const int Cells = 8;
    private const int Modules = 16;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] FileNames = ["base.SLDPRT", "cap.SLDPRT", "module.SLDASM", "rack.SLDASM"];
    private static PreparedFixtureAuthority? _authority;
    private static string[] _paths = [];
    private static JsonObject? _before;

    internal static JsonObject Run(ISldWorks app, JsonElement args, CancellationToken cancel)
    {
        var generation = FixtureGeneration.Read(app);
        Require(generation == new FixtureGeneration(args.GetProperty("pid").GetInt32(),
            DateTimeOffset.ParseExact(args.GetProperty("started").GetString()!, "O", CultureInfo.InvariantCulture)),
            "The timing fixture requires the pinned SolidWorks generation.");
        return args.GetProperty("action").GetString() switch
        {
            "prepare" => Prepare(app, generation, cancel),
            "inspect" => Inspect(app, generation),
            "close" => Close(app, generation),
            "configurations" => Time(() => Configurations(app, ReadPath(args))),
            "references" => Time(() => References(app, ReadPath(args))),
            "timingBreakdown" => TimingBreakdown(app),
            "snapshot" => Snapshot(app, ReadPath(args), cancel),
            _ => throw new InvalidOperationException("Unknown assembly timing action."),
        };
    }

    private static string ReadPath(JsonElement args)
    {
        var path = args.GetProperty("path").GetString()!;
        Require(Path.IsPathFullyQualified(path), "The baseline requires an explicit assembly path.");
        return path;
    }

    private static JsonObject Time(Func<JsonArray> read)
    {
        var start = Stopwatch.GetTimestamp();
        var rows = read();
        return new JsonObject { ["ms"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds, ["rows"] = rows };
    }

    private static JsonObject TimingBreakdown(ISldWorks app)
    {
        var start = Stopwatch.GetTimestamp();
        _ = ReadSessionStamp.Capture(app);
        _ = ReadSessionStamp.Capture(app);
        var stampMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        var status = StatusReader.Read(app, TimeProvider.System);
        var statusMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var active = status.ActiveDocument ?? throw new InvalidOperationException("The assembly must remain active during timing.");
        start = Stopwatch.GetTimestamp();
        var byPath = app.GetActiveConfigurationName(active.Path);
        var configurationByPathMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Require(byPath == active.Configuration, "The two live configuration APIs disagree.");
        return new JsonObject { ["twoStampsMs"] = stampMs, ["statusMs"] = statusMs, ["configurationByPathMs"] = configurationByPathMs };
    }

    private static JsonObject Snapshot(ISldWorks app, string path, CancellationToken cancel)
    {
        var executor = new VerifiedReadExecutor(app, CallerContext.Windows, cancel);
        double callbackMs = 0;
        var clock = Stopwatch.StartNew();
        var result = executor.Execute([path], _ =>
        {
            var start = Stopwatch.GetTimestamp();
            var rows = Configurations(app, path);
            callbackMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return rows;
        });
        var totalMs = clock.Elapsed.TotalMilliseconds;
        if (result.Error is not null || result.Findings.Count != 0)
            throw new InvalidOperationException("Verified snapshots failed: " + result.ToJson().ToJsonString());
        return new JsonObject { ["ms"] = totalMs - callbackMs, ["callbackMs"] = callbackMs, ["rows"] = result.Value };
    }

    private static JsonObject Prepare(ISldWorks app, FixtureGeneration generation, CancellationToken cancel)
    {
        Require(_authority is null && app.GetDocumentCount() == 0, "Start with an empty dedicated SolidWorks instance.");
        _before = Inventory(app);
        var partTemplate = Template(app, swDocumentTypes_e.swDocPART);
        var assemblyTemplate = Template(app, swDocumentTypes_e.swDocASSEMBLY);
        var folder = Directory.CreateTempSubdirectory("swagent-assembly-timing-");
        var paths = FileNames.Select(name => Path.Combine(folder.FullName, folder.Name + "-" + name)).ToArray();
        var owned = new List<ModelDoc2>();
        var files = new Dictionary<string, FileObjectIdentity>(Paths);
        try
        {
            ModelDoc2 New(string template)
            {
                var created = app.NewDocument(template, 0, 0, 0);
                if (created is ModelDoc2 model)
                {
                    owned.Add(model);
                    return model;
                }
                ComObjects.Release(created);
                throw new InvalidOperationException("The configured template did not create a model.");
            }

            var basePlate = New(partTemplate);
            MeasurementFixtureJob.Extrude(basePlate, [0, 0, 0, .04, .02, .01]);
            Save(basePlate, paths[0], files);
            var cap = New(partTemplate);
            MeasurementFixtureJob.Extrude(cap, [0, 0, 0, .02, .012, .004]);
            Save(cap, paths[1], files);
            var module = New(assemblyTemplate);
            for (var i = 0; i < Cells; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Insert(module, paths[0], i * .06, 0, 0);
                Insert(module, paths[1], i * .06, 0, .01);
            }
            Save(module, paths[2], files);
            var rack = New(assemblyTemplate);
            for (var i = 0; i < Modules; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Insert(rack, paths[2], 0, i * .06, 0);
            }
            Insert(rack, paths[0], 0, Modules * .06, 0);
            Insert(rack, paths[1], .06, Modules * .06, 0);
            Save(rack, paths[3], files);
            _authority = new PreparedFixtureAuthority(generation, files);
            for (var i = 0; i < paths.Length; i++)
                _authority.RecordOpen(generation, paths[i], owned[i]);
            _paths = paths;
            return Inspect(app, generation);
        }
        catch
        {
            // Cleanup is limited to documents returned by NewDocument in this run.
            try
            {
                foreach (var model in owned.AsEnumerable().Reverse())
                {
                    var path = model.GetPathName();
                    if (string.IsNullOrEmpty(path) || files.TryGetValue(path, out var identity) && FileObjectIdentity.Read(path) == identity)
                        app.QuitDoc(model.GetTitle());
                }
            }
            finally
            {
                _authority?.Dispose();
                _authority = null;
                _paths = [];
            }
            throw;
        }
        finally
        {
            foreach (var model in owned)
                ComObjects.Release(model);
        }
    }

    private static string Template(ISldWorks app, swDocumentTypes_e type)
    {
        var template = app.GetDocumentTemplate((int)type, "", 0, 0, 0);
        Require(File.Exists(template), $"A configured {type} template is required.");
        return template;
    }

    private static void Save(ModelDoc2 doc, string path, Dictionary<string, FileObjectIdentity> files)
    {
        Require(!Path.Exists(path), "The scratch destination already exists.");
        var extension = doc.Extension;
        try
        {
            int errors = 0, warnings = 0;
            var saved = extension.SaveAs3(path, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
            if (Paths.Equals(doc.GetPathName(), path) && File.Exists(path))
                files.Add(path, FileObjectIdentity.Read(path));
            Require(saved && errors == 0 && !doc.GetSaveFlag() && files.ContainsKey(path),
                $"Saving the assembly timing fixture failed ({errors}/{warnings}).");
        }
        finally { ComObjects.Release(extension); }
    }

    private static void Insert(ModelDoc2 model, string path, double x, double y, double z)
    {
        var assembly = (AssemblyDoc)model;
        var component = assembly.AddComponent5(path, 0, "", false, "", x, y, z);
        try
        {
            Require(component is not null, "Could not insert " + path);
            if (!component!.IsFixed())
            {
                Require(component.Select4(false, null, false), "Could not select the new component.");
                assembly.FixComponent();
                model.ClearSelection2(true);
                Require(component.IsFixed(), "The new component was not fixed.");
            }
        }
        finally { ComObjects.Release(component); }
    }

    private static JsonObject Inspect(ISldWorks app, FixtureGeneration generation)
    {
        var result = Inventory(app);
        Require((int?)result["openDocuments"] == _paths.Length && Paths.Equals((string?)result["active"], _paths[^1]),
            "Fixture inventory or active assembly changed.");
        var details = new JsonArray();
        long totalBytes = 0;
        foreach (var path in _paths)
        {
            WithOwned(app, generation, path, doc =>
            {
                var selection = (SelectionMgr)doc.SelectionManager;
                try { Require(selection.GetSelectedObjectCount2(-1) == 0, "Fixture selection changed."); }
                finally { ComObjects.Release(selection); }
                var bytes = new FileInfo(path).Length;
                totalBytes += bytes;
                details.Add(new JsonObject { ["path"] = path, ["bytes"] = bytes, ["visible"] = doc.Visible, ["stamp"] = doc.GetUpdateStamp() });
                if (Paths.Equals(path, _paths[^1]))
                {
                    Require(doc.Visible, "The active rack must be visible.");
                    var assembly = (AssemblyDoc)doc;
                    result["topLevel"] = Counts(assembly, 1, 1, Modules);
                    result["allLevels"] = Counts(assembly, Cells * Modules + 1, Cells * Modules + 1, Modules);
                }
            });
        }
        result["files"] = details;
        result["totalBytes"] = totalBytes;
        return result;
    }

    private static JsonNode Counts(AssemblyDoc assembly, int bases, int caps, int modules)
    {
        var items = ComObjects.AsArray(assembly.GetComponents(bases == 1));
        var counts = new SortedDictionary<string, int>(Paths);
        try
        {
            foreach (var item in items)
            {
                var component = item as Component2 ?? throw new InvalidOperationException("Unexpected component handle.");
                Require(component.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentFullyResolved,
                    "Expected every fixture occurrence to be fully resolved.");
                var file = Path.GetFileName(component.GetPathName());
                counts[file] = counts.GetValueOrDefault(file) + 1;
            }
        }
        finally
        {
            foreach (var item in items)
                ComObjects.Release(item);
        }
        Require(counts.Count == 3 && counts.GetValueOrDefault(Path.GetFileName(_paths[0])) == bases
            && counts.GetValueOrDefault(Path.GetFileName(_paths[1])) == caps
            && counts.GetValueOrDefault(Path.GetFileName(_paths[2])) == modules, "Unexpected resolved occurrence topology.");
        return JsonSerializer.SerializeToNode(counts)!;
    }

    private static JsonObject Close(ISldWorks app, FixtureGeneration generation)
    {
        _ = Inspect(app, generation);
        foreach (var path in _paths.Reverse())
            WithOwned(app, generation, path, _ => app.QuitDoc(path));
        _authority!.Dispose();
        _authority = null;
        _paths = [];
        var after = Inventory(app);
        Require(JsonNode.DeepEquals(_before, after), "The initial inventory or visibility defaults were not restored.");
        return after;
    }

    private static void WithOwned(ISldWorks app, FixtureGeneration generation, string path, Action<ModelDoc2> action)
    {
        var authority = _authority ?? throw new InvalidOperationException("The assembly timing fixture is not open.");
        var doc = FindOpen(app, path);
        try
        {
            authority.Act(generation, path, doc, () =>
            {
                Require(!doc.GetSaveFlag(), "A fixture document is dirty.");
                action(doc);
                return true;
            });
        }
        finally { ComObjects.Release(doc); }
    }

    private static JsonObject Inventory(ISldWorks app)
    {
        var active = app.ActiveDoc;
        try
        {
            return new JsonObject
            {
                ["revision"] = app.RevisionNumber(),
                ["openDocuments"] = app.GetDocumentCount(),
                ["active"] = (active as ModelDoc2)?.GetPathName(),
                ["partVisible"] = app.GetDocumentVisible((int)swDocumentTypes_e.swDocPART),
                ["assemblyVisible"] = app.GetDocumentVisible((int)swDocumentTypes_e.swDocASSEMBLY),
                ["drawingVisible"] = app.GetDocumentVisible((int)swDocumentTypes_e.swDocDRAWING),
            };
        }
        finally { ComObjects.Release(active); }
    }

    private static ModelDoc2 FindOpen(ISldWorks app, string path)
    {
        var loaded = app.GetOpenDocumentByName(path);
        if (loaded is ModelDoc2 model)
            return model;
        ComObjects.Release(loaded);
        throw new InvalidOperationException("Fixture document is not open: " + path);
    }

    private static JsonArray Configurations(ISldWorks app, string path)
    {
        var model = FindOpen(app, path);
        try
        {
            Require(Paths.Equals(path, model.GetPathName()), "SolidWorks returned a different open document.");
            var manager = model.ConfigurationManager;
            try
            {
                var active = manager.ActiveConfiguration;
                try
                {
                    var activeName = active.Name;
                    var rows = new JsonArray();
                    foreach (var name in ComObjects.AsStrings(model.GetConfigurationNames()))
                    {
                        var item = (Configuration)model.GetConfigurationByName(name);
                        try
                        {
                            var parent = item.IsDerived() ? (Configuration?)item.GetParent() : null;
                            try { rows.Add(new JsonArray(name, name == activeName, parent?.Name)); }
                            finally { ComObjects.Release(parent); }
                        }
                        finally { ComObjects.Release(item); }
                    }
                    return rows;
                }
                finally { ComObjects.Release(active); }
            }
            finally { ComObjects.Release(manager); }
        }
        finally { ComObjects.Release(model); }
    }

    private static JsonArray References(ISldWorks app, string path)
    {
        var data = ComObjects.AsStrings(app.GetDocumentDependencies2(path, true, false, false));
        var seen = new HashSet<string>(Paths);
        var rows = new JsonArray();
        for (var i = 0; i + 1 < data.Length; i += 2)
        {
            var reference = data[i + 1];
            if (data[i].Contains('^', StringComparison.Ordinal) || reference.Length == 0 || !seen.Add(reference))
                continue;
            var type = Path.GetExtension(reference).Equals(".sldprt", StringComparison.OrdinalIgnoreCase) ? "part" : "assembly";
            rows.Add(new JsonArray(reference, type, File.Exists(reference)));
        }
        return rows;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
#endif
