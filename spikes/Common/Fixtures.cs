using System.Diagnostics;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Vec = (double X, double Y, double Z);

namespace SwAgent.Spikes;

public sealed record FixtureOptions
{
    /// <summary>
    /// The heavy part's open and its ForceRebuild3 should both take at least about this long (SPEC/00: "whose open
    /// or rebuild takes several seconds"): the instance count is sized so that the faster of the two (usually the
    /// open) lands near it, so a kill at 10% of either call's time still falls inside the call.
    /// </summary>
    public double HeavyTargetSeconds { get; init; } = 3;

    /// <summary>The instance count stops growing once a rebuild takes this long, whatever the open takes.</summary>
    public double HeavyMaxRebuildSeconds { get; init; } = 30;

    /// <summary>Pattern instances per side on the first calibration attempt (the pattern is square).</summary>
    public int HeavyFirstPerSide { get; init; } = 40;

    /// <summary>The most instances per side the heavy part's plate has room for.</summary>
    public int HeavyMaxPerSide { get; init; } = 160;

    public int HeavyAttempts { get; init; } = 5;

    /// <summary>Put before every file name the fixtures write ("" by default: <c>part.SLDPRT</c>, ...). Spike 8 uses it
    /// for names that exist in no other folder, so a reference SolidWorks resolves to another folder cannot find a
    /// file of the same name there.</summary>
    public string FilePrefix { get; init; } = "";
}

/// <summary>The fixtures one run made (also written as <c>fixtures.json</c> in the folder).</summary>
public sealed record FixtureSet(
    string Folder,
    string Revision,
    string PartTemplate,
    string AssemblyTemplate,
    string DrawingTemplate,
    string Part,
    string PartB,
    string ThirdPart,
    bool ThirdPartInContext,
    string? InContextProblem,
    string Assembly,
    string Drawing,
    string HeavyPart,
    int HeavyInstances,
    double HeavyRebuildSeconds,
    double HeavyOpenSeconds,
    IReadOnlyList<HeavyAttempt> HeavyCalibration,
    IReadOnlyList<FixtureFeature> PartFeatures,
    IReadOnlyList<string> LeftOpen);

/// <summary>
/// One feature of the ten-feature part, with the kind the builder made it as ("extrude", "cut", "pattern", "plane"):
/// <c>GetTypeName2</c> cannot tell them apart, since SolidWorks 2026 reads "ICE" for every extrude after the first
/// and for every cut (first real run, 2026-11-18). <paramref name="Error"/> is the feature's error code, if any.
/// </summary>
public sealed record FixtureFeature(string Name, string Kind, string TypeName, string Error);

/// <summary>One heavy-part size tried: each is saved as <c>heavy-NxN.SLDPRT</c>; the chosen one is the fixture.</summary>
public sealed record HeavyAttempt(string Path, int PerSide, int Instances, double RebuildSeconds, double OpenSeconds);

/// <summary>
/// <c>Fixtures.Create(folder)</c> (SPEC/00 "Harness"): test models built through the API in an instance the
/// harness started, from that version's own templates named explicitly and set to millimetres (GOTCHAS §25):
/// <list type="bullet">
/// <item><c>part.SLDPRT</c> and <c>part-b.SLDPRT</c>: ten features each (extrudes, cuts, a linear pattern, a
/// reference plane);</item>
/// <item><c>assembly.SLDASM</c>: those two parts and a third made in context (<c>InsertNewPart2</c> on a face of
/// the first, a sketch converting that face's edges, an extrude), so opening the in-context part drags the
/// assembly in; if the in-context part cannot be made, a third ten-feature part is used and the manifest says
/// so;</item>
/// <item><c>assembly.SLDDRW</c>: the assembly's three standard views;</item>
/// <item><c>heavy-NxN.SLDPRT</c>: a plate with a square linear pattern of small bosses, sized per run until both its
/// open and its rebuild take about <see cref="FixtureOptions.HeavyTargetSeconds"/> or more; every size tried stays in
/// the folder, and the manifest names the chosen one.</item>
/// </list>
/// Every document is closed at the end. Model files are only ever written by SolidWorks. The folder (made fresh) is
/// claimed as the harness's own (<see cref="OwnDocuments"/>), as is every untitled document the builders make.
/// </summary>
public static class Fixtures
{
    public static async Task<FixtureSet> Create(
        SwSession session, string folder, JsonLog log, FixtureOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(log);
        OwnedInstances.Require(session.Pid);
        options ??= new FixtureOptions();
        PrepareFolder(folder);
        OwnDocuments.ClaimFolder(folder);
        var v = session.Version;
        string partT = Template(SwInstalls.PartTemplate(v));
        string asmT = Template(SwInstalls.AssemblyTemplate(v));
        string drwT = Template(SwInstalls.DrawingTemplate(v));

        string defaultPartTemplate = await session.Run(app => app.GetDocumentTemplate((int)swDocumentTypes_e.swDocPART, "", 0, 0, 0)).ConfigureAwait(false);
        log.Event("fixtures.begin", new { folder, revision = session.Revision, partTemplate = partT, asmTemplate = asmT, drwTemplate = drwT, defaultPartTemplate, options });

        string prefix = options.FilePrefix;
        if (prefix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException($"'{prefix}' cannot start a file name.", nameof(options));
        string part = Path.Combine(folder, $"{prefix}part.SLDPRT");
        string partB = Path.Combine(folder, $"{prefix}part-b.SLDPRT");
        string third = Path.Combine(folder, $"{prefix}in-context.SLDPRT");
        string asm = Path.Combine(folder, $"{prefix}assembly.SLDASM");
        string drw = Path.Combine(folder, $"{prefix}assembly.SLDDRW");
        var features = await session.Run(app => Builder.TenFeaturePart(app, partT, part, log)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await session.Run(app => Builder.TenFeaturePart(app, partT, partB, log)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var (thirdPath, inContext, problem) = await session.Run(app => Builder.Assembly(app, asmT, partT, asm, part, partB, third, log)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await session.Run(app => Builder.Drawing(app, drwT, drw, asm, log)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var (heavy, attempts) = await CalibrateHeavy(session, partT, folder, options, log, ct).ConfigureAwait(false);

        // RCWs the builders did not track explicitly are released by the finalizer; collect them before closing,
        // because SolidWorks will not close a document a client still holds.
        CollectRcws();
        var leftOpen = await session.Run(app => Builder.CloseAllUnder(app, folder, log)).ConfigureAwait(false);

        var set = new FixtureSet(folder, session.Revision, partT, asmT, drwT, part, partB, thirdPath, inContext, problem,
            asm, drw, heavy.Path, heavy.Instances, heavy.RebuildSeconds, heavy.OpenSeconds, attempts, features, leftOpen);
        await File.WriteAllTextAsync(Path.Combine(folder, "fixtures.json"), JsonLog.Serialize(set, indented: true), CancellationToken.None).ConfigureAwait(false);
        log.Event("fixtures.done", set);
        return set;
    }

    /// <summary>
    /// The older-version part (SPEC/00): the ten-feature part saved by SolidWorks 2024, to see whether closing it in
    /// 2026 raises GOTCHAS §22's box. Runs only in a 2024 instance the harness started, in its own announced session.
    /// </summary>
    public static async Task<string> CreateOlderVersionPart(SwSession session2024, string folder, JsonLog log)
    {
        ArgumentNullException.ThrowIfNull(session2024);
        ArgumentNullException.ThrowIfNull(log);
        OwnedInstances.Require(session2024.Pid);
        if (session2024.Version != SwVersion.Sw2024)
            throw new InvalidOperationException($"The older-version part is made by SolidWorks 2024; this session is {(int)session2024.Version}.");
        PrepareFolder(folder); // fresh, as for Create: everything the harness closes in it is its own
        OwnDocuments.ClaimFolder(folder);
        string path = Path.Combine(folder, "part-2024.SLDPRT");
        string template = Template(SwInstalls.PartTemplate(SwVersion.Sw2024));
        var features = await session2024.Run(app => Builder.TenFeaturePart(app, template, path, log)).ConfigureAwait(false);
        CollectRcws();
        var leftOpen = await session2024.Run(app => Builder.CloseAllUnder(app, folder, log)).ConfigureAwait(false);
        log.Event("fixtures.olderVersionPart", new { path, revision = session2024.Revision, features, leftOpen });
        return path;
    }

    private static void PrepareFolder(string folder)
    {
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new InvalidOperationException($"{folder} is not empty; fixtures are made fresh per run.");
        Directory.CreateDirectory(folder);
    }

    private static string Template(string path) =>
        File.Exists(path) ? path : throw new FileNotFoundException("The SolidWorks template the fixtures name explicitly is missing.", path);

    private static void CollectRcws()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// Sizes the heavy part: each attempt builds, rebuilds, saves, closes and reopens a part with perSide x perSide
    /// instances, and the next size is scaled from the faster of the two times (time grows about linearly with the
    /// instance count, i.e. with the square of the side), without letting the rebuild pass its cap.
    /// </summary>
    private static async Task<(HeavyAttempt Chosen, List<HeavyAttempt> All)> CalibrateHeavy(
        SwSession session, string template, string folder, FixtureOptions o, JsonLog log, CancellationToken ct)
    {
        var all = new List<HeavyAttempt>();
        int perSide = o.HeavyFirstPerSide;
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            int n = perSide;
            string path = Path.Combine(folder, $"{o.FilePrefix}heavy-{n}x{n}.SLDPRT");
            var (rebuild, open) = await session.Run(app => Builder.HeavyPart(app, template, n, path, log)).ConfigureAwait(false);
            var tried = new HeavyAttempt(path, n, n * n, rebuild, open);
            all.Add(tried);
            double faster = Math.Min(rebuild, open);
            log.Event("fixtures.heavy.attempt", new { attempt, tried, target = o.HeavyTargetSeconds, maxRebuild = o.HeavyMaxRebuildSeconds });

            bool closeEnough = faster >= 0.8 * o.HeavyTargetSeconds;
            bool capped = rebuild >= o.HeavyMaxRebuildSeconds || n >= o.HeavyMaxPerSide;
            if (closeEnough || capped || attempt >= o.HeavyAttempts) return (tried, all);

            double scale = Math.Sqrt(o.HeavyTargetSeconds / Math.Max(faster, 0.01));
            double rebuildCap = Math.Sqrt(o.HeavyMaxRebuildSeconds / Math.Max(rebuild, 0.01));
            scale = Math.Clamp(Math.Min(scale, rebuildCap), 1.1, 2.0);
            int next = Math.Clamp((int)Math.Round(n * scale), n + 1, o.HeavyMaxPerSide);
            perSide = next;
        }
    }

    /// <summary>The model-building steps. Every method runs on the session's STA.</summary>
    private static class Builder
    {
        private const double Mm = 0.001;

        /// <summary>
        /// The ten-feature part, saved to <paramref name="path"/> and left open (an assembly can only insert open
        /// parts, GOTCHAS §99). Every sketch is on the Front plane, whose sketch axes are the model's X and Y, and
        /// every cut is mid-plane 200 mm deep, so no feature depends on which way an extrude went.
        /// </summary>
        public static List<FixtureFeature> TenFeaturePart(ISldWorks app, string template, string path, JsonLog log)
        {
            using var com = new ComScope();
            var doc = NewDocument(app, template, swDocumentTypes_e.swDocPART, com);
            var front = com.Add(RefPlanes(doc, com)[0]);
            var made = new List<(Feature Feature, string Kind)>();
            const string extrude = "extrude", cut = "cut";

            var block = Extrude(doc, front, sm => sm.CreateCenterRectangle(0, 0, 0, 50 * Mm, 30 * Mm, 0), 20 * Mm, com);
            made.Add((block, extrude));
            made.Add((Extrude(doc, front, sm => Circle(sm, -30, 0, 10), 35 * Mm, com), extrude));
            made.Add((Cut(doc, front, sm => Circle(sm, -30, 0, 4), com), cut));
            var seedCut = Cut(doc, front, sm => Circle(sm, 20, 0, 5), com);
            made.Add((seedCut, cut));
            // Along the base block's X edge on the Front plane (its lower long edge, y = -30 mm).
            made.Add((Pattern(doc, seedCut, block, along: (1, 0, 0), near: (0, -30 * Mm, 0), count: 2, spacing: 15 * Mm, com), "pattern"));
            made.Add((OffsetPlane(doc, front, 30 * Mm, com), "plane"));
            made.Add((Cut(doc, front, sm => sm.CreateCornerRectangle(30 * Mm, 10 * Mm, 0, 45 * Mm, 25 * Mm, 0), com), cut));
            made.Add((Extrude(doc, front, sm => Circle(sm, 40, -18, 6), 30 * Mm, com), extrude));
            made.Add((Cut(doc, front, sm => sm.CreateCornerRectangle(-10 * Mm, -25 * Mm, 0, 10 * Mm, -20 * Mm, 0), com), cut));
            made.Add((Extrude(doc, front, sm => Circle(sm, -30, 20, 5), 25 * Mm, com), extrude));

            doc.EditRebuild3();
            var features = made.Select(m => new FixtureFeature(m.Feature.Name, m.Kind, m.Feature.GetTypeName2(), ErrorOf(m.Feature))).ToList();
            SaveAs(doc, path, swSaveAsOptions_e.swSaveAsOptions_Silent);
            log.Event("fixtures.part", new { path, title = doc.GetTitle(), features });
            return features;
        }

        /// <summary>The assembly: part A at the origin (frame set to identity), part B beside it, and the third,
        /// in-context part. Returns the third part's path and whether it is in context.</summary>
        public static (string Path, bool InContext, string? Problem) Assembly(
            ISldWorks app, string asmTemplate, string partTemplate, string path, string partA, string partB, string third, JsonLog log)
        {
            using var com = new ComScope();
            var doc = NewDocument(app, asmTemplate, swDocumentTypes_e.swDocASSEMBLY, com);
            var asm = (AssemblyDoc)doc;

            var a = com.Add(asm.AddComponent5(partA, 0, "", false, "", 0, 0, 0))
                    ?? throw new InvalidOperationException($"AddComponent5 returned nothing for {partA}.");
            var math = com.Add((MathUtility)app.GetMathUtility());
            var identity = com.Add((MathTransform)math.CreateTransform(new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }));
            a.Transform2 = identity;
            _ = com.Add(asm.AddComponent5(partB, 0, "", false, "", 150 * Mm, 0, 0))
                ?? throw new InvalidOperationException($"AddComponent5 returned nothing for {partB}.");
            doc.EditRebuild3();

            var (inContext, problem) = InContextPart(app, doc, asm, a, third, log, com);
            string thirdPath = third;
            if (!inContext)
            {
                // Fallback: a plain third part, so the assembly still has three; the manifest says it is not in context.
                if (com.Add(asm.GetEditTargetComponent()) is not null) asm.EditAssembly();
                // The fallback's name keeps the in-context part's prefix (FixtureOptions.FilePrefix).
                thirdPath = Path.Combine(Path.GetDirectoryName(third)!, Path.GetFileName(third).Replace("in-context.", "part-c.", StringComparison.Ordinal));
                TenFeaturePart(app, partTemplate, thirdPath, log); // leaves part C open and active
                int activateErrors = 0;
                com.Add(app.ActivateDoc3(doc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateErrors));
                _ = com.Add(asm.AddComponent5(thirdPath, 0, "", false, "", -150 * Mm, 0, 0))
                    ?? throw new InvalidOperationException($"AddComponent5 returned nothing for {thirdPath}.");
            }
            doc.EditRebuild3();
            SaveAs(doc, path, swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_SaveReferenced);
            log.Event("fixtures.assembly", new { path, thirdPath, inContext, problem, thirdExists = File.Exists(thirdPath) });
            return (thirdPath, inContext && File.Exists(thirdPath), problem ?? (File.Exists(thirdPath) ? null : "the in-context part's file was not written"));
        }

        /// <summary>
        /// A new part made in the assembly on a face of part A (InsertNewPart2), with a sketch converting that face's
        /// outer edges (an external reference to part A) extruded 5 mm. Skipped, not forced, when SolidWorks is set to
        /// prompt for a template: that prompt would be a dialog the harness may not answer. Needs verification: whether
        /// InsertNewPart2 leaves a sketch open on the face (handled either way, and logged).
        /// </summary>
        private static (bool Ok, string? Problem) InContextPart(ISldWorks app, ModelDoc2 doc, AssemblyDoc asm, Component2 partA, string path, JsonLog log, ComScope com)
        {
            if (!app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swAlwaysUseDefaultTemplates))
                return Fail("SolidWorks is set to prompt for a template for new parts; making the in-context part would raise that dialog");

            // A point on part A's face in the Front plane (z = 0): clear of every hole the ten features cut.
            // Part A's frame is the identity, so the part's coordinates are the assembly's.
            Vec at = (-10 * Mm, 20 * Mm, 0.0);
            doc.ClearSelection2(true);
            object face;
            try { face = SelectComponentFace(doc, partA, at, "part A's front face", com); }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { return Fail(ex.Message); }

            int status = asm.InsertNewPart2(path, face);
            log.Event("fixtures.inContext.insertNewPart2", new { path, status, statusName = ((swInsertNewPartErrorCode_e)status).ToString() });
            if (status != (int)swInsertNewPartErrorCode_e.swInsertNewPartError_NoError)
                return Fail($"InsertNewPart2 returned {(swInsertNewPartErrorCode_e)status}");

            var target = com.Add(asm.GetEditTargetComponent());
            var sm = com.Add(doc.SketchManager);
            bool sketchOpen = sm.ActiveSketch is { } s && com.Add(s) is not null;
            log.Event("fixtures.inContext.editing", new { component = target?.Name2, sketchOpenAfterInsert = sketchOpen });
            if (target is null) return Fail("InsertNewPart2 did not leave the new part in edit mode");

            try
            {
                if (!sketchOpen)
                {
                    doc.ClearSelection2(true);
                    SelectComponentFace(doc, partA, at, "part A's front face, for the sketch", com);
                    sm.InsertSketch(true);
                }
                doc.ClearSelection2(true);
                SelectComponentFace(doc, partA, at, "part A's front face, to convert", com);
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { return FailEditing(ex.Message); }
            bool converted = sm.SketchUseEdge3(false, false);
            log.Event("fixtures.inContext.convertEntities", new { converted });
            if (!converted) return FailEditing("SketchUseEdge3 converted nothing");

            // Extruded while the sketch is still open: SolidWorks takes the active sketch as the profile.
            var feature = com.Add(doc.FeatureManager).FeatureExtrusion3(true, false, false, (int)swEndConditions_e.swEndCondBlind, 0,
                5 * Mm, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true,
                (int)swStartConditions_e.swStartSketchPlane, 0, false);
            com.Add(feature);
            if (feature is null) return FailEditing("the in-context extrude was not made");

            asm.EditAssembly();
            int refs = -1;
            if (com.Add(target.GetModelDoc2()) is ModelDoc2 part) refs = com.Add(part.Extension).ListExternalFileReferencesCount();
            log.Event("fixtures.inContext.made", new { component = target.Name2, feature = feature.Name, externalReferences = refs });
            return refs > 0 ? (true, null) : (false, $"the part was made but lists {refs} external references");

            (bool, string?) FailEditing(string why)
            {
                try { asm.EditAssembly(); }
                catch (COMException) { }
                return Fail(why);
            }

            (bool, string?) Fail(string why)
            {
                log.Event("fixtures.inContext.failed", new { why });
                return (false, why);
            }
        }

        public static void Drawing(ISldWorks app, string template, string path, string assembly, JsonLog log)
        {
            using var com = new ComScope();
            var doc = NewDocument(app, template, swDocumentTypes_e.swDocDRAWING, com);
            bool views = ((DrawingDoc)doc).Create3rdAngleViews2(assembly);
            if (!views) throw new InvalidOperationException($"Create3rdAngleViews2 made no views of {assembly}.");
            doc.EditRebuild3();
            SaveAs(doc, path, swSaveAsOptions_e.swSaveAsOptions_Silent);
            log.Event("fixtures.drawing", new { path, assembly });
        }

        /// <summary>
        /// A 1000 x 1000 x 5 mm plate with a 2 mm boss patterned perSide x perSide at 3 mm (geometry pattern off, so
        /// every instance is solved), saved to <paramref name="path"/>. Returns the seconds one ForceRebuild3 took and
        /// the seconds one OpenDoc6 of the saved file took after closing it. The seed sits at the plate's centre, so
        /// the pattern stays on the plate whichever way the edges point. Left closed.
        /// </summary>
        public static (double Rebuild, double Open) HeavyPart(ISldWorks app, string template, int perSide, string path, JsonLog log)
        {
            string title;
            double rebuild;
            using (var com = new ComScope())
            {
                var doc = NewDocument(app, template, swDocumentTypes_e.swDocPART, com);
                var front = com.Add(RefPlanes(doc, com)[0]);
                var plate = Extrude(doc, front, sm => sm.CreateCenterRectangle(0, 0, 0, 500 * Mm, 500 * Mm, 0), 5 * Mm, com);
                var seed = Extrude(doc, front, sm => Circle(sm, 1.5, 1.5, 1), 8 * Mm, com);

                doc.ClearSelection2(true);
                SelectEdge(doc, plate, along: (1, 0, 0), near: (0, -500 * Mm, 0), append: false, mark: 1, "the plate's X edge", com);
                SelectEdge(doc, plate, along: (0, 1, 0), near: (-500 * Mm, 0, 0), append: true, mark: 2, "the plate's Y edge", com);
                Require(seed.Select2(true, 4), "select the seed boss");
                var pattern = com.Add(com.Add(doc.FeatureManager).FeatureLinearPattern5(perSide, 3 * Mm, perSide, 3 * Mm, false, false, "NULL", "NULL",
                    false, false, false, false, false, false, false, false, false, false, 0, 0, false, false));
                if (pattern is null) throw new InvalidOperationException($"The {perSide} x {perSide} pattern was not made.");

                var clock = Stopwatch.StartNew();
                doc.ForceRebuild3(false);
                rebuild = clock.Elapsed.TotalSeconds;
                SaveAs(doc, path, swSaveAsOptions_e.swSaveAsOptions_Silent);
                title = doc.GetTitle();
                log.Event("fixtures.heavy", new { path, perSide, instances = perSide * perSide, rebuildSeconds = rebuild, error = ErrorOf(pattern) });
            } // nothing of this document may be held when it is closed
            app.QuitDoc(title);

            int errors = 0, warnings = 0;
            var reopenClock = Stopwatch.StartNew();
            object? reopened = app.OpenDoc6(path, (int)swDocumentTypes_e.swDocPART, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref errors, ref warnings);
            double open = reopenClock.Elapsed.TotalSeconds;
            string reopenedTitle = reopened is ModelDoc2 m ? m.GetTitle() : title;
            Snap.Release(reopened);
            if (reopened is null) throw new InvalidOperationException($"Reopening {path} failed (errors {errors}, warnings {warnings}).");
            app.QuitDoc(reopenedTitle);
            return (rebuild, open);
        }

        /// <summary>Closes, without saving, every document of the harness's own (<see cref="OwnDocuments"/>) that is
        /// under <paramref name="folder"/> or untitled (a build that failed half way): drawings, then assemblies, then
        /// parts. Anything else is left alone. Returns the harness's documents still open.</summary>
        public static List<string> CloseAllUnder(ISldWorks app, string folder, JsonLog log)
        {
            string root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            bool Under(DocState d) => d.Path.Length > 0 && Path.GetFullPath(d.Path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
            bool Mine(Snapshot s, DocState d) => OwnDocuments.IsOwnIn(d, s.Pid) && (Under(d) || d.Path.Length == 0);

            foreach (var type in new[] { swDocumentTypes_e.swDocDRAWING, swDocumentTypes_e.swDocASSEMBLY, swDocumentTypes_e.swDocPART })
            {
                var now = Snap.Of(app);
                foreach (var d in now.Documents.Where(d => d.Type == (int)type && Mine(now, d)))
                    app.QuitDoc(d.Title);
            }
            var after = Snap.Of(app);
            var left = after.Documents.Where(d => Mine(after, d)).Select(d => d.Title).ToList();
            log.Event("fixtures.closed", new
            {
                leftOpen = left,
                documentsOpen = after.Documents.Count,
                readable = after.Readable,
                foreign = OwnDocuments.ForeignOrUnknown(after),
            });
            return left;
        }

        // ---- helpers ------------------------------------------------------------------------

        private static ModelDoc2 NewDocument(ISldWorks app, string template, swDocumentTypes_e type, ComScope com)
        {
            var doc = com.Add(app.NewDocument(template, 0, 0, 0) as ModelDoc2)
                      ?? throw new InvalidOperationException($"NewDocument made nothing from {template}.");
            OwnDocuments.ClaimUntitled(app.GetProcessID(), doc.GetTitle());
            if (doc.GetType() != (int)type)
                throw new InvalidOperationException($"{template} made a document of type {doc.GetType()}, not {type}.");
            if (type != swDocumentTypes_e.swDocDRAWING) SetMillimetres(doc, com);
            return doc;
        }

        /// <summary>GOTCHAS §25: read the new document's length unit and set MMGS if it is not millimetres.</summary>
        private static void SetMillimetres(ModelDoc2 doc, ComScope com)
        {
            var ext = com.Add(doc.Extension);
            const int unitsLinear = (int)swUserPreferenceIntegerValue_e.swUnitsLinear;
            if (ext.GetUserPreferenceInteger(unitsLinear, 0) == (int)swLengthUnit_e.swMM) return;
            ext.SetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0, (int)swUnitSystem_e.swUnitSystem_MMGS);
            if (ext.GetUserPreferenceInteger(unitsLinear, 0) != (int)swLengthUnit_e.swMM)
                throw new InvalidOperationException($"{doc.GetTitle()} could not be set to millimetres.");
        }

        /// <summary>The first three reference planes in tree order (Front, Top, Right in any template language).</summary>
        private static List<Feature> RefPlanes(ModelDoc2 doc, ComScope com)
        {
            var planes = new List<Feature>();
            var f = com.Add(doc.FirstFeature() as Feature);
            while (f is not null && planes.Count < 3)
            {
                if (f.GetTypeName2() == "RefPlane") planes.Add(f);
                f = com.Add(f.GetNextFeature() as Feature);
            }
            return planes.Count == 3 ? planes : throw new InvalidOperationException($"Found {planes.Count} reference planes, not 3.");
        }

        /// <summary>Draws a sketch on <paramref name="plane"/>, closes it, and leaves the sketch feature selected.</summary>
        private static Feature Sketch(ModelDoc2 doc, Feature plane, Action<SketchManager> draw, ComScope com)
        {
            var sm = com.Add(doc.SketchManager);
            doc.ClearSelection2(true);
            Require(plane.Select2(false, 0), "select the sketch plane");
            sm.InsertSketch(true);
            sm.AddToDB = true;
            try { draw(sm); }
            finally { sm.AddToDB = false; }
            sm.InsertSketch(true);
            var sketch = com.Add(doc.FeatureByPositionReverse(0) as Feature)
                         ?? throw new InvalidOperationException("The sketch just made is not in the tree.");
            if (sketch.GetTypeName2() != "ProfileFeature")
                throw new InvalidOperationException($"The last feature is a {sketch.GetTypeName2()}, not the sketch just made.");
            doc.ClearSelection2(true);
            Require(sketch.Select2(false, 0), "select the sketch");
            return sketch;
        }

        private static Feature Extrude(ModelDoc2 doc, Feature plane, Action<SketchManager> draw, double depth, ComScope com)
        {
            Sketch(doc, plane, draw, com);
            var f = com.Add(com.Add(doc.FeatureManager).FeatureExtrusion3(true, false, false, (int)swEndConditions_e.swEndCondBlind, 0,
                depth, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true,
                (int)swStartConditions_e.swStartSketchPlane, 0, false));
            return f ?? throw new InvalidOperationException("An extrude was not made.");
        }

        private static Feature Cut(ModelDoc2 doc, Feature plane, Action<SketchManager> draw, ComScope com)
        {
            Sketch(doc, plane, draw, com);
            var f = com.Add(com.Add(doc.FeatureManager).FeatureCut4(true, false, false, (int)swEndConditions_e.swEndCondMidPlane, 0,
                200 * Mm, 0, false, false, false, false, 0, 0, false, false, false, false, false, true, true, false, false, false,
                (int)swStartConditions_e.swStartSketchPlane, 0, false, false));
            return f ?? throw new InvalidOperationException("A cut was not made.");
        }

        /// <summary>A one-direction linear pattern of <paramref name="seed"/>, its direction a straight edge of
        /// <paramref name="edgeOf"/> running <paramref name="along"/>, nearest <paramref name="near"/>
        /// (<see cref="SelectEdge"/>).</summary>
        private static Feature Pattern(ModelDoc2 doc, Feature seed, Feature edgeOf, Vec along, Vec near, int count, double spacing, ComScope com)
        {
            doc.ClearSelection2(true);
            SelectEdge(doc, edgeOf, along, near, append: false, mark: 1, "the pattern direction edge", com);
            Require(seed.Select2(true, 4), "select the pattern seed");
            var f = com.Add(com.Add(doc.FeatureManager).FeatureLinearPattern5(count, spacing, 1, 0, false, false, "NULL", "NULL",
                false, false, false, false, false, false, false, false, false, false, 0, 0, false, false));
            return f ?? throw new InvalidOperationException("The linear pattern was not made.");
        }

        /// <summary>
        /// Selects, as the entity itself (<c>IEntity.Select4</c>), the straight edge of <paramref name="feature"/>'s
        /// faces that runs along <paramref name="along"/> and passes nearest <paramref name="near"/> (model space,
        /// metres). Not <c>SelectByID2("", "EDGE", x, y, z)</c>: that returned False for points exactly on the edge in
        /// the spikes' minimised SolidWorks 2026 (first real runs, 2026-11-18), and an edge has no name to select it
        /// by (SW-Macro-Database API-LEDGER, IEntity.Select4: "the only route for an edge").
        /// </summary>
        private static void SelectEdge(ModelDoc2 doc, Feature feature, Vec along, Vec near, bool append, int mark, string what, ComScope com)
        {
            Edge? best = null;
            double bestDistance = double.PositiveInfinity;
            foreach (var face in Items<Face2>(feature.GetFaces(), com))
            {
                foreach (var edge in Items<Edge>(face.GetEdges(), com))
                {
                    if (com.Add(edge.GetCurve() as Curve) is not { } curve || !curve.IsLine()) continue;
                    if (edge.GetCurveParams2() is not double[] { Length: >= 6 } p) continue;
                    Vec start = (p[0], p[1], p[2]), end = (p[3], p[4], p[5]);
                    Vec d = (end.X - start.X, end.Y - start.Y, end.Z - start.Z);
                    double length = Math.Sqrt(Dot(d, d));
                    if (length < 1e-9 || Math.Abs(Dot(d, along)) < 0.9999 * length * Math.Sqrt(Dot(along, along))) continue;
                    double distance = DistanceToSegment(near, start, d);
                    if (distance < bestDistance) (best, bestDistance) = (edge, distance);
                }
            }
            if (best is null) throw new InvalidOperationException($"Could not find {what}: {feature.Name} has no straight edge along {along}.");
            SelectEntity(doc, (Entity)best, append, mark, what, com);
        }

        /// <summary>
        /// Selects the planar face of <paramref name="component"/> that passes through <paramref name="at"/> (the part's
        /// own coordinates, metres), as the assembly sees it (<c>IComponent2.GetCorresponding</c>, then
        /// <c>Select4</c>; SW-Macro-Database API-LEDGER, verified on SolidWorks 2026). Returns the assembly-context face.
        /// </summary>
        private static object SelectComponentFace(ModelDoc2 assembly, Component2 component, Vec at, string what, ComScope com)
        {
            var part = com.Add(component.GetModelDoc2() as PartDoc)
                       ?? throw new InvalidOperationException($"{component.Name2} has no part document loaded.");
            foreach (var body in Items<Body2>(part.GetBodies2((int)swBodyType_e.swSolidBody, true), com))
            {
                foreach (var face in Items<Face2>(body.GetFaces(), com))
                {
                    if (com.Add(face.GetSurface() as Surface) is not { } surface || !surface.IsPlane()) continue;
                    if (face.GetClosestPointOn(at.X, at.Y, at.Z) is not double[] { Length: >= 3 } c) continue;
                    Vec gap = (c[0] - at.X, c[1] - at.Y, c[2] - at.Z);
                    if (Math.Sqrt(Dot(gap, gap)) > 1e-7) continue;
                    object inAssembly = com.Add(component.GetCorresponding(face))
                                        ?? throw new InvalidOperationException($"GetCorresponding gave nothing for {what}.");
                    SelectEntity(assembly, (Entity)inAssembly, append: false, mark: 0, what, com);
                    return inAssembly;
                }
            }
            throw new InvalidOperationException($"Could not find {what}: no planar face of {component.Name2} passes through {at}.");
        }

        /// <summary>Selects one entity with a mark and checks the selection count says it took.</summary>
        private static void SelectEntity(ModelDoc2 doc, Entity entity, bool append, int mark, string what, ComScope com)
        {
            var selection = com.Add((SelectionMgr)doc.SelectionManager);
            int before = append ? selection.GetSelectedObjectCount2(-1) : 0;
            var data = com.Add((SelectData)selection.CreateSelectData());
            data.Mark = mark;
            bool ok = entity.Select4(append, data);
            int after = selection.GetSelectedObjectCount2(-1);
            if (!ok || after != before + 1)
                throw new InvalidOperationException($"Could not select {what} (Select4 returned {ok}; {after} selected, {before + 1} expected).");
        }

        /// <summary>The items of a COM array result (null when there are none), every one added to <paramref name="com"/>
        /// at once, so a caller that stops early still leaves none unreleased.</summary>
        private static List<T> Items<T>(object? array, ComScope com) where T : class =>
            array is object[] items ? items.Select(i => com.Add((T)i)).ToList() : [];

        private static double Dot(Vec a, Vec b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        /// <summary>The distance from <paramref name="p"/> to the segment from <paramref name="start"/> along <paramref name="d"/>.</summary>
        private static double DistanceToSegment(Vec p, Vec start, Vec d)
        {
            double t = Math.Clamp(Dot((p.X - start.X, p.Y - start.Y, p.Z - start.Z), d) / Dot(d, d), 0, 1);
            Vec gap = (start.X + t * d.X - p.X, start.Y + t * d.Y - p.Y, start.Z + t * d.Z - p.Z);
            return Math.Sqrt(Dot(gap, gap));
        }

        private static Feature OffsetPlane(ModelDoc2 doc, Feature from, double distance, ComScope com)
        {
            doc.ClearSelection2(true);
            Require(from.Select2(false, 0), "select the plane to offset from");
            // InsertRefPlane returns the RefPlane object, not its IFeature: take the feature from the tree instead.
            var made = com.Add(com.Add(doc.FeatureManager).InsertRefPlane(
                (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance, distance, 0, 0, 0, 0));
            doc.ClearSelection2(true);
            if (made is null) throw new InvalidOperationException("The offset plane was not made.");
            var plane = com.Add(doc.FeatureByPositionReverse(0) as Feature);
            return plane is not null && plane.GetTypeName2() == "RefPlane"
                ? plane
                : throw new InvalidOperationException("The offset plane is not the last feature in the tree.");
        }

        private static void Circle(SketchManager sm, double xMm, double yMm, double rMm) =>
            sm.CreateCircle(xMm * Mm, yMm * Mm, 0, (xMm + rMm) * Mm, yMm * Mm, 0);

        private static void SaveAs(ModelDoc2 doc, string path, swSaveAsOptions_e options)
        {
            if (File.Exists(path)) throw new IOException($"{path} exists; SaveAs3 would overwrite it silently (GOTCHAS §34).");
            int errors = 0, warnings = 0;
            bool ok = doc.Extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)options, null, null, ref errors, ref warnings);
            if (!ok || !File.Exists(path))
                throw new InvalidOperationException($"SaveAs3 to {path} failed (returned {ok}, errors {errors}, warnings {warnings}).");
        }

        private static string ErrorOf(Feature f)
        {
            bool warning = false;
            int code = f.GetErrorCode2(out warning);
            return code == 0 ? "" : $"{(warning ? "warning" : "error")} {code}";
        }

        private static void Require(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException($"Could not {what}.");
        }
    }
}
