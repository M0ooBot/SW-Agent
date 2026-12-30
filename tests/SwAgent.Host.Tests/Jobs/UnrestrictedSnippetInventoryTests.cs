using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Core.Timing;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Interop;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// The unrestricted act over stand-ins (SPEC/11 §7.3): one inventory before the snippet and one light look before the act
/// boundary, every open document advised and the dirty bystanders vetoed, the refusal of a target closed after preflight, and
/// the disk copies finished and in the manifest before the act boundary.
/// </summary>
public sealed class UnrestrictedSnippetInventoryTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private const string ChangeId = "c_01M94WR4QPB5WRQMK53ZA9QY14";

    [Fact]
    public void One_inventory_serves_the_act_and_the_copies_are_complete_before_Acting() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "dirty");
        session["dirty"].Dirty = true;
        var request = session.Request("target");
        var manifest = Path.Combine(session.Data.BackupsDir, ChangeId, UnrestrictedCopies.FileName);
        var inventoriesAtActing = 0;
        int[] stampReadsAtActing = [];
        int[] flagReadsAtActing = [];
        JsonNode? written = null;

        var receipt = session.Act(request, boundary =>
        {
            if (boundary != ChangeBoundary.Acting)
                return;
            inventoriesAtActing = session.Inventories;
            stampReadsAtActing = [session["target"].StampReads, session["dirty"].StampReads];
            flagReadsAtActing = [session["target"].FlagReads, session["dirty"].FlagReads];
            written = JsonNode.Parse(File.ReadAllText(manifest));
            foreach (var copy in written!["disk"]!.AsArray())
                Assert.Equal(copy!["sha256"]!.GetValue<string>(),
                    Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(copy["copy"]!.GetValue<string>()))));
        });

        Assert.Equal(2, inventoriesAtActing); // the inventory, and the last look before the boundary
        Assert.Equal([2, 2], stampReadsAtActing); // the inventory's own check that the document did not change under it
        Assert.Equal([2, 1], flagReadsAtActing); // the last look costs a clean document one call and a dirty one none
        Assert.Equal(2, written!["disk"]!.AsArray().Count);
        Assert.True(File.Exists(Assert.Single(written["live"]!.AsArray())!["copy"]!.GetValue<string>()));
        Assert.Equal("verified", receipt["stage"]!.GetValue<string>());
    });

    [Theory]
    [InlineData("bystander", true)]
    [InlineData("target", true)]
    [InlineData("active", true)]
    [InlineData("bystander", false)]
    public void An_open_drawing_crosses_the_pipe_and_the_snippet_runs(string role, bool saved) => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("part");
        var drawing = session.AddDrawing("drawing", saved);
        if (role == "active")
            session.Active = drawing;
        var request = session.Dispatch(role == "target" ? "drawing" : null);

        var receipt = session.Act(request, _ => { });

        Assert.Equal("verified", receipt["stage"]!.GetValue<string>());
        Assert.Null(Assert.Single(request.Plan.Documents, document => document.Type == 3).Configuration);
    });

    [Fact]
    public void A_dirty_drawing_is_copied_repointed_watched_and_its_save_vetoed() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("part");
        var part = session["part"];
        var drawing = session.AddDrawing("drawing");
        (part.Dirty, drawing.Dirty) = (true, true);
        session.Dependencies.Add(part.FilePath);
        var request = session.Dispatch(null);
        var veto = 0;

        var receipt = session.Act(request, _ => { }, () => veto = drawing.Save());

        var live = session.Manifest()["live"]!.AsArray();
        string Copy(string path) => live.Single(row => row!["path"]!.GetValue<string>() == path)!["copy"]!.GetValue<string>();
        var drawingCopy = Copy(drawing.FilePath);
        Assert.EndsWith(".SLDDRW", drawingCopy, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(drawingCopy));
        Assert.Equal((drawingCopy, part.FilePath, Copy(part.FilePath)), Assert.Single(session.Repointed));
        var reference = Assert.Single(live.Single(row => row!["path"]!.GetValue<string>() == drawing.FilePath)!["references"]!.AsArray())!;
        Assert.True(reference["repointed"]!.GetValue<bool>());
        Assert.NotEqual(0, veto);
        Assert.Contains(receipt["vetoedSaves"]!.AsArray(), row => row!["title"]!.GetValue<string>() == "drawing - Sheet1");
        Assert.Empty(receipt["observation"]!["unobservedDocuments"]!.AsArray());
        Assert.Equal("unverified-copy", receipt["recoveryLevel"]!.GetValue<string>());
    });

    // On SolidWorks 2024 an advised application event sink can crash SolidWorks when documents are closed (spike 14).
    [Fact]
    public void An_unrestricted_write_subscribes_to_no_application_event() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target");
        var request = session.Request("target");

        session.Act(request, _ => { }, () =>
        {
            Assert.Equal(0, session.ApplicationEvents.Advised);
            Assert.Equal(1, session["target"].Point.Advised);
        });

        Assert.Equal(0, session.ApplicationEvents.Advised);
    });

    [Fact]
    public void The_act_is_timed_by_phase_with_the_last_look_apart() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "dirty");
        session["dirty"].Dirty = true;
        var request = session.Request("target");
        using var job = JobMeasurements.Start();

        session.Act(request, _ => { });

        Assert.Equal(["recheck", "backup", "snapshot", "lastLook", "snapshotDiff", "restoreSession", "report"],
            job.Phases().Select(phase => phase.Name));
    });

    [Fact]
    public void A_target_closed_after_preflight_is_refused_before_anything_is_copied() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "other");
        var request = session.Request("target");
        session.Close("target");
        var boundaries = new List<ChangeBoundary>();

        var error = Assert.Throws<IOException>(() => session.Act(request, boundaries.Add));

        Assert.Equal(SafetyRules.PlumbingScopeDrift, error.Data[SafetyRules.DataKey]);
        Assert.Empty(boundaries);
        Assert.False(Directory.Exists(Path.Combine(session.Data.BackupsDir, ChangeId)));
    });

    [Fact]
    public void Every_open_document_is_advised_before_the_snippet_and_a_dirty_bystanders_save_is_vetoed() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "dirty", "other");
        session["dirty"].Dirty = true;
        int[] advised = [];
        var vetoes = (Dirty: 0, Clean: 0);

        session.Act(session.Request("target"), _ => { }, () =>
        {
            advised = [.. session.Documents.Select(document => document.Point.Live.Count)];
            vetoes = (session["dirty"].Save(), session["other"].Save());
        });

        Assert.Equal([1, 1, 1], advised);
        Assert.NotEqual(0, vetoes.Dirty);
        Assert.Equal(0, vetoes.Clean);
    });

    [Fact]
    public void A_locked_source_is_named_in_the_manifest_and_a_finding() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "locked");
        var request = session.Request("target");
        using var held = new FileStream(session["locked"].FilePath, FileMode.Open, FileAccess.Read, FileShare.None);

        session.Act(request, _ => { });

        Assert.StartsWith(session["locked"].FilePath, Assert.Single(session.Manifest()["diskFailures"]!.AsArray())!.GetValue<string>(),
            StringComparison.Ordinal);
        Assert.Contains(session.Findings, finding => finding.Kind == "diskCopyFailed");
    });

    [Fact]
    public void A_document_that_appears_while_a_live_copy_is_saved_is_advised() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "dirty");
        session["dirty"].Dirty = true;
        session["dirty"].OnSave = () => session.Add("late");
        var request = session.Request("target");
        var advised = 0;
        var overwrite = 0;

        session.Act(request, _ => { }, () =>
        {
            advised = session["late"].Point.Live.Count;
            if (advised == 1)
                overwrite = session["late"].SaveAs(session["target"].FilePath + ".other");
        });

        Assert.Equal(1, advised);
        Assert.Equal(0, overwrite); // a new file: allowed
    });

    [Fact]
    public void A_document_that_becomes_dirty_during_the_health_read_gets_a_live_copy_and_the_veto() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "rebuilt");
        session["rebuilt"].OnHealth = () => session["rebuilt"].Dirty = true;
        var veto = 0;

        var receipt = session.Act(session.Request("target"), _ => { }, () => veto = session["rebuilt"].Save());

        var live = Assert.Single(session.Manifest()["live"]!.AsArray())!;
        Assert.True(File.Exists(live["copy"]!.GetValue<string>()));
        Assert.NotEqual(0, veto);
        Assert.Equal("unverified-copy", receipt["recoveryLevel"]!.GetValue<string>());
    });

    [Theory]
    [InlineData(1L << 50, false)] // room to spare
    [InlineData(1L << 30, false)] // tight room
    [InlineData(1L << 50, true)] // opened hidden by another client
    public void A_clean_document_that_appears_during_a_late_copy_is_advised_and_never_refuses_the_job(long free, bool hidden) =>
        SolidWorksEventsTests.OnSta(() =>
        {
            using var session = new FakeSession("target", "rebuilt");
            session["rebuilt"].OnHealth = () => session["rebuilt"].Dirty = true; // so a look makes the live copy
            session["rebuilt"].OnSave = () => session.Add("loaded").Visible = !hidden;
            session.FreeSpace = _ => free;
            var advised = 0;

            var receipt = session.Act(session.Request("target"), _ => { }, () => advised = session["loaded"].Point.Live.Count);

            Assert.Equal(1, advised);
            Assert.Equal("unverified-copy", receipt["recoveryLevel"]!.GetValue<string>());
            // Its saved file is copied, or named as not copied.
            var file = session["loaded"].FilePath;
            var copied = session.Manifest()["disk"]!.AsArray().Any(copy => copy!["source"]!.GetValue<string>() == file);
            var listed = session.Manifest()["diskFailures"]!.AsArray()
                .Any(failure => failure!.GetValue<string>() == $"{file}: {UnrestrictedSnippetAct.FoundTooLateForDisk}");
            Assert.True(free < 1L << 40 ? copied && !listed : listed && !copied);
        });

    [Fact]
    public void Documents_dirtied_one_after_another_by_the_copies_are_each_copied() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "a", "b", "c");
        session["a"].Dirty = true;
        session["a"].OnSave = () => session["b"].Dirty = true;
        session["b"].OnSave = () => session["c"].Dirty = true;
        var vetoes = 0;

        var receipt = session.Act(session.Request("target"), _ => { }, () => vetoes = session["b"].Save() + session["c"].Save());

        var live = session.Manifest()["live"]!.AsArray();
        Assert.Equal(3, live.Count);
        Assert.All(live, copy => Assert.True(File.Exists(copy!["copy"]!.GetValue<string>())));
        Assert.Equal(2, vetoes);
        Assert.Equal("unverified-copy", receipt["recoveryLevel"]!.GetValue<string>());
    });

    [Fact]
    public void What_still_turns_unsaved_after_three_rounds_is_vetoed_and_listed_and_the_job_runs() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "late0");
        var added = 0;
        void AddDirty()
        {
            var next = session.Add("late" + ++added);
            next.Dirty = true;
            next.OnSave = AddDirty;
        }
        session["late0"].Dirty = true;
        session["late0"].OnSave = AddDirty;
        var last = (Advised: 0, Veto: 0);
        var boundaries = new List<ChangeBoundary>();

        var receipt = session.Act(session.Request("target"), boundaries.Add,
            () => last = (session["late4"].Point.Live.Count, session["late4"].Save()));

        Assert.Equal(4, added); // the fourth is never copied, so nothing more appears
        Assert.Contains(ChangeBoundary.Acting, boundaries);
        Assert.Equal((1, 1), last);
        var failed = Assert.Single(session.Manifest()["live"]!.AsArray(), copy => copy!["copy"] is null)!;
        Assert.Equal((session["late4"].FilePath, UnrestrictedSnippetAct.FoundTooLateForLive),
            (failed["path"]!.GetValue<string>(), failed["error"]!.GetValue<string>()));
        Assert.Contains(session.Findings, finding => finding.Kind == "liveCopyFailed");
        Assert.Equal("disk-backup", receipt["recoveryLevel"]!.GetValue<string>());
    });

    [Fact]
    public void Many_late_files_are_one_finding_and_all_are_in_the_manifest() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "dirty");
        session["dirty"].Dirty = true;
        session["dirty"].OnSave = () =>
        {
            for (var index = 0; index < 25; index++)
                session.Add("late" + index);
        };

        session.Act(session.Request("target"), _ => { });

        var finding = Assert.Single(session.Findings, finding => finding.Kind == "diskCopyFailed");
        Assert.StartsWith("25 not copied (late0.SLDPRT, late1.SLDPRT, late2.SLDPRT and 22 more)", finding.Detail, StringComparison.Ordinal);
        Assert.Equal(25, session.Manifest()["diskFailures"]!.AsArray().Count);
    });

    [Fact]
    public void Many_documents_dirtied_too_late_are_one_finding_and_all_are_in_the_manifest() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "late0");
        var copies = 0;
        void Next()
        {
            // The third round's copy brings in five more dirty documents, which no round is left for.
            for (var index = 0; index < (copies == 3 ? 5 : copies < 3 ? 1 : 0); index++)
            {
                var next = session.Add($"late{copies + 1}-{index}");
                next.Dirty = true;
                next.OnSave = Next;
            }
            copies++;
        }
        session["late0"].Dirty = true;
        session["late0"].OnSave = Next;

        session.Act(session.Request("target"), _ => { });

        var finding = Assert.Single(session.Findings, finding => finding.Kind == "liveCopyFailed");
        Assert.StartsWith("5 not copied (", finding.Detail, StringComparison.Ordinal);
        Assert.Equal(5, session.Manifest()["live"]!.AsArray().Count(copy => copy!["copy"] is null));
    });

    [Fact]
    public void A_document_that_appears_during_the_tight_room_disk_copies_is_advised() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "dirty");
        session["dirty"].Dirty = true;
        var live = Path.Combine(session.Data.BackupsDir, ChangeId, UnrestrictedCopies.LiveFolder);
        FakeDocument? during = null;
        session.FreeSpace = _ =>
        {
            // The first space check after the live copies is the disk copies' own: the first look is over.
            if (Directory.Exists(live))
                during ??= session.Add("during");
            return 1L << 30;
        };
        var advised = 0;

        session.Act(session.Request("target"), _ => { }, () => advised = during!.Point.Live.Count);

        Assert.Equal(1, advised);
        Assert.Contains(session.Manifest()["diskFailures"]!.AsArray(),
            failure => failure!.GetValue<string>() == $"{during!.FilePath}: {UnrestrictedSnippetAct.FoundTooLateForDisk}");
    });

    [Theory]
    [InlineData(1L << 30, false, false)] // little to spare
    [InlineData(1L << 50, true, false)] // an untitled document has no size to estimate from
    [InlineData(1L << 50, false, true)]
    public void The_saved_files_are_copied_first_only_when_room_is_clearly_ample(long free, bool untitled, bool diskFirst) =>
        SolidWorksEventsTests.OnSta(() =>
        {
            using var session = new FakeSession("target", "dirty");
            session["dirty"].Dirty = true;
            if (untitled)
                session.Add("untitled", saved: false).Dirty = true;
            var disk = Path.Combine(session.Data.BackupsDir, ChangeId, UnrestrictedCopies.DiskFolder);
            bool? diskBeforeLive = null;
            session["dirty"].OnSave = () => diskBeforeLive = Directory.Exists(disk) && Directory.GetFiles(disk).Length != 0;
            session.FreeSpace = _ => free;

            session.Act(session.Request("target"), _ => { });

            Assert.Equal(diskFirst, diskBeforeLive);
            Assert.Equal(2, session.Manifest()["disk"]!.AsArray().Count);
        });

    [Fact]
    public void With_little_room_the_disk_copies_room_is_measured_after_the_live_copies() => SolidWorksEventsTests.OnSta(() =>
    {
        using var session = new FakeSession("target", "dirty");
        session["dirty"].Dirty = true;
        var live = Path.Combine(session.Data.BackupsDir, ChangeId, UnrestrictedCopies.LiveFolder);
        session.FreeSpace = _ => Directory.Exists(live) ? 1 : 1L << 30; // the live copy filled the volume

        session.Act(session.Request("target"), _ => { });

        var manifest = session.Manifest();
        Assert.True(File.Exists(Assert.Single(manifest["live"]!.AsArray())!["copy"]!.GetValue<string>()));
        Assert.Empty(manifest["disk"]!.AsArray());
        Assert.NotNull(manifest["diskSkipped"]);
        Assert.Contains(session.Findings, finding => finding.Kind == "diskCopySkipped");
    });

    private sealed class Holding : IWriteInputHold
    {
        public bool IsHolding => true;
        public bool WasReleasedByUser => false;
    }

    private sealed class FakeSession : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("SwAgentOneInventory");
        private readonly List<FakeDocument> _documents = [];
        private readonly ISldWorks _app;

        internal FakeSession(params string[] names)
        {
            foreach (var name in names)
                Add(name);
            Data = new DataRoot(Path.Combine(_folder.FullName, "data"));
            Directory.CreateDirectory(Data.Root);
            var point = ApplicationEvents = new SolidWorksEventsTests.FakeConnectionPoint(typeof(DSldWorksEvents).GUID);
            _app = StandIn.Create<SolidWorksEventsTests.IComApp>(
                ("GetDocuments", _ =>
                {
                    Inventories++;
                    return _documents.Select(document => (object)document.Model).ToArray();
                }),
                ("get_ActiveDoc", _ => Active?.Model),
                ("GetDocumentDependencies2", _ => Dependencies.SelectMany(path => new object[] { Path.GetFileName(path), path }).ToArray()),
                ("ReplaceReferencedDocument", args =>
                {
                    Repointed.Add(((string)args[0]!, (string)args[1]!, (string)args[2]!));
                    return true;
                }),
                ("GetDocumentVisible", _ => true),
                ("GetCurrentWorkingDirectory", _ => @"C:\Work"),
                ("FindConnectionPoint", args =>
                {
                    args[1] = point;
                    return null;
                }));
        }

        internal SolidWorksEventsTests.FakeConnectionPoint ApplicationEvents { get; }
        internal DataRoot Data { get; }
        internal int Inventories { get; private set; }
        internal Func<string, long>? FreeSpace { get; set; }
        internal List<JobFinding> Findings { get; } = [];
        internal IReadOnlyList<FakeDocument> Documents => _documents;
        internal FakeDocument this[string name] => _documents.Single(document => document.Name == name);

        internal FakeDocument Add(string name, bool saved = true)
        {
            var document = new FakeDocument(name, saved ? Path.Combine(_folder.FullName, name + ".SLDPRT") : "");
            _documents.Add(document);
            return document;
        }

        internal void Close(string name) => _documents.Remove(this[name]);

        internal JsonNode Manifest() =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(Data.BackupsDir, ChangeId, UnrestrictedCopies.FileName)))!;

        internal FakeDocument AddDrawing(string name, bool saved = true)
        {
            var document = new FakeDocument(name, saved ? Path.Combine(_folder.FullName, name + ".SLDDRW") : "", drawing: true);
            _documents.Add(document);
            return document;
        }

        internal FakeDocument? Active { get; set; }
        /// <summary>The files every live copy lists as referenced, and the references repointed in them.</summary>
        internal List<string> Dependencies { get; } = [];
        internal List<(string Copy, string From, string To)> Repointed { get; } = [];

        /// <summary>
        /// The dispatch of a plan built from the worker's real inventory, after the same trip as live: the preflight result on
        /// the pipe, the plan as the bridge reads it, and the dispatch as the worker reads it back. The preflight's window and
        /// ownership checks need a running SolidWorks and are left out.
        /// </summary>
        internal UnrestrictedSnippetActRequest Dispatch(string? target)
        {
            var states = AgentDocuments.Inventory(_app);
            var path = target is null ? null : this[target].FilePath;
            var request = new UnrestrictedSnippetRequest(new(4242, Started), "worker-1", "ctx.SetResult(1);", "Fix a dimension.",
                path is null ? [] : [path], null, [], 10, "session-1");
            var plan = new UnrestrictedSnippetPlan(request, "34.1.1", [.. states.Where(state => state.Path == path)], [], states);
            var wire = new JsonObject { [UnrestrictedSnippetPlan.Field] = plan.ToJson() }.ToJsonString();
            var read = UnrestrictedSnippetPlan.Parse(JsonNode.Parse(wire)![UnrestrictedSnippetPlan.Field]!);
            var act = new UnrestrictedSnippetActRequest(ChangeId, "session-1", Guid.NewGuid().ToString("N"), read.ComputeHash(), read);
            return UnrestrictedSnippetActRequest.Parse(JsonElement.Parse(act.ToPayload().GetRawText()));
        }

        internal UnrestrictedSnippetActRequest Request(string target)
        {
            var states = AgentDocuments.Inventory(_app);
            var chosen = states.Single(state => state.Path == this[target].FilePath);
            var request = new UnrestrictedSnippetRequest(new(4242, Started), "worker-1", "ctx.SetResult(1);", "Fix a dimension.",
                [chosen.Path], null, [], 10, "session-1");
            var plan = new UnrestrictedSnippetPlan(request, "34.1.1", [chosen], [], states);
            Inventories = 0;
            foreach (var document in _documents)
                (document.StampReads, document.FlagReads) = (0, 0);
            return new(ChangeId, "session-1", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        }

        internal JsonObject Act(UnrestrictedSnippetActRequest request, Action<ChangeBoundary> boundary, Action? snippet = null)
        {
            var act = new UnrestrictedSnippetAct(request, new AttachedInstance(4242, Started, "34.1.1", _app), Data, new Holding(),
                boundary, (_, _) =>
                {
                    snippet?.Invoke();
                    return null;
                }, _ => false, Findings.Add, CancellationToken.None)
            { FreeSpace = FreeSpace ?? new Func<string, long>(_ => 1L << 50) };
            return act.Run();
        }

        public void Dispose() => _folder.Delete(recursive: true);
    }

    private sealed class FakeDocument
    {
        internal FakeDocument(string name, string path, bool drawing = false)
        {
            Name = name;
            FilePath = path;
            if (path.Length != 0)
                File.WriteAllText(path, name);
            _events = drawing ? typeof(DDrawingDocEvents) : typeof(DPartDocEvents);
            Point = new SolidWorksEventsTests.FakeConnectionPoint(_events.GUID);
            (string, Func<object?[], object?>)[] answers =
            [
                ("GetPathName", _ => FilePath),
                ("GetTitle", _ => drawing ? Name + " - Sheet1" : Name + ".SLDPRT"),
                ("GetType", _ => drawing ? 3 : 1),
                ("get_SelectionManager", _ => null),
                ("get_Visible", _ => Visible),
                ("GetSaveFlag", _ =>
                {
                    FlagReads++;
                    return Dirty;
                }),
                ("GetUpdateStamp", _ =>
                {
                    StampReads++;
                    return 7;
                }),
                ("get_ConfigurationManager", _ => StandIn.Create<ConfigurationManager>(
                    ("get_ActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => "Default"))))),
                ("GetActiveSketch2", _ =>
                {
                    OnHealth?.Invoke();
                    throw Marshal.GetExceptionForHR(unchecked((int)0x80004005))!; // no health in a stand-in
                }),
                ("get_Extension", _ => StandIn.Create<ModelDocExtension>(
                    ("get_NeedsRebuild2", _ => throw Marshal.GetExceptionForHR(unchecked((int)0x80004005))!), // no health here either
                    ("SaveAs3", args =>
                    {
                        OnSave?.Invoke();
                        File.WriteAllText((string)args[0]!, "live");
                        return true;
                    }))),
                ("FindConnectionPoint", args =>
                {
                    args[1] = Point;
                    return null;
                })
            ];
            Model = drawing
                ? (ModelDoc2)StandIn.Create<SolidWorksEventsTests.IComDrawing>(answers)
                : (ModelDoc2)StandIn.Create<SolidWorksEventsTests.IComPart>(answers);
        }

        private readonly Type _events;

        internal string Name { get; }
        internal string FilePath { get; }
        internal ModelDoc2 Model { get; }
        internal SolidWorksEventsTests.FakeConnectionPoint Point { get; }
        internal bool Dirty { get; set; }
        internal bool Visible { get; set; } = true;
        internal int StampReads { get; set; }
        internal int FlagReads { get; set; }
        internal Action? OnSave { get; set; }
        internal Action? OnHealth { get; set; }

        internal int Save() => Raise("FileSaveNotify", FilePath);

        internal int SaveAs(string file) => Raise("FileSaveAsNotify", file);

        private int Raise(string name, string file) => Point.Raise(_events.GetMethod(name)!
            .GetCustomAttributes(typeof(DispIdAttribute), false).Cast<DispIdAttribute>().Single().Value, file).Result;
    }
}
