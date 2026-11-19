using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike05;

/// <summary>
/// Part D (docs/spikes/05-hidden-docs.md, P5-6), the follow-up that P5-1, P5-2 and P5-5 wait for. Run with
/// <c>--parts D</c>; if A, B or C ran first, SolidWorks is restarted so D starts in a fresh session.
/// <list type="bullet">
/// <item>D2 (automatic, first, so the assembly's components load in a session that has opened nothing yet: the D4
/// "fresh files" question): hidden read-only opens of the assembly, the in-context part and the drawing; every newly
/// loaded document compared with the target and <c>GetDocumentDependencies2</c> (without and with search), and with the
/// target's <c>ListExternalFileReferences</c>.</item>
/// <item>D1: the user's File &gt; Open inside a 30 s <c>DocumentVisible(false)</c> window (as in C); listings right after the
/// restore and 10 s later; then <c>IModelDoc2.Visible = true</c> on an invisible document with a model view and on one
/// without (the user's own, plus one the spike makes for the kind the user's open did not give), and the user says
/// whether a normal window appeared.</item>
/// <item>D3: a real hidden <c>OpenDoc6</c> of the heavy part as the window (kept busy with <c>ForceRebuild3</c> of that part
/// to <see cref="Options.BusySeconds"/>), the user clicking Open in a File &gt; Open box on part-b during it; the listing
/// read in the same STA work item right after the restore, then again later: what P5-2's cut-off would show. Then,
/// if part-b is still invisible, the user's second File &gt; Open of it (D1's second question).</item>
/// <item>D4: <c>SetReadOnlyState(false)</c> on the hidden read-only part the user took over (as in A); the user reads
/// the title bar and tries Ctrl+S.</item>
/// <item>D5: the user renames a feature of that part (unsaved) and opens the assembly; the spike reads the feature
/// names before and after <c>QuitDoc</c> of the part, and the user compares the assembly's graphics.</item>
/// </list>
/// </summary>
internal sealed partial class Runner
{
    private const string D4Name = "D4Saved";
    private const string D5Name = "D5Unsaved";

    /// <summary>D1's two kinds of invisible document: without a model view, with one.</summary>
    private static readonly bool[] Kinds = [false, true];

    private async Task<JsonObject> PartD(FixtureSet fx, bool earlierParts)
    {
        var d = new JsonObject { ["freshSession"] = true };
        log.Event("partD.begin", new { earlierParts });
        if (earlierParts)
        {
            await Announce("D0-restart",
                $"Part D starts in a fresh SolidWorks: the spike now closes its SolidWorks (PID {Sw.Pid}) without saving its " +
                "test files, and starts a new one (about a minute).");
            await Restart("part D in a session that has opened nothing yet");
            await Introduce(fx, "D0-intro");
        }
        d["D2"] = await PartD2(fx);
        d["D1"] = await PartD1(fx);
        d["D3"] = await PartD3(fx);
        d["D4_D5"] = await PartD4D5(fx);
        d["answers"] = Answers(d);
        return d;
    }

    /// <summary>The fields each D question is decided on, gathered in one place (the full reads are beside them).</summary>
    private static JsonObject Answers(JsonObject d)
    {
        JsonNode? Get(params string[] keys)
        {
            JsonNode? n = d;
            foreach (string k in keys) n = n?[k];
            return n?.DeepClone();
        }
        var cases = d["D1"]?["cases"] as JsonArray ?? [];
        return new JsonObject
        {
            ["D1_visibleTrue"] = new JsonArray(cases.Select(c => (JsonNode?)new JsonObject
            {
                ["path"] = c?["path"]?.DeepClone(),
                ["how"] = c?["how"]?.DeepClone(),
                ["hasModelViewBefore"] = c?["hasModelView"]?.DeepClone(),
                ["set"] = c?["set"]?.DeepClone(),
                ["afterVisible"] = c?["after"]?["documents"]?.DeepClone(),
                ["activeDocument"] = c?["after"]?["snapshot"]?["activeDocument"]?.DeepClone(),
                ["user"] = c?["user"]?.DeepClone(),
            }).ToArray()),
            ["D1_userDocument"] = Get("D1", "userDocument"),
            ["D1_userInListingRightAfterRestore"] = Get("D1", "userInListingRightAfterRestore"),
            ["D2_allInScope"] = Get("D2", "allInScope"),
            ["D2_outsideScope"] = new JsonArray((d["D2"]?["targets"] as JsonArray ?? []).Select(t => (JsonNode?)new JsonObject
            {
                ["target"] = t?["target"]?.DeepClone(),
                ["outsideScope"] = t?["outsideScope"]?.DeepClone(),
            }).ToArray()),
            ["D3_partBInListingRightAfterRestore"] = Get("D3", "partBInListingRightAfterRestore"),
            ["D3_partBVisibleRightAfterRestore"] = Get("D3", "partBVisibleRightAfterRestore"),
            ["D3_partBLater"] = Get("D3", "partBLater"),
            ["D3_p52Would"] = Get("D3", "p52Would"),
            ["D3_hiddenSeconds"] = Get("D3", "window", "hiddenSeconds"),
            ["D3_user"] = Get("D3", "user"),
            ["D3_secondFileOpen"] = Get("D3", "secondFileOpen"),
            ["D4_setReadOnlyState"] = Get("D4_D5", "D4_setReadOnlyState"),
            ["D4_fileBefore"] = Get("D4_D5", "D4_fileBefore"),
            ["D4_fileAfter"] = Get("D4_D5", "D4_fileAfter"),
            ["D4_user"] = Get("D4_D5", "D4_userSaves"),
            ["D4_freshAssemblyComponentsReadOnly"] = Get("D2", "freshAssemblyComponentsReadOnly"),
            ["D5_namesBefore"] = Get("D4_D5", "D5_namesBefore"),
            ["D5_namesAfter"] = Get("D4_D5", "D5_namesAfter"),
            ["D5_quitDoc"] = Get("D4_D5", "D5_quitDoc"),
            ["D5_userBefore"] = Get("D4_D5", "D5_userRenamesAndOpensAssembly"),
            ["D5_userAfter"] = Get("D4_D5", "D5_userAfterQuitDoc"),
        };
    }

    // ---- D2: what a hidden open drags in, against its scope -----------------------------------------------

    private async Task<JsonObject> PartD2(FixtureSet fx)
    {
        var d2 = new JsonObject { ["thirdPartInContext"] = fx.ThirdPartInContext, ["inContextProblem"] = fx.InContextProblem };
        await Announce("D2-hands-off",
            "For about a minute the spike opens its assembly, its in-context part and its drawing hidden, one at a time, " +
            "reads what each loaded, and closes them again (without saving). Nothing should appear on screen.");
        var targets = new JsonArray();
        var freshReadOnly = new List<string>();
        foreach (string target in new[] { fx.Assembly, fx.ThirdPart, fx.Drawing })
        {
            var t = new JsonObject { ["target"] = target };
            var (noSearch, search) = await Call(app => (Dependencies(app, target, false), Dependencies(app, target, true)));
            t["dependenciesNoSearch"] = JsonLog.ToNode(noSearch);
            t["dependenciesSearch"] = JsonLog.ToNode(search);
            var before = await Call(Snap.Of);
            t["openBefore"] = JsonLog.ToNode(before.Documents.Select(x => x.Path));
            t["hiddenOpen"] = JsonLog.ToNode(await HiddenOpen(target));
            var (after, details, external) = await Call(app =>
            {
                var s = Snap.Of(app);
                var desc = s.Documents.Where(x => x.Path.Length > 0).DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(x => x.Path, x => Docs.Describe(app, x.Path), StringComparer.OrdinalIgnoreCase);
                return (s, desc, ExternalReferences(app, target));
            });
            t["externalReferences"] = JsonLog.ToNode(external);
            var newcomers = new JsonArray();
            var outside = new JsonArray();
            foreach (var doc in after.Documents.Where(x => !before.Documents.Any(b => SamePath(b.Path, x.Path))))
            {
                bool isTarget = SamePath(doc.Path, target);
                bool inNoSearch = noSearch.Any(p => SamePath(p, doc.Path));
                bool inSearch = search.Any(p => SamePath(p, doc.Path));
                bool inExternal = external.Paths.Any(p => SamePath(p, doc.Path));
                var info = details.GetValueOrDefault(doc.Path);
                newcomers.Add(JsonLog.ToNode(new
                {
                    path = doc.Path, isTarget, inDependenciesNoSearch = inNoSearch, inDependenciesSearch = inSearch,
                    inExternalReferences = inExternal, info?.Visible, info?.ReadOnly, info?.Dirty,
                }));
                // D4's "fresh files" question: the assembly is the first document this session opens.
                if (target == fx.Assembly && !isTarget && info?.ReadOnly == true) freshReadOnly.Add(doc.Path);
                if (!isTarget && !inNoSearch && !inSearch) outside.Add(JsonLog.ToNode(new { path = doc.Path, inExternalReferences = inExternal }));
            }
            t["newcomers"] = newcomers;
            t["outsideScope"] = outside;
            t["allInScope"] = outside.Count == 0;
            log.Event("D2.target", t.DeepClone());
            var left = await OwnOnly.Run(Sw, "spike 5 part D2 closing", app => OwnOnly.CloseUnder(app, fx.Folder), CallTimeout, ct);
            t["leftOpen"] = JsonLog.ToNode(left);
            targets.Add(t);
        }
        d2["targets"] = targets;
        d2["allInScope"] = targets.All(t => t?["allInScope"]?.GetValue<bool>() == true);
        d2["freshAssemblyComponentsReadOnly"] = JsonLog.ToNode(freshReadOnly);
        return d2;
    }

    /// <summary>GetDocumentDependencies2(path, traverse, search, no read-only info): the paths, as the product reads them
    /// (a virtual component, whose name has ^, is left out).</summary>
    private static List<string> Dependencies(ISldWorks app, string path, bool search)
    {
        var paths = new List<string>();
        if (app.GetDocumentDependencies2(path, true, search, false) is object[] flat)
        {
            for (int i = 0; i + 1 < flat.Length; i += 2)
            {
                if (flat[i] is string name && !name.Contains('^', StringComparison.Ordinal) && flat[i + 1] is string p && p.Length > 0)
                    paths.Add(p);
            }
        }
        return paths;
    }

    private sealed record ExternalRefs(IReadOnlyList<string> Paths, int? Count, string? Error);

    /// <summary>The open target's ListExternalFileReferences (the model paths it names).</summary>
    private static ExternalRefs ExternalReferences(ISldWorks app, string target)
    {
        using var com = new ComScope();
        try
        {
            if (com.Add(Docs.Find(app, target)) is not ModelDoc2 doc) return new([], null, "not open");
            var ext = com.Add(doc.Extension);
            int count = ext.ListExternalFileReferencesCount();
            if (count == 0) return new([], 0, null);
            ext.ListExternalFileReferences(out object models, out _, out _, out _, out _, out _, out _, out _, out _);
            var paths = (models as object[] ?? []).OfType<string>().Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return new(paths, count, null);
        }
        catch (COMException ex) { return new([], null, $"0x{ex.HResult:X8} {ex.Message}"); }
    }

    private static bool SamePath(string a, string b) =>
        a.Length > 0 && b.Length > 0 && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    // ---- D1: Visible = true on an invisible document ---------------------------------------------------------

    private async Task<JsonObject> PartD1(FixtureSet fx)
    {
        var d1 = new JsonObject();
        log.Event("partD1.begin");
        await UserPrompt.Step(log, "D1-before-window",
            $"""
            As in part C: when you press Enter, the spike makes its SolidWorks (PID {Sw.Pid}) open every new document
            hidden, for {o.RaceSeconds} seconds, counting down here. Within those {o.RaceSeconds} seconds, in that SolidWorks
            click File > Open and open:
              {fx.PartB}
            Then wait here until the countdown ends; change nothing.
            """, askWhatYouSaw: false, ct);
        d1["window"] = await HiddenWindow("D1.fileOpen");
        d1["rightAfterRestore"] = await State("D1.rightAfterRestore", fx.PartB);
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
        d1["tenSecondsLater"] = await State("D1.tenSecondsLater", fx.PartB);
        d1["userInListingRightAfterRestore"] = Listed(d1["rightAfterRestore"], fx.PartB);

        // The invisible documents to show: the user's, if it is one, then one the spike makes for each kind missing.
        var cases = new JsonArray();
        d1["cases"] = cases;
        var user = await Call(app => Docs.Describe(app, fx.PartB));
        var have = new List<bool>();
        if (user is { Visible: false })
        {
            cases.Add(await ShowCase(fx, fx.PartB, "your own File > Open during the window", "D1-user", user));
            have.Add(user.HasModelView == true);
        }
        else
        {
            d1["userDocument"] = user is null ? "not open (the File > Open did not happen in time, or failed)" : "opened visible: no invisible document of yours to show";
        }
        foreach (bool withView in Kinds.Where(k => !have.Contains(k)))
        {
            string path = withView ? fx.HeavyPart : fx.Part;
            var made = await MakeInvisible(path, withView);
            cases.Add(await ShowCase(fx, path, made.How, withView ? "D1-spike-with-view" : "D1-spike-without-view", made.Info, made.Detail));
        }
        d1["closed"] = await CloseAll(fx, "D1-close");
        return d1;
    }

    private static bool? Listed(JsonNode? state, string path) =>
        state?["snapshot"]?["documents"] is JsonArray docs ? docs.Any(x => x?["path"]?.GetValue<string>() is { } p && SamePath(p, path)) : null;

    private sealed record Made(string How, DocInfo? Info, JsonNode? Detail);

    /// <summary>An invisible document made by the spike: without a model view, a writable hidden open (DocumentVisible
    /// false around OpenDoc6, as the user's open during the window); with one, a visible open then Visible = false.</summary>
    private async Task<Made> MakeInvisible(string path, bool withView)
    {
        if (!withView)
        {
            var (open, _) = await HiddenOpenCore(path, swOpenDocOptions_e.swOpenDocOptions_Silent, null);
            var info = await Call(app => Docs.Describe(app, path));
            return new("the spike's writable open with new documents hidden (no model view expected)", info, JsonLog.ToNode(open));
        }
        await Announce("D1-make-with-view",
            $"The spike now opens {Path.GetFileName(path)} normally (its window may flash up) and then hides it again.");
        var made = await Call(app =>
        {
            var opened = Docs.Open(app, path, swOpenDocOptions_e.swOpenDocOptions_Silent);
            using var com = new ComScope();
            var doc = com.Add(Docs.Find(app, path));
            if (doc is not null) doc.Visible = false;
            return new { opened, hidden = doc is not null };
        });
        var after = await Call(app => Docs.Describe(app, path));
        return new("the spike's visible open, then Visible = false (a model view expected)", after, JsonLog.ToNode(made));
    }

    /// <summary>Sets Visible = true on the invisible document at <paramref name="path"/> after the user's Enter, reads,
    /// and asks the user what appeared.</summary>
    private async Task<JsonObject> ShowCase(FixtureSet fx, string path, string how, string what, DocInfo? before, JsonNode? detail = null)
    {
        var c = new JsonObject
        {
            ["path"] = path,
            ["how"] = how,
            ["before"] = JsonLog.ToNode(before),
            ["hasModelView"] = before?.HasModelView,
            ["detail"] = detail,
        };
        await UserPrompt.Step(log, what,
            $"""
            {Path.GetFileName(path)} is open in the spike's SolidWorks but invisible ({how}). When you press Enter, the
            spike sets it visible (IModelDoc2.Visible = true). Then look at SolidWorks; change nothing.
            """, askWhatYouSaw: false, ct);
        c["set"] = JsonLog.ToNode(await Call(app =>
        {
            using var com = new ComScope();
            var doc = com.Add(Docs.Find(app, path));
            if (doc is null) return (object)new { found = false };
            var clock = Stopwatch.StartNew();
            try { doc.Visible = true; }
            catch (COMException ex) { return new { found = true, error = $"0x{ex.HResult:X8} {ex.Message}" }; }
            return new { found = true, seconds = clock.Elapsed.TotalSeconds };
        }));
        c["after"] = await State($"{what}.afterVisible", path);
        c["user"] = await User($"{what}-after-visible",
            $"Did {Path.GetFileName(path)} appear as a normal window, as if you had opened it yourself: the model in the view, " +
            "its feature tree on the left, its name in the title bar, in front? Anything odd (an empty view, no tree, not in front, no window at all)?");
        log.Event("D1.case", c.DeepClone());
        return c;
    }

    // ---- D3: a real hidden open as the window -------------------------------------------------------------------

    private async Task<JsonObject> PartD3(FixtureSet fx)
    {
        var d3 = new JsonObject { ["busySeconds"] = o.BusySeconds, ["heavyPart"] = fx.HeavyPart };
        log.Event("partD3.begin");
        await UserPrompt.Step(log, "D3-prepare",
            $"""
            Next, the spike opens a big part hidden, keeping its SolidWorks busy for about {o.BusySeconds} seconds, and you
            open another part during that time. Please do it in this order:
              1. In the spike's SolidWorks (PID {Sw.Pid}): File > Open. In the Open box, go to the folder
                   {fx.Folder}
                 and click part-b.SLDPRT ONCE, so it is highlighted. Do NOT click Open yet; leave the box open.
              2. Click into this terminal window and press Enter.
              3. Within a second or two this terminal prints  >>> NOW: click Open <<<
                 Then at once click the Open button in SolidWorks' Open box, once. SolidWorks is busy, so it may not
                 react straight away: that is expected; do not click again, just wait.
            Then wait here until the spike asks you something.
            """, askWhatYouSaw: false, ct);

        var (open, inWindow) = await HiddenOpenCore(fx.HeavyPart,
            swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly,
            new HiddenWindowWork(
                () =>
                {
                    Console.Error.WriteLine();
                    Console.Error.WriteLine("  >>> NOW: click Open in SolidWorks' Open box <<<");
                },
                (app, sinceHide) =>
                {
                    // Still hidden: keep SolidWorks busy with the opened part's rebuild until BusySeconds have passed since
                    // the hide (at most 50 rebuilds), as a slower open would.
                    var rebuilds = new List<double>();
                    string? error = null;
                    using var com = new ComScope();
                    var doc = com.Add(Docs.Find(app, fx.HeavyPart));
                    while (doc is not null && sinceHide.Elapsed.TotalSeconds < o.BusySeconds && rebuilds.Count < 50)
                    {
                        var one = Stopwatch.StartNew();
                        try { doc.ForceRebuild3(false); }
                        catch (COMException ex) { error = $"0x{ex.HResult:X8} {ex.Message}"; break; }
                        rebuilds.Add(Math.Round(one.Elapsed.TotalSeconds, 3));
                    }
                    return new { found = doc is not null, rebuilds, error, seconds = Math.Round(sinceHide.Elapsed.TotalSeconds, 3) };
                }));
        d3["hiddenOpen"] = JsonLog.ToNode(open);
        d3["window"] = inWindow;
        d3["listingRightAfterRestore"] = inWindow?["listingRightAfterRestore"]?.DeepClone();
        var right = await State("D3.rightAfterRestore", fx.PartB, fx.HeavyPart);
        d3["stateJustAfter"] = right;

        // Then later: poll for part-b for up to 30 s (it may land late), reading only.
        DocInfo? partB = null;
        var clock = Stopwatch.StartNew();
        string? firstSeenAt = null;
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            partB = await Call(app => Docs.Describe(app, fx.PartB));
            if (partB is not null) { firstSeenAt ??= JsonLog.Now(); break; }
            await Task.Delay(1000, ct);
        }
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        d3["later"] = await State("D3.later", fx.PartB, fx.HeavyPart);
        d3["partBFirstSeenByPollAt"] = firstSeenAt;

        bool? inRightAfter = inWindow?["listingRightAfterRestore"] is JsonArray l
            ? l.Any(x => x?["path"]?.GetValue<string>() is { } p && SamePath(p, fx.PartB))
            : null;
        bool? visibleInRightAfter = inWindow?["listingRightAfterRestore"] is JsonArray l2
            ? l2.FirstOrDefault(x => x?["path"]?.GetValue<string>() is { } p && SamePath(p, fx.PartB))?["visible"]?.GetValue<bool?>()
            : null;
        var laterInfo = await Call(app => Docs.Describe(app, fx.PartB));
        d3["partBInListingRightAfterRestore"] = inRightAfter;
        d3["partBVisibleRightAfterRestore"] = visibleInRightAfter;
        d3["partBLater"] = JsonLog.ToNode(laterInfo);
        // P5-2's rule: only invisible newcomers in the listing read right after the restore are shown; later ones are reported.
        d3["p52Would"] = laterInfo is null ? "nothing: part-b did not open"
            : inRightAfter == true && visibleInRightAfter == false ? "show it (invisible, in the listing right after the restore)"
            : inRightAfter == true ? "leave it (it was already visible right after the restore: the user's own)"
            : laterInfo.Visible == false ? "report it, not show it (it appeared invisible only after the restore listing)"
            : "leave it (it opened visible, after the restore)";
        d3["user"] = await User("D3-after",
            "Did part-b open? Did you see its window, and when: while SolidWorks was busy, right after, or not at all? " +
            "Did the Open box react to your click straight away?");

        if (laterInfo is { Visible: false })
        {
            d3["secondFileOpen"] = await User("D3b-open-again",
                $"""
                part-b is open in SolidWorks but invisible. Open it again the normal way: File > Open, then
                  {fx.PartB}
                and click Open. Change nothing; look at what appears.
                """);
            d3["afterSecondFileOpen"] = await State("D3b.afterSecondFileOpen", fx.PartB);
        }
        log.Event("D3.result", new { inRightAfter, visibleInRightAfter, p52Would = d3["p52Would"]?.GetValue<string>(), firstSeenAt });
        d3["closed"] = await CloseAll(fx, "D3-close");
        return d3;
    }

    // ---- D4 and D5: the user's taken-over part made writable; QuitDoc of a part the assembly holds -----------------

    private async Task<JsonObject> PartD4D5(FixtureSet fx)
    {
        var d = new JsonObject();
        log.Event("partD4.begin");
        var cuts = fx.PartFeatures.Where(f => f.Kind == "cut").Select(f => f.Name).ToList();
        string d4Feature = cuts.FirstOrDefault() ?? fx.PartFeatures[^1].Name;
        string d5Feature = cuts.LastOrDefault(n => n != d4Feature) ?? fx.PartFeatures.First(f => f.Name != d4Feature && f.Kind != "plane").Name;
        d["d4Feature"] = d4Feature;
        d["d5Feature"] = d5Feature;

        d["hiddenOpen"] = JsonLog.ToNode(await HiddenOpen(fx.Part));
        d["D4_userOpensPart"] = await User("D4-open-part",
            $"""
            The spike has opened this part hidden and read-only. In its SolidWorks (PID {Sw.Pid}), click File > Open and
            open it, as in part A:
              {fx.Part}
            Change nothing yet. Look at the title bar (part A showed "[Read-only]" there).
            """);
        d["D4_afterUserOpens"] = await State("D4.afterUserOpens", fx.Part);

        await UserPrompt.Step(log, "D4-before-set-writable",
            "When you press Enter, the spike asks SolidWorks to make that part writable again (SetReadOnlyState(false)). " +
            "If SolidWorks shows a message, read it, click its OK, and say what it said in the next answer.",
            askWhatYouSaw: false, ct);
        d["D4_setReadOnlyState"] = JsonLog.ToNode(await Call(app =>
        {
            using var com = new ComScope();
            var doc = com.Add(Docs.Find(app, fx.Part));
            if (doc is null) return (object)new { found = false };
            bool? before = doc.IsOpenedReadOnly();
            var clock = Stopwatch.StartNew();
            try
            {
                bool returned = doc.SetReadOnlyState(false);
                return new { found = true, before, returned, seconds = clock.Elapsed.TotalSeconds, after = doc.IsOpenedReadOnly() };
            }
            catch (COMException ex) { return new { found = true, before, error = $"0x{ex.HResult:X8} {ex.Message}" }; }
        }));
        d["D4_afterSet"] = await State("D4.afterSetReadOnlyStateFalse", fx.Part);
        d["D4_fileBefore"] = JsonLog.ToNode(Stamp(fx.Part));
        d["D4_userSaves"] = await User("D4-rename-and-save",
            $"""
            Look at the title bar: does it still say "[Read-only]"? Then, in the feature tree on the left, click
            {d4Feature} once, press F2, type {D4Name}, press Enter, and press Ctrl+S. Does it save without a message, or
            does SolidWorks warn or offer Save As (if Save As opens, click Cancel)? Saving this test file is fine.
            """);
        d["D4_fileAfter"] = JsonLog.ToNode(Stamp(fx.Part));
        d["D4_afterSave"] = await State("D4.afterUserSaves", fx.Part);

        log.Event("partD5.begin");
        d["D5_userRenamesAndOpensAssembly"] = await User("D5-rename-and-open-assembly",
            $"""
            Now, in the same part: click {d5Feature} once in the feature tree, press F2, type {D5Name}, press Enter.
            Do NOT save this one. Then click File > Open and open the assembly:
              {fx.Assembly}
            Look at the assembly closely: how many parts do you see in the graphics, and what does its tree show?
            (Remember it: you will compare after the next step.)
            """);
        d["D5_before"] = await State("D5.beforeQuitDoc", fx.Part, fx.Assembly);
        d["D5_namesBefore"] = JsonLog.ToNode(await Call(app => FeatureNames(app, fx.Part, d4Feature, d5Feature)));

        await Announce("D5-before-quitdoc",
            $"Next the spike calls QuitDoc on {Path.GetFileName(fx.Part)}, the part it opened hidden, while your assembly " +
            "holds it. Its window may close in front of you: that is what is measured.");
        d["D5_quitDoc"] = JsonLog.ToNode(await OwnOnly.Run(Sw, "spike 5 part D5 QuitDoc", app => QuitDoc(app, fx.Part), CallTimeout, ct));
        d["D5_after"] = await State("D5.afterQuitDoc", fx.Part, fx.Assembly);
        d["D5_namesAfter"] = JsonLog.ToNode(await Call(app => FeatureNames(app, fx.Part, d4Feature, d5Feature)));
        d["D5_userAfterQuitDoc"] = await User("D5-after-quitdoc",
            "Look at the assembly without changing anything, and compare with before: is the part still drawn, the same as " +
            "before? Does the tree look the same? Is the part's own window gone?");

        d["closed"] = await CloseAll(fx, "D5-close");
        return d;
    }

    /// <summary>The part's top-level feature names, and which of the renamed or original names are there.</summary>
    private static object FeatureNames(ISldWorks app, string path, string d4Feature, string d5Feature)
    {
        using var com = new ComScope();
        if (com.Add(Docs.Find(app, path)) is not ModelDoc2 doc) return new { open = false };
        var names = ModelReads.Tree(doc).Select(f => f.Name).ToList();
        return new
        {
            open = true,
            dirty = doc.GetSaveFlag(),
            readOnly = doc.IsOpenedReadOnly(),
            d4Renamed = names.Contains(D4Name),
            d4Original = names.Contains(d4Feature),
            d5Renamed = names.Contains(D5Name),
            d5Original = names.Contains(d5Feature),
            names,
        };
    }
}
