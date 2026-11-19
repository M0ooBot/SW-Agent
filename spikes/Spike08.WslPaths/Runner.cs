using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike08;

/// <summary>Where one set of fixtures is measured: a folder, how its files got there, and the files themselves.</summary>
/// <param name="Name">"c", "wsl" or "wsl-alias".</param>
/// <param name="How">"created" (Fixtures.Create saved them there), "copied" (whole files copied from C:\, because
/// creating them there failed) or "alias" (the WSL folder again, through the other UNC host name).</param>
/// <param name="Components">The assembly's three component files, as this location spells them.</param>
internal sealed record Location(string Name, string Folder, string How, string Part, string Assembly, string Drawing, IReadOnlyList<string> Components)
{
    /// <summary>The same files spelled under another folder (a WSL folder through its other host name, or a copy).</summary>
    public Location In(string name, string folder, string how)
    {
        string Moved(string path) => Path.Combine(folder, Path.GetFileName(path));
        return new Location(name, folder, how, Moved(Part), Moved(Assembly), Moved(Drawing), Components.Select(Moved).ToList());
    }

    public static Location Of(string name, string how, FixtureSet set) =>
        new(name, set.Folder, how, set.Part, set.Assembly, set.Drawing, [set.Part, set.PartB, set.ThirdPart]);
}

/// <summary>
/// Spike 8 (SPEC/00 spike 8). Fixtures, each set in a fresh SolidWorks: with <c>--fixtures shared</c> (the first run),
/// <c>Fixtures.Create</c> into a fresh folder on C:\ and into a fresh folder under the WSL home through its
/// <c>\\wsl.localhost\...</c> path, both WSL spellings then measuring the same files; with <c>--fixtures per-location</c>
/// (the follow-up re-run, P8-3), one set per location, built through that location's own spelling in its own fresh
/// folder just before it is measured, so the location measured first has nothing of this run beside it (and with
/// <c>--unique-names</c>, no file of the same name anywhere). Then, in a fresh SolidWorks per location, in
/// <c>--order</c>, for each of the part, the assembly (whose components live in that folder) and the drawing: open,
/// rebuild, save (after a custom
/// property change), SaveAs, close and reopen the SaveAs copy, then open / rebuild / close again for timings. Every
/// error code and time is logged as an <c>op</c> event; the summary compares the medians per location. Every session
/// logs SolidWorks' referenced-document search settings first, every open names its load warnings (an
/// <c>open.idMismatch</c> event for each IdMismatch), and each location logs which other folders hold files named
/// like its components.
/// Safety: both folders are made fresh and claimed (OwnDocuments); the WSL one also under its other host name. Every
/// save and close goes through <see cref="OwnOnly"/>, so nothing is saved or closed while a document the spike did not
/// make is open. No file is ever written by anything but SolidWorks, except whole-file copies of the spike's own
/// fixtures (only if SolidWorks could not create them on WSL) and a scratch file for the plain-I/O baseline.
/// </summary>
internal sealed class Runner(Options o, JsonLog log, Sta sta, string runId, string runDir, CancellationToken ct)
{
    public const string SummaryFile = "spike08-summary.json";
    private const string PropertyName = "SwAgentSpike08";

    private readonly JsonArray _ops = [];
    private readonly JsonObject _summary = new() { ["runId"] = runId, ["started"] = JsonLog.Now() };
    private SwSession? _sw;
    private string[] _closeFolders = [];

    private SwSession Sw => _sw ?? throw new InvalidOperationException("SolidWorks is not running.");

    private TimeSpan CallTimeout => TimeSpan.FromMinutes(o.CallTimeoutMinutes);

    public async Task<int> Run()
    {
        _summary["options"] = JsonLog.ToNode(o);
        string wslRoot = o.WslRoot.TrimEnd('\\');
        string wslFolder = Path.Combine(wslRoot, runId);
        string cFolder = SpikePaths.FixturesFolder(runId);
        log.Event("run.begin", new { runId, runDir, wslRoot, wslFolder, cFolder, options = o });
        if (!Directory.Exists(wslRoot))
        {
            throw new DirectoryNotFoundException(
                $"{wslRoot} is not there: is the WSL distro running, and does the folder exist? (From WSL: mkdir -p the folder first.)");
        }
        if (Directory.Exists(wslFolder)) throw new IOException($"{wslFolder} exists already; the spike only writes into a new folder.");

        try
        {
            _sw = await SwSession.Start(sta, log, o.Policy, runId, o.Version, ct: ct);
            await LogSearchSettings("the first instance");
            if (o.FixturesPerLocation) await PerLocation(wslFolder, cFolder);
            else await Shared(wslFolder, cFolder);
            _summary["ops"] = _ops;
            _summary["medians"] = Medians();
            _summary["outcome"] = "completed";
            return 0;
        }
        catch (Exception ex)
        {
            _summary["outcome"] = $"failed: {ex.GetType().Name}: {ex.Message}";
            _summary["ops"] = _ops.DeepClone();
            throw;
        }
        finally
        {
            if (_sw is not null)
            {
                try { await _sw.Stop(); }
                catch (Exception ex) { log.Event("sw.stopFailed", new { pid = _sw.Pid, error = ex.Message }); }
            }
            _summary["finished"] = JsonLog.Now();
            await File.WriteAllTextAsync(Path.Combine(runDir, SummaryFile), _summary.ToJsonString(new() { WriteIndented = true }), CancellationToken.None);
            log.Event("run.summary", new { file = Path.Combine(runDir, SummaryFile) });
        }
    }

    // ---- fixtures --------------------------------------------------------------------------------

    private FixtureOptions Light(string location) => new()
    {
        HeavyFirstPerSide = 20,
        HeavyAttempts = 1,
        FilePrefix = o.UniqueNames ? $"{runId}-{location}-" : "",
    };

    /// <summary>
    /// The first run's layout: fixtures on C:\ (built in the first instance), then on WSL through --wsl-root's spelling
    /// (in a fresh one; copied whole from C:\ if SolidWorks cannot save there); "wsl-alias" is the same WSL folder
    /// through the other host name. Then each location in --order, in a fresh instance.
    /// </summary>
    private async Task Shared(string wslFolder, string cFolder)
    {
        var cSet = await CreateFixtures("c", cFolder, Light("c"));
        // A fresh instance per location, for the build and for each measurement, so that nothing a location reads
        // or resolves can come from an earlier location's session: the locations hold files of the same names.
        // (The first real run's WSL assembly, opened through \\wsl.localhost, loaded its parts from the C:\ folder;
        // it still did with a fresh instance per location, so the session is not why. The stored references are
        // logged before each assembly's first open.)
        await Restart("a fresh instance for the WSL fixtures, holding nothing from the C:\\ build");
        var wslSet = await TryCreateFixtures("wsl", wslFolder, Light("wsl"));

        var all = new List<Location> { Location.Of("c", "created", cSet) };
        Location? wsl = wslSet is not null ? Location.Of("wsl", "created", wslSet)
            : CopyFixturesToWsl(cSet, wslFolder) is { } copied ? Location.Of("c", "created", cSet).In("wsl", copied, "copied") : null;
        if (wsl is not null)
        {
            all.Add(wsl);
            string alias = WslPaths.Alias(wsl.Folder);
            OwnDocuments.ClaimFolder(alias); // the same fresh folder, reached through the other host name
            all.Add(wsl.In("wsl-alias", alias, "alias"));
        }
        // Every close covers every location: a document opened through one spelling may report the other, and the
        // copied assembly may load its parts from C:\.
        _closeFolders = all.SelectMany(l => Spellings(l.Folder)).Append(cFolder).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _summary["locations"] = JsonLog.ToNode(all);
        _summary["ioBaseline"] = JsonLog.ToNode(all.Where(l => l.How != "alias").Select(IoBaseline).ToList());

        foreach (var location in o.Order.Select(name => all.FirstOrDefault(l => l.Name == name)).OfType<Location>())
        {
            await Restart($"a fresh instance for the {location.Name} measurements, no other location's folder accessed");
            if (!await Measure(location)) break; // SolidWorks stopped answering: measure nothing more
        }
    }

    /// <summary>
    /// The follow-up re-run's layout (P8-3): per location in --order, a fresh instance builds that location's own
    /// fixtures through its own spelling, in its own fresh folder (C:\: the run's fixtures folder; WSL: <c>wsl</c> and
    /// <c>wsl-alias</c> under the run's WSL folder, the latter made and measured through the other host name); then a
    /// fresh instance measures it. Nothing of a later location exists while an earlier one is built or measured.
    /// </summary>
    private async Task PerLocation(string wslFolder, string cFolder)
    {
        Directory.CreateDirectory(wslFolder);
        foreach (var spelling in Spellings(wslFolder)) OwnDocuments.ClaimFolder(spelling);
        var folders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["c"] = cFolder,
            ["wsl"] = Path.Combine(wslFolder, "wsl"),
            ["wsl-alias"] = WslPaths.Alias(Path.Combine(wslFolder, "wsl-alias")),
        };
        _closeFolders = folders.Values.SelectMany(Spellings).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _summary["folders"] = JsonLog.ToNode(folders);
        var measured = new JsonArray();
        var baselines = new JsonArray();
        _summary["locations"] = measured;
        _summary["ioBaseline"] = baselines;
        bool first = true;
        foreach (string name in o.Order)
        {
            if (!first) await Restart($"a fresh instance for the {name} fixtures, holding nothing from an earlier location");
            first = false;
            var set = await TryCreateFixtures(name, folders[name], Light(name));
            if (set is null) continue; // logged as a failed op; nothing to measure there
            var location = Location.Of(name, "created", set);
            measured.Add(JsonLog.ToNode(location));
            if (name != "wsl-alias") baselines.Add(JsonLog.ToNode(IoBaseline(location)));
            await Restart($"a fresh instance for the {name} measurements");
            if (!await Measure(location)) break; // SolidWorks stopped answering: measure nothing more
        }
    }

    /// <summary>A folder and, for a WSL folder, the same folder through the other host name.</summary>
    private static IEnumerable<string> Spellings(string folder) =>
        WslPaths.Split(folder) is null ? [folder] : [folder, WslPaths.Alias(folder)];

    private async Task<FixtureSet> CreateFixtures(string where, string folder, FixtureOptions options)
    {
        var clock = Stopwatch.StartNew();
        var set = await Fixtures.Create(Sw, folder, log, options, ct);
        Op(where, "created", "fixtures", "create", 1, true, clock.Elapsed.TotalSeconds, new { folder, set.LeftOpen });
        return set;
    }

    /// <summary>Fixtures.Create on WSL; a failure is a result (logged as a failed op), not the end of the run.</summary>
    private async Task<FixtureSet?> TryCreateFixtures(string where, string folder, FixtureOptions options)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            return await CreateFixtures(where, folder, options);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Op(where, "created", "fixtures", "create", 1, false, clock.Elapsed.TotalSeconds,
                new { folder, error = ex.Message, type = ex.GetType().FullName, stack = ex.ToString() });
            return null;
        }
    }

    /// <summary>
    /// Only when SolidWorks could not create the fixtures on WSL: copies the C:\ fixtures there as whole files (as a
    /// user would), into a fresh folder of their own, so opening from WSL is still measured. Returns that folder, or
    /// null if even that failed. The assembly's references still name the C:\ files; which ones SolidWorks loads is
    /// logged with the assembly's components.
    /// </summary>
    private string? CopyFixturesToWsl(FixtureSet cSet, string wslFolder)
    {
        string target = Path.Combine(wslFolder, "copied");
        try
        {
            if (Directory.Exists(target)) throw new IOException($"{target} exists already.");
            Directory.CreateDirectory(target);
            OwnDocuments.ClaimFolder(target);
            var files = new[] { cSet.Part, cSet.PartB, cSet.ThirdPart, cSet.Assembly, cSet.Drawing };
            foreach (var file in files) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: false);
            log.Event("fixtures.copiedToWsl", new { target, files = files.Select(Path.GetFileName).ToArray() });
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("fixtures.copyToWslFailed", new { target, error = ex.Message });
            return null;
        }
    }

    /// <summary>Plain file I/O on the location, for context: an 8 MB scratch file written, read and deleted.</summary>
    private object IoBaseline(Location location)
    {
        string path = Path.Combine(location.Folder, "io-baseline.tmp");
        var data = new byte[8 * 1024 * 1024];
        Random.Shared.NextBytes(data);
        try
        {
            var clock = Stopwatch.StartNew();
            File.WriteAllBytes(path, data);
            double write = clock.Elapsed.TotalSeconds;
            clock.Restart();
            _ = File.ReadAllBytes(path);
            double read = clock.Elapsed.TotalSeconds;
            File.Delete(path);
            var result = new { location = location.Name, megabytes = 8, writeSeconds = write, readSeconds = read };
            log.Event("io.baseline", result);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("io.baselineFailed", new { location = location.Name, error = ex.Message });
            return new { location = location.Name, error = ex.Message };
        }
    }

    private async Task Restart(string reason)
    {
        log.Event("sw.restart", new { reason });
        var old = _sw;
        _sw = null;
        if (old is not null) await old.Stop();
        ct.ThrowIfCancellationRequested();
        _sw = await SwSession.Start(sta, log, o.Policy, runId, o.Version, ct: ct);
        await LogSearchSettings(reason);
    }

    // ---- measurements ------------------------------------------------------------------------------

    /// <summary>Measures one location. Returns false when SolidWorks stopped answering (a call timed out): the run
    /// then measures nothing more, and Stop asks the user about that SolidWorks.</summary>
    private async Task<bool> Measure(Location location)
    {
        log.Event("location.begin", new { location, sameNamedElsewhere = SameNamedElsewhere(location) });
        foreach (string path in new[] { location.Part, location.Assembly, location.Drawing })
        {
            try
            {
                for (int repeat = 1; repeat <= o.Repeats; repeat++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!await Cycle(location, path, repeat)) break;
                }
            }
            catch (TimeoutException)
            {
                var windows = Win32Windows.TopLevelOf(Sw.Pid, visibleOnly: true);
                log.Event("location.abandoned", new
                {
                    location = location.Name,
                    path,
                    reason = $"a SolidWorks call took longer than {o.CallTimeoutMinutes} min; the spike never answers a SolidWorks box",
                    windows,
                });
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SolidWorksUnavailableException)
            {
                log.Event("location.docFailed", new { location = location.Name, path, error = ex.Message, stack = ex.ToString() });
                await Close(location, path, 0);
            }
        }
        if (WslPaths.Split(location.Assembly) is not null) await OtherSpelling(location);
        return true;
    }

    /// <summary>
    /// After a WSL location's measurements: its assembly opened once more through the other host name (the file and its
    /// stored references unchanged), so the run shows whether a file saved through one spelling resolves its components
    /// when opened through the other, as a user's Explorer double-click on <c>\\wsl.localhost\…</c> would open it.
    /// </summary>
    private async Task OtherSpelling(Location location)
    {
        string path = WslPaths.Alias(location.Assembly);
        try
        {
            var stored = await Call(app => StoredReferences(app, path));
            Op(location, path, "otherSpelling.storedReferences", 1, stored.Count > 0, 0, new { stored });
            var open = await Call(app => Docs.Open(app, path, swOpenDocOptions_e.swOpenDocOptions_Silent));
            Op(location, path, "otherSpelling.open", 1, open.Ok, open.Seconds, Opened(location, open));
            if (open.Ok && open.Title is not null)
            {
                var components = await Call(app => Docs.Components(app, open.Title)) ?? [];
                string root = Path.GetDirectoryName(path)!.TrimEnd('\\') + "\\";
                Op(location, path, "otherSpelling.components", 1, components.Count > 0 && components.All(c => c.Resolved == true), 0, new
                {
                    components,
                    allInThisFolder = components.All(c => c.PathName.StartsWith(root, StringComparison.OrdinalIgnoreCase)),
                });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SolidWorksUnavailableException and not TimeoutException)
        {
            log.Event("location.otherSpellingFailed", new { location = location.Name, path, error = ex.Message });
        }
        await Close(location, path, 1);
    }

    /// <summary>One open → (components) → rebuild → [save → SaveAs] → close cycle; the first also reopens the SaveAs
    /// copy. Returns false when the open failed (no point repeating it).</summary>
    private async Task<bool> Cycle(Location location, string path, int repeat)
    {
        if (repeat == 1 && Docs.TypeOf(path) == (int)swDocumentTypes_e.swDocASSEMBLY)
        {
            // The references as the file stores them, read before the open: which paths SolidWorks starts its search
            // from, to compare with the components it then loads.
            var stored = await Call(app => StoredReferences(app, path));
            Op(location, path, "storedReferences", repeat, stored.Count > 0, 0, new { stored });
        }

        var open = await Call(app => Docs.Open(app, path, swOpenDocOptions_e.swOpenDocOptions_Silent));
        Op(location, path, "open", repeat, open.Ok, open.Seconds, Opened(location, open));
        if (!open.Ok || open.Title is null)
        {
            await Close(location, path, repeat);
            return false;
        }

        if (Docs.TypeOf(path) == (int)swDocumentTypes_e.swDocASSEMBLY)
        {
            var components = await Call(app => Docs.Components(app, open.Title)) ?? [];
            string root = location.Folder.TrimEnd('\\') + "\\";
            Op(location, path, "components", repeat, components.Count > 0 && components.All(c => c.Resolved == true), 0, new
            {
                components,
                allInThisFolder = components.All(c => c.PathName.StartsWith(root, StringComparison.OrdinalIgnoreCase)),
            });
        }

        var rebuild = await Call(app => Rebuild(app, open.Title));
        Op(location, path, "rebuild", repeat, rebuild.Ok, rebuild.Seconds, rebuild);

        string? copy = null;
        if (repeat == 1)
        {
            var save = await OwnOnly.Run(Sw, "spike 8 saving its own fixture", app => Save(app, open.Title), CallTimeout, ct);
            Op(location, path, "save", repeat, save.Ok, save.Seconds, save);

            copy = Path.Combine(location.Folder, $"{Path.GetFileNameWithoutExtension(path)}-saveas-{location.Name}{Path.GetExtension(path)}");
            string target = copy;
            var saveAs = await OwnOnly.Run(Sw, "spike 8 saving its own fixture under a new name", app => SaveAs(app, open.Title, target), CallTimeout, ct);
            Op(location, path, "saveAs", repeat, saveAs.Ok, saveAs.Seconds, saveAs);
            if (!saveAs.Ok) copy = null;
        }

        await Close(location, path, repeat);

        if (copy is not null)
        {
            var reopen = await Call(app => Docs.Open(app, copy, swOpenDocOptions_e.swOpenDocOptions_Silent));
            Op(location, copy, "reopenSaveAs", repeat, reopen.Ok, reopen.Seconds, Opened(location, reopen));
            await Close(location, copy, repeat);
        }
        return true;
    }

    private async Task Close(Location location, string path, int repeat)
    {
        var (left, seconds) = await OwnOnly.Run(Sw, "spike 8 closing its own fixtures", app =>
        {
            var clock = Stopwatch.StartNew();
            var stillOpen = OwnOnly.CloseUnder(app, _closeFolders);
            return (stillOpen, clock.Elapsed.TotalSeconds);
        }, CallTimeout, ct);
        Op(location, path, "close", repeat, left.Count == 0, seconds, new { leftOpen = left });
    }

    private Task<T> Call<T>(Func<ISldWorks, T> work) => Sw.Run(work).WaitAsync(CallTimeout, ct);

    /// <summary>An open's result for the log, its load warnings named; an IdMismatch (a referenced file SolidWorks
    /// loaded is not the one the document was saved with) is also logged as its own <c>open.idMismatch</c> event.</summary>
    private object Opened(Location location, OpenResult open)
    {
        var names = Enum.GetValues<swFileLoadWarning_e>().Where(w => (open.Warnings & (int)w) != 0).Select(w => w.ToString()).ToList();
        if ((open.Warnings & (int)swFileLoadWarning_e.swFileLoadWarning_IdMismatch) != 0)
            log.Event("open.idMismatch", new { location = location.Name, open.Path, open.Warnings, names });
        return new { open.Path, open.Ok, open.Seconds, open.Errors, open.Warnings, warningNames = names, open.Title, open.PathName, open.ReadOnly, open.Visible };
    }

    /// <summary>SolidWorks' settings for finding referenced documents (Tools > Options > External References and File
    /// Locations > Referenced Documents), read in the session just started, logged and kept in the summary.</summary>
    private async Task LogSearchSettings(string session)
    {
        var settings = await Call(app =>
        {
            bool Toggle(swUserPreferenceToggle_e t) => app.GetUserPreferenceToggle((int)t);
            return new
            {
                session,
                searchFileLocationsForExternalReferences = Toggle(swUserPreferenceToggle_e.swUseFolderSearchRules),
                includeSubFolders = Toggle(swUserPreferenceToggle_e.swExtRefIncludeSubFolders),
                excludeActiveFoldersAndRecentSaveLocations = Toggle(swUserPreferenceToggle_e.swExtRefExcludeActiveFoldersAndRecentSaveLocations),
                loadReferencedDocumentsInMemory = Toggle(swUserPreferenceToggle_e.swExtRefLoadRefDocsInMemory),
                openReferencedDocumentsReadOnly = Toggle(swUserPreferenceToggle_e.swExtRefOpenReadOnly),
                noPromptOrSave = Toggle(swUserPreferenceToggle_e.swExtRefNoPromptOrSave),
                externalReferencesDisabled = Toggle(swUserPreferenceToggle_e.swExternalReferencesDisable),
                loadExternalReferences = ((swLoadExternalReferences_e)app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swLoadExternalReferences)).ToString(),
                referencedDocumentsFolders = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swFileLocationsDocuments),
                searchFolders = app.GetSearchFolders((int)swSearchFolderTypes_e.swDocumentType),
            };
        });
        log.Event("searchSettings", settings);
        var list = _summary["searchSettings"] as JsonArray ?? [];
        list.Add(JsonLog.ToNode(settings));
        _summary["searchSettings"] = list;
    }

    /// <summary>Which other folders, under the spikes' fixtures root and under --wsl-root, hold files named like this
    /// location's components: the places a search by name could land on instead.</summary>
    private object SameNamedElsewhere(Location location)
    {
        var names = location.Components.Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        string own = Path.GetFullPath(location.Folder).TrimEnd('\\');
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        foreach (string root in new[] { SpikePaths.FixturesRoot, o.WslRoot })
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "*.SLDPRT", SearchOption.AllDirectories))
                {
                    string folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
                    if (names.Contains(Path.GetFileName(file)) && !SameFolder(folder, own)) found.Add(folder);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add($"{root}: {ex.Message}"); }
        }
        return new { names, folders = found.Count, newest = found.Select(f => (Folder: f, Time: Directory.GetLastWriteTimeUtc(f))).OrderByDescending(x => x.Time).Take(5).Select(x => x.Folder).ToList(), errors };
    }

    /// <summary>Whether two folders are the same, also when one is the other's WSL spelling.</summary>
    private static bool SameFolder(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
        || (WslPaths.Split(a) is not null && string.Equals(WslPaths.Alias(a), b, StringComparison.OrdinalIgnoreCase));

    // ---- STA work ----------------------------------------------------------------------------------

    private sealed record RebuildResult(bool Ok, double Seconds, int? WhatsWrong, IReadOnlyList<string> WhatsWrongItems);

    private sealed record FileStamp(DateTime? LastWriteUtc, long? Length);

    private sealed record SaveResult(bool Ok, double Seconds, int Errors, int Warnings, int PropertyAdd, bool DirtyBefore, bool DirtyAfter,
        string PathName, FileStamp Before, FileStamp After);

    private sealed record SaveAsResult(bool Ok, double Seconds, int Errors, int Warnings, string Target, bool TargetExists,
        string PathNameAfter, string? Refused);

    /// <summary><c>GetDocumentDependencies2(path, no traverse, no search, no read-only info)</c>: the file's own
    /// references, as "name | stored path", without opening it.</summary>
    private static List<string> StoredReferences(ISldWorks app, string path)
    {
        var list = new List<string>();
        var pairs = app.GetDocumentDependencies2(path, false, false, false) switch
        {
            string[] strings => strings,
            object[] objects => objects.Select(o => o?.ToString() ?? "").ToArray(),
            _ => [],
        };
        for (int i = 0; i + 1 < pairs.Length; i += 2) list.Add($"{pairs[i]} | {pairs[i + 1]}");
        return list;
    }

    private static RebuildResult Rebuild(ISldWorks app, string title)
    {
        var doc = Docs.Find(app, title) ?? throw new InvalidOperationException($"{title} is not open.");
        ModelDocExtension? ext = null;
        try
        {
            var clock = Stopwatch.StartNew();
            bool ok = doc.ForceRebuild3(false);
            double seconds = clock.Elapsed.TotalSeconds;
            ext = doc.Extension;
            int count = ext.GetWhatsWrongCount();
            return new RebuildResult(ok, seconds, count, count > 0 ? ModelReads.WhatsWrong(doc) : []);
        }
        finally
        {
            Snap.Release(ext);
            Snap.Release(doc);
        }
    }

    /// <summary>Sets a custom property (so the document has a change to save), then Save3, silent.</summary>
    private static SaveResult Save(ISldWorks app, string title)
    {
        var doc = Docs.Find(app, title) ?? throw new InvalidOperationException($"{title} is not open.");
        ModelDocExtension? ext = null;
        CustomPropertyManager? props = null;
        try
        {
            ext = doc.Extension;
            props = ext.get_CustomPropertyManager("");
            int add = props.Add3(PropertyName, (int)swCustomInfoType_e.swCustomInfoText, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                (int)swCustomPropertyAddOption_e.swCustomPropertyReplaceValue);
            string path = doc.GetPathName();
            bool dirtyBefore = doc.GetSaveFlag();
            var before = Stamp(path);
            int errors = 0, warnings = 0;
            var clock = Stopwatch.StartNew();
            bool ok = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
            double seconds = clock.Elapsed.TotalSeconds;
            return new SaveResult(ok, seconds, errors, warnings, add, dirtyBefore, doc.GetSaveFlag(), path, before, Stamp(path));
        }
        finally
        {
            Snap.Release(props);
            Snap.Release(ext);
            Snap.Release(doc);
        }
    }

    /// <summary>SaveAs3 to a new file beside the original (never over an existing one: GOTCHAS §34).</summary>
    private static SaveAsResult SaveAs(ISldWorks app, string title, string target)
    {
        if (File.Exists(target))
            return new SaveAsResult(false, 0, 0, 0, target, true, "", "the target exists; SaveAs3 would overwrite it silently");
        var doc = Docs.Find(app, title) ?? throw new InvalidOperationException($"{title} is not open.");
        ModelDocExtension? ext = null;
        try
        {
            ext = doc.Extension;
            int errors = 0, warnings = 0;
            var clock = Stopwatch.StartNew();
            bool ok = ext.SaveAs3(target, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null, null, ref errors, ref warnings);
            double seconds = clock.Elapsed.TotalSeconds;
            return new SaveAsResult(ok && File.Exists(target), seconds, errors, warnings, target, File.Exists(target), doc.GetPathName(), null);
        }
        finally
        {
            Snap.Release(ext);
            Snap.Release(doc);
        }
    }

    private static FileStamp Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStamp(info.LastWriteTimeUtc, info.Length) : new FileStamp(null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileStamp(null, null);
        }
    }

    // ---- results -----------------------------------------------------------------------------------

    private void Op(Location location, string path, string op, int repeat, bool ok, double seconds, object detail) =>
        Op(location.Name, location.How, Path.GetFileName(path), op, repeat, ok, seconds, detail);

    private void Op(string location, string how, string doc, string op, int repeat, bool ok, double seconds, object detail)
    {
        var entry = new JsonObject
        {
            ["location"] = location,
            ["how"] = how,
            ["doc"] = doc,
            ["op"] = op,
            ["repeat"] = repeat,
            ["ok"] = ok,
            ["seconds"] = Math.Round(seconds, 3),
            ["detail"] = JsonLog.ToNode(detail),
        };
        _ops.Add(entry.DeepClone());
        log.Event("op", entry);
    }

    /// <summary>Per document kind and operation: each location's count, failures and median seconds, and each
    /// location's median as a multiple of C:\'s.</summary>
    private JsonArray Medians()
    {
        var rows = _ops.OfType<JsonObject>()
            .Select(e => new
            {
                Location = e["location"]!.GetValue<string>(),
                Kind = Path.GetExtension(e["doc"]!.GetValue<string>()).ToUpperInvariant(),
                Op = e["op"]!.GetValue<string>(),
                Ok = e["ok"]!.GetValue<bool>(),
                Seconds = e["seconds"]!.GetValue<double>(),
            })
            .ToList();
        var result = new JsonArray();
        foreach (var group in rows.GroupBy(r => (r.Kind, r.Op)))
        {
            double? cMedian = Median(group.Where(r => r.Location == "c" && r.Ok).Select(r => r.Seconds));
            var perLocation = new JsonObject();
            foreach (var at in group.GroupBy(r => r.Location))
            {
                double? median = Median(at.Where(r => r.Ok).Select(r => r.Seconds));
                perLocation[at.Key] = new JsonObject
                {
                    ["count"] = at.Count(),
                    ["failed"] = at.Count(r => !r.Ok),
                    ["medianSeconds"] = median,
                    ["timesC"] = median is not null && cMedian is > 0 ? Math.Round(median.Value / cMedian.Value, 2) : null,
                };
            }
            result.Add(new JsonObject { ["kind"] = group.Key.Kind, ["op"] = group.Key.Op, ["locations"] = perLocation });
        }
        return result;
    }

    private static double? Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0) return null;
        int mid = sorted.Count / 2;
        return Math.Round(sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2, 3);
    }
}
