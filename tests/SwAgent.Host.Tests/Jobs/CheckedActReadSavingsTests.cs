using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Core.Timing;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/12: reads that told a write nothing are gone. Each saving is counted, and a change made by someone else at the moments the
/// removed read covered is still refused before the write reports success.
/// </summary>
public sealed partial class CheckedActRecheckTests
{
    private const string Changed = "A pre-existing SolidWorks document changed during the negotiated write";

    [Fact]
    public Task An_unchanged_selection_is_compared_without_listing_the_documents_again() => OnSta(() =>
    {
        // Every bystander used to take the slow comparison, which lists all open documents once for each of them.
        int ListingsAfterTheSnippet(int bystanders, bool selected)
        {
            using var act = new ActHarness("live-edit", bystanders);
            if (selected)
                foreach (var part in act.Bystanders)
                    part.Picks.Add([7]);
            var verifying = 0;
            act.Boundary = boundary =>
            {
                if (boundary == ChangeBoundary.Verifying)
                    verifying = act.Listings;
            };

            Assert.Null(act.RunThrough());
            return act.Listings - verifying;
        }

        Assert.Equal(ListingsAfterTheSnippet(1, selected: false), ListingsAfterTheSnippet(3, selected: false));
        Assert.Equal(ListingsAfterTheSnippet(1, selected: true), ListingsAfterTheSnippet(3, selected: true));
    });

    [Theory]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("replaced")]
    public Task A_bystanders_changed_selection_is_still_refused(string change) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 2);
        var bystander = act.Bystanders[1];
        bystander.Picks.Add([7]);
        act.Snippet = () =>
        {
            if (change == "added")
                bystander.Picks.Add([8]);
            else if (change == "removed")
                bystander.Picks.Clear();
            else
                bystander.Picks[0] = [9];
        };

        var error = Assert.IsType<IOException>(act.RunThrough());

        Assert.StartsWith(Changed, error.Message, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_selection_SolidWorks_calls_the_same_entity_passes_though_its_reference_bytes_differ() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1);
        var bystander = act.Bystanders[0];
        bystander.Picks.Add([7]);
        bystander.SameEntities.Add((7, 9));
        act.Snippet = () => bystander.Picks[0] = [9];

        Assert.Null(act.RunThrough());
    });

    [Fact]
    public Task The_targets_content_is_not_read_by_the_check_that_ignores_it() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1);
        var (target, bystander) = (0, 0);
        act.Boundary = boundary =>
        {
            if (boundary == ChangeBoundary.Verifying)
                (target, bystander) = (act.Part.ContentReads, act.Bystanders[0].ContentReads);
        };

        Assert.Null(act.RunThrough());

        Assert.Equal(target, act.Part.ContentReads);
        Assert.Equal(bystander + 1, act.Bystanders[0].ContentReads);
    });

    [Theory]
    [InlineData("property")]
    [InlineData("stamp")]
    [InlineData("title")]
    public Task A_bystander_the_snippet_changed_is_still_refused(string change) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1);
        act.Snippet = () => Tamper(act.Bystanders[0], change);

        var error = Assert.IsType<IOException>(act.RunThrough());

        Assert.StartsWith(Changed, error.Message, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData("closed")]
    [InlineData("path")]
    public Task A_target_that_left_or_moved_is_still_refused(string change) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1);
        act.Snippet = () =>
        {
            if (change == "closed")
                act.Target = null;
            else
                act.Part.Drift("path");
        };

        Assert.NotNull(act.RunThrough());
        Assert.Null(act.Result);
    });

    [Fact]
    public Task An_assembly_edit_without_inputs_reads_no_bystander_after_acting_until_it_compares() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1);
        var atSnippet = 0;
        act.Snippet = () => atSnippet = act.Bystanders[0].ContentReads;

        Assert.Null(act.RunThrough());

        // The baseline and the check after the checkpoint before the snippet, the comparison after it; no capture at the start of it.
        Assert.Equal(2, atSnippet);
        Assert.Equal(3, act.Bystanders[0].ContentReads);
    });

    [Theory]
    [InlineData("at-acting", "property")]
    [InlineData("at-acting", "stamp")]
    [InlineData("in-snippet", "property")]
    public Task An_assembly_edit_still_refuses_a_bystander_changed_around_the_removed_capture(string moment, string change) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1);
        void Change() => Tamper(act.Bystanders[0], change);
        if (moment == "at-acting")
            act.Boundary = boundary =>
            {
                if (boundary == ChangeBoundary.Acting)
                    Change();
            };
        else
            act.Snippet = Change;

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains("protected document 'Bystander0'", error.Message, StringComparison.Ordinal);
        Assert.Null(act.Result);
    });

    [Fact]
    public Task A_capture_of_chosen_documents_reads_only_those_and_still_notices_that_one_left() => OnSta(() =>
    {
        var parts = new[] { new Part { Title = "Kept" }, new Part { Title = "Skipped" } };
        var open = parts.ToList();
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => open.Select(part => (object)part.Model).ToArray()),
            ("get_ActiveDoc", _ => parts[1].Model), ("get_CommandInProgress", _ => false));
        using var ui = new UiDocumentScope();
        var kept = ui.Identify(parts[0].Model).Identity;

        var state = ClosedStepAct.CaptureSession(app, ui, CancellationToken.None, only: new HashSet<Guid> { kept });

        Assert.Equal(kept, Assert.Single(state.Models).Key);
        Assert.Equal((1, 0), (parts[0].ContentReads, parts[1].ContentReads));
        open.Remove(parts[0]);
        Assert.Empty(ClosedStepAct.CaptureSession(app, ui, CancellationToken.None, only: new HashSet<Guid> { kept }).Models);
    });

    [Fact]
    public Task An_assembly_creation_with_inputs_reads_each_document_once_more_before_creating() => OnSta(() =>
    {
        using var act = new ActHarness("create-assembly-input", bystanders: 1);

        var atCreation = (Bystander: 0, Input: 0);
        act.Creating = () =>
        {
            atCreation = (act.Bystanders[0].ContentReads, act.Input!.ContentReads);
            throw new Reached();
        };

        act.RunThrough();

        Assert.Equal(["recheck []", "acting", "newDocument"], act.Events);
        // The baseline, the check after the preflight, and one capture after the inputs opened, which is also the comparison.
        Assert.Equal((3, 1), atCreation);
    });

    [Theory]
    [InlineData("property")]
    [InlineData("stamp")]
    public Task A_bystander_changed_while_the_inputs_open_is_still_refused_before_the_document_is_created(string change) => OnSta(() =>
    {
        using var act = new ActHarness("create-assembly-input", bystanders: 1);
        var bystander = act.Bystanders[0];
        act.Opening = () => Tamper(bystander, change);

        var error = act.RunThrough();

        Assert.StartsWith(Changed, Assert.IsType<IOException>(error).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("newDocument", act.Events);
    });

    [Theory]
    [InlineData("property")]
    [InlineData("stamp")]
    public Task A_bystander_changed_after_that_capture_is_refused_by_the_check_after_creation(string change) => OnSta(() =>
    {
        // An assembly template with two configurations is closed before the snippet, after the bystanders are compared.
        using var act = new ActHarness("create-assembly-input", bystanders: 1);
        var created = new Assembly { Configurations = ["Default", "Alternate"] };
        var bystander = act.Bystanders[0];
        act.Creating = () =>
        {
            Tamper(bystander, change);
            act.Target = created.Model;
            return created.Model;
        };
        act.Closing = () => act.Target = null;

        var error = act.RunThrough();

        Assert.StartsWith(Changed, Assert.IsType<IOException>(error).Message, StringComparison.Ordinal);
    });

    [Fact]
    public Task An_assembly_edit_names_the_time_of_its_reads_and_counts_its_captures() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1);
        act.Bystanders[0].Drift("dirty");
        using var measured = JobMeasurements.Start();

        Assert.Null(act.RunThrough());

        var phases = measured.Phases().Select(phase => phase.Name.Split('/')[^1]).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("assemblyRead", phases);
        Assert.Contains("protectedParts", phases);
        Assert.Contains("restoreSession", phases);
        // The reads inside another phase stay in it, and the captures keep theirs.
        Assert.Contains("snapshot", phases);
        Assert.Contains("backup", phases);
        Assert.Equal([(2, 1), (2, 1)], measured.Captures.Where(capture => capture.Documents == 2)
            .Select(capture => (capture.Documents, capture.Dirty)).Take(2));
    });

    [Fact]
    public Task The_second_pass_over_the_protected_parts_is_not_counted_as_restoring_the_session() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", component: true);
        // Measured from the snippet on, so the first pass, before it, is not in these figures.
        JobMeasurements? measured = null;
        act.Snippet = () => measured = JobMeasurements.Start();

        Assert.Null(act.RunThrough());

        using var after = Assert.IsType<JobMeasurements>(measured);
        var phases = after.Phases().Select(phase => phase.Name.Split('/')[^1]).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("protectedParts", phases);
        Assert.Contains("restoreSession", phases);
    });

    [Fact]
    public Task A_first_save_times_its_last_read_of_the_live_part() => OnSta(() =>
    {
        using var act = new ActHarness("first-save-run");
        act.Snippet = () => act.Runtime!.FirstSaveOpenPart(act.Part.Title, SwPath.From(act.NativeDestination!, CallerContext.Windows));
        using var measured = JobMeasurements.Start();

        Assert.Null(act.RunThrough());

        Assert.Contains(measured.Phases(), phase => phase.Name.Split('/')[^1] == "nativeMatches");
    });

    [Fact]
    public Task Reading_the_dependencies_has_its_own_time() => OnSta(() =>
    {
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => Array.Empty<object>()));
        using var measured = JobMeasurements.Start();

        Assert.Empty(LoadedPartEdit.ReadDependencies(app, CancellationToken.None));

        Assert.Equal("dependencies", Assert.Single(measured.Phases()).Name);
    });

    [Fact]
    public Task An_export_validates_once_between_the_snippet_and_the_publication() => OnSta(() =>
    {
        using var act = new ActHarness("export-run", bystanders: 1);
        var (after, publishing) = (default((int, int)), default((int, int)?));
        act.Snippet = () => after = (act.Part.ContentReads, act.Bystanders[0].ContentReads);
        // The first call is the publication's own, before the check that compares.
        act.Publishing = () => publishing ??= (act.Part.ContentReads, act.Bystanders[0].ContentReads);

        Assert.Null(act.RunThrough());

        Assert.Equal(after, publishing);
        Assert.True(File.Exists(act.Destination));
    });

    [Theory]
    [InlineData("in-snippet", "bystander")]
    [InlineData("in-snippet", "target")]
    [InlineData("in-snippet", "copy")]
    [InlineData("in-preflight", "bystander")]
    [InlineData("in-preflight", "target")]
    [InlineData("before-publishing", "target")]
    public Task An_export_tampered_with_before_the_publication_publishes_nothing(string moment, string what) => OnSta(() =>
    {
        using var act = new ActHarness("export-run", bystanders: 1);
        void Change()
        {
            if (what == "copy")
                File.WriteAllText(Directory.EnumerateFiles(act.BackupDirectory, "checkpoint-*.sldprt", SearchOption.AllDirectories)
                    .Single(), "changed copy");
            else
                Tamper(what == "target" ? act.Part : act.Bystanders[0], "property");
        }
        var rechecks = 0;
        if (moment == "in-snippet")
            act.Snippet = Change;
        else if (moment == "in-preflight")
            act.Rechecking = () =>
            {
                // The second repeated preflight is the one before the publication.
                if (++rechecks == 2)
                    Change();
            };
        else
            act.Publishing = Change;

        Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.False(File.Exists(act.Destination));
        var manifest = File.ReadAllText(Path.Combine(act.BackupDirectory, "manifest.json"));
        Assert.Contains("\"stage\":\"staged\"", manifest, StringComparison.Ordinal);
        Assert.Null(act.Result);
    });

    [Fact]
    public Task A_batch_compares_the_session_inside_each_publication_only() => OnSta(() =>
    {
        using var act = new ActHarness("export-batch-run", bystanders: 1);
        var (after, publishing) = (-1, default(int?));
        act.Snippet = () => after = act.Bystanders[0].ContentReads;
        act.Publishing = () => publishing ??= act.Bystanders[0].ContentReads;

        Assert.Null(act.RunThrough());

        Assert.Equal(after, publishing);
        Assert.All(act.Batch, item => Assert.True(File.Exists(item.Destination)));
    });

    [Theory]
    [InlineData("in-snippet")]
    [InlineData("in-preflight")]
    [InlineData("before-publishing")]
    public Task A_batch_tampered_with_before_publishing_publishes_nothing_and_names_the_change(string moment) => OnSta(() =>
    {
        using var act = new ActHarness("export-batch-run", bystanders: 1);
        void Change() => Tamper(act.Bystanders[0], "property");
        var rechecks = 0;
        if (moment == "in-snippet")
            act.Snippet = Change;
        else if (moment == "in-preflight")
            act.Rechecking = () =>
            {
                if (++rechecks == 2)
                    Change();
            };
        else
            act.Publishing = Change;

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains("Bystander0", error.Message, StringComparison.Ordinal);
        Assert.All(act.Batch, item => Assert.False(File.Exists(item.Destination)));
    });

    [Theory]
    [InlineData("live-edit", true)]
    [InlineData("live-save", true)]
    [InlineData("first-save", true)]
    [InlineData("first-save-unverified", false)]
    [InlineData("live-edit-disk-backup", false)]
    [InlineData("create-part", false)]
    public Task The_repeated_preflight_is_told_only_of_a_verified_checkpoint(string route, bool verified) => OnSta(() =>
    {
        using var act = new ActHarness(route);

        act.Run(stopAtRecheck: true);

        Assert.Equal(verified, act.Checkpointed is not null);
        if (verified)
            Assert.Equal(act.Part.Title, act.Checkpointed!.Title);
    });

    [Theory]
    [InlineData("none", 1)]
    [InlineData("same", 0)]
    [InlineData("changed-since", 1)]
    public Task The_content_probe_is_skipped_only_for_the_checkpointed_state(string held, int reads) => OnSta(() =>
    {
        var part = new Part();
        var app = App(part);
        var state = AgentDocuments.Inventory(app).Single();
        var checkpointed = held == "none" ? null : state;
        if (held == "changed-since")
            part.Drift("stamp");
        using var resolved = AgentDocuments.Resolve(app, state.DocumentRef);
        var before = part.ContentReads;

        Assert.False(AgentWritePreflight.ProbeCheckpointContent(resolved, new WaiverCollector(["backup"]), checkpointed,
            CancellationToken.None));

        // The probe is one content read, which walks the features once.
        Assert.Equal(reads, part.ContentReads - before);
    });

    [Theory]
    [InlineData("property")]
    [InlineData("stamp")]
    public Task A_target_changed_during_the_repeated_preflight_is_refused_before_acting(string change) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit");
        act.Rechecking = () => Tamper(act.Part, change);

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains(act.Part.Title, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acting", act.Events);
    });

    [Fact]
    public Task A_first_save_does_not_read_the_part_again_after_its_checkpoint() => OnSta(() =>
    {
        using var act = new ActHarness("first-save-run");
        var rechecked = 0;
        act.Rechecking = () => rechecked = act.Part.ContentReads;

        act.Run(stopAtRecheck: false);

        Assert.Equal(["recheck [checkpoint]", "acting"], act.Events);
        // Only the session comparison before Acting, which walks the features once.
        Assert.Equal(rechecked + 1, act.Part.ContentReads);
    });

    [Theory]
    [InlineData("in-preflight", "property")]
    [InlineData("in-preflight", "stamp")]
    [InlineData("in-snippet", "property")]
    [InlineData("in-snippet", "stamp")]
    public Task A_first_save_of_a_part_changed_after_its_checkpoint_saves_nothing(string moment, string change) => OnSta(() =>
    {
        using var act = new ActHarness("first-save-run");
        if (moment == "in-preflight")
            act.Rechecking = () => Tamper(act.Part, change);
        act.Snippet = () =>
        {
            if (moment == "in-snippet")
                Tamper(act.Part, change);
            act.Runtime!.FirstSaveOpenPart(act.Part.Title, SwPath.From(act.NativeDestination!, CallerContext.Windows));
        };

        Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.False(File.Exists(act.NativeDestination));
    });

    [Fact]
    public Task An_assembly_edit_starts_from_the_repeated_preflights_read() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1);
        var atSnippet = 0;
        act.Snippet = () => atSnippet = act.Assembly!.SnapshotReads;

        Assert.Null(act.RunThrough());

        // The repeated preflight's read and the checkpoint's comparison of the source with it.
        Assert.Equal(2, atSnippet);
    });

    [Fact]
    public Task An_assembly_changed_after_the_repeated_preflight_read_it_is_refused_before_acting() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly");
        act.AfterRecheckRead = () => act.Assembly!.Properties = ["Tampered"];

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains("changed during checkpoint capture", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acting", act.Events);
    });

    // SPEC/12: a freshly opened assembly's update stamp can move once during the capture with nothing else different.
    // SolidWorks' own first save-copy moves the stamp and turns the save flag on; the stamp alone is the second case.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_capture_stopped_only_by_its_own_save_copy_is_repeated_once(bool marksUnsaved) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1, realPreflight: true);
        var copies = 0;
        act.Assembly!.FreshlyOpened = marksUnsaved;
        act.Assembly.Saving = () =>
        {
            if (copies++ == 0 && !marksUnsaved)
                act.Assembly.Stamp++;
        };

        Assert.Null(act.RunThrough());

        Assert.Equal(marksUnsaved, act.Findings.Any(finding => finding.Kind == "assemblyMarkedUnsaved"));
        Assert.False((bool)act.Result!["checkpointRepeated"]!["saveFlagBefore"]!);
        Assert.Equal(marksUnsaved, (bool)act.Result["checkpointRepeated"]!["saveFlagAfter"]!);
        // The user had no unsaved change before, so the receipt says the write left one.
        Assert.Equal(marksUnsaved, (bool)act.Result["saveFlagSet"]!);

        Assert.Equal(2, copies);
        var finding = Assert.Single(act.Findings, finding => finding.Kind == "checkpointRepeated");
        Assert.Contains("(30 to 31)", finding.Detail, StringComparison.Ordinal);
        Assert.Contains("the save-copy", finding.Detail, StringComparison.Ordinal);
        Assert.Equal(31, (int?)act.Result!["checkpointRepeated"]!["stampAfter"]);
        Assert.Single(Directory.GetDirectories(act.BackupDirectory, "checkpoint-*", SearchOption.AllDirectories));
    });

    // The copy of a capture that only our save-copy stopped is thrown away unopened; the one kept is opened and read back.
    [Fact]
    public Task The_discarded_copy_is_neither_opened_nor_read_back() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1, realPreflight: true);
        act.Assembly!.FreshlyOpened = true;
        var steps = new List<string>();
        act.Phase = steps.Add;

        Assert.Null(act.RunThrough());

        Assert.Equal(["saveAs.begin", "saveAs.end", "repeat", "saveAs.begin", "saveAs.end", "reopen.begin", "reopen.end",
            "source.verify.begin", "source.verify.end"], steps);
    });

    // Without the repeat there is no second capture to show what else differs, so the copy is verified and the refusal names it.
    [Fact]
    public Task A_copy_of_a_confirmed_plan_is_verified_before_its_refusal() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true,
            parameters: new JsonObject { ["discardUnsaved"] = true });
        act.Assembly!.FreshlyOpened = true;
        var steps = new List<string>();
        act.Phase = steps.Add;

        Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains("reopen.begin", steps);
    });

    // SPEC/12: a virtual part is in the assembly's own file, and neither the preflight nor the discarded copy reads it again.
    [Theory]
    [InlineData("never")]
    [InlineData("in-the-save-copy")]
    [InlineData("between-the-captures")]
    public Task A_virtual_part_changed_across_the_repeat_is_refused_before_acting(string moment) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true, virtualComponent: true);
        // A feature's type is in the part's content, and not in what the session comparison of open documents reads.
        var type = "RefPlane";
        act.Component!.Part.Tree = StandIn.Create<Feature>(("get_Name", _ => "Plane1"), ("GetTypeName2", _ => type),
            ("IsSuppressed2", _ => NotSuppressedState), ("GetFirstSubFeature", _ => null), ("GetNextFeature", _ => null),
            ("GetNextSubFeature", _ => null), ("GetFirstDisplayDimension", _ => null), ("GetSpecificFeature2", _ => null));
        var copies = 0;
        act.Assembly!.FreshlyOpened = true;
        act.Assembly.Saving = () =>
        {
            if (copies++ == 0 && moment == "in-the-save-copy")
                type = "Tampered";
        };
        act.Phase = phase =>
        {
            if (phase == "repeat" && moment == "between-the-captures")
                type = "Tampered";
        };

        var error = act.RunThrough();

        if (moment == "never")
        {
            Assert.Null(error);
            Assert.Equal(2, copies);
            return;
        }
        Assert.Contains(moment == "in-the-save-copy"
                ? "embedded part content changed during checkpoint capture"
                : "changed while the capture was repeated",
            Assert.IsAssignableFrom<IOException>(error).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acting", act.Events);
        if (moment == "in-the-save-copy")
            Assert.Empty(Directory.GetDirectories(act.BackupDirectory, "checkpoint-*", SearchOption.AllDirectories));
    });

    [Fact]
    public Task An_assembly_edit_and_its_checkpoint_say_that_an_embedded_parts_relation_was_not_read() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true, virtualComponent: true);
        act.Component!.Part.Tree = SketchLinkRelationTests.ConvertedFaceSketch();
        act.Assembly!.FreshlyOpened = true;

        Assert.Null(act.RunThrough());

        Assert.Single(act.Findings, finding => finding.Kind == "sketchRelationNotRead");
        var checkpoint = Assert.Single(Directory.GetFiles(act.BackupDirectory, "checkpoint.json", SearchOption.AllDirectories));
        Assert.Contains("one or more sketch relations", File.ReadAllText(checkpoint), StringComparison.Ordinal);
    });

    [Fact]
    public Task A_second_movement_of_the_update_stamp_is_refused() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true);
        var copies = 0;
        act.Assembly!.Saving = () =>
        {
            copies++;
            act.Assembly.Stamp++;
        };

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Equal(2, copies);
        Assert.Contains("update stamp changed during checkpoint capture (31 to 32)", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acting", act.Events);
    });

    // What someone else does after the first capture was compared and before the second one is done.
    [Theory]
    [InlineData("content")]
    [InlineData("stamp")]
    [InlineData("save flag")]
    [InlineData("bystander")]
    public Task A_change_between_the_two_captures_is_refused(string change) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1, realPreflight: true);
        var copies = 0;
        act.Assembly!.Saving = () =>
        {
            if (copies++ == 0)
                act.Assembly.Stamp++;
        };
        act.Phase = phase =>
        {
            if (phase != "repeat")
                return;
            if (change == "content")
                act.Assembly.Properties = ["Tampered"];
            else if (change == "stamp")
                act.Assembly.Stamp++;
            else if (change == "save flag")
                act.Assembly.Dirty = true;
            else
                act.Bystanders[0].Properties = ["Tampered"];
        };

        Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.DoesNotContain("acting", act.Events);
        Assert.Contains(act.Findings, finding => finding.Kind == "checkpointRepeated");
    });

    [Fact]
    public Task A_capture_is_not_repeated_without_compute_time_for_it() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true) { ComputeLeft = TimeSpan.Zero };
        var copies = 0;
        act.Assembly!.Saving = () =>
        {
            if (copies++ == 0)
                act.Assembly.Stamp++;
        };

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Equal(1, copies);
        Assert.Contains("The capture was not repeated", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acting", act.Events);
        Assert.Empty(Directory.GetDirectories(act.BackupDirectory, "checkpoint-*", SearchOption.AllDirectories));
    });

    // The first capture ends at its save-copy, so its time says nothing of the hidden open; the preflight's time stands for it.
    [Fact]
    public Task The_time_for_a_repeat_counts_what_the_first_capture_left_out() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true) { ComputeLeft = TimeSpan.FromSeconds(8) };
        var copies = 0;
        act.Assembly!.FreshlyOpened = true;
        act.Assembly.Saving = () => copies++;
        // A preflight of one second: the repeat and the verification need about fifteen, and without the two preflights that stand
        // for what the first capture left out about six.
        act.Assembly.Reading = () => Thread.Sleep(1000);

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Equal(1, copies);
        Assert.Contains("The capture was not repeated", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acting", act.Events);
    });

    [Fact]
    public Task A_slow_hidden_open_in_the_repeat_refuses_before_the_snippet() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true) { ComputeLeft = TimeSpan.FromSeconds(8) };
        var copies = 0;
        act.Assembly!.FreshlyOpened = true;
        act.Assembly.Saving = () => copies++;
        act.Phase = phase =>
        {
            if (phase == "reopen.begin")
                Thread.Sleep(2000);
        };

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Equal(2, copies);
        Assert.Contains("The snippet was not run after the repeated capture", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acting", act.Events);
    });

    // The same check holds a write that needed no repeat: nothing else looks at the time before the snippet.
    [Fact]
    public Task An_edit_without_a_repeat_is_not_run_without_time_to_verify_it() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true) { ComputeLeft = TimeSpan.FromSeconds(3) };
        var ran = false;
        act.Snippet = () => ran = true;
        act.Phase = phase =>
        {
            if (phase == "reopen.begin")
                Thread.Sleep(2000);
        };

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.StartsWith("The snippet was not run: too little time to verify it, which would need about", error.Message, StringComparison.Ordinal);
        Assert.False(ran);
        Assert.DoesNotContain("acting", act.Events);
        Assert.Single(act.TimeChecks, line => line.Contains(" before-snippet needSeconds=", StringComparison.Ordinal));
    });

    // The open of a declared part comes after the check and nothing has timed it, so it has an allowance of its own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_part_the_worker_opens_has_time_allowed_for_it(bool withInput) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: withInput) { ComputeLeft = TimeSpan.FromSeconds(8) };

        var error = act.RunThrough();

        if (!withInput)
        {
            Assert.Null(error);
            return;
        }
        Assert.Contains("The snippet was not run", Assert.IsAssignableFrom<IOException>(error).Message, StringComparison.Ordinal);
        Assert.Null(act.Input);
    });

    [Fact]
    public Task An_edit_with_the_default_ten_minutes_logs_its_estimate_and_runs() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true) { ComputeLeft = TimeSpan.FromMinutes(10) };

        Assert.Null(act.RunThrough());

        Assert.Single(act.TimeChecks, line => line.Contains(" before-snippet needSeconds=", StringComparison.Ordinal));
        var took = Assert.Single(act.TimeChecks, line => line.Contains(" took checkToSnippetSeconds=", StringComparison.Ordinal));
        Assert.Contains(" snippetSeconds=", took, StringComparison.Ordinal);
        Assert.Contains(" verificationSeconds=", took, StringComparison.Ordinal);
        Assert.EndsWith(" outcome=completed", took, StringComparison.Ordinal);
    });

    [Fact]
    public Task The_time_of_a_failed_write_is_logged_as_failed() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true) { ComputeLeft = TimeSpan.FromMinutes(10) };
        act.Snippet = () => throw new InvalidOperationException("The snippet failed.");

        Assert.NotNull(act.RunThrough());

        var took = Assert.Single(act.TimeChecks, line => line.Contains(" took checkToSnippetSeconds=", StringComparison.Ordinal));
        Assert.EndsWith(" outcome=failed", took, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_discarded_copy_that_cannot_be_removed_is_not_called_a_backup() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true);
        act.Assembly!.FreshlyOpened = true;
        FileStream? held = null;
        act.Phase = phase =>
        {
            if (phase == "saveAs.end" && held is null)
                held = new FileStream(Directory.GetFiles(act.BackupDirectory, "*.sldasm", SearchOption.AllDirectories).Single(),
                    FileMode.Open, FileAccess.Read, FileShare.Read);
        };
        try
        {
            Assert.Null(act.RunThrough());

            var finding = Assert.Single(act.Findings, finding => finding.Kind == "discardedCopyUnverified");
            Assert.DoesNotContain(act.Findings, other => other.Kind is "backupRetained" or "checkpointRetained" &&
                other.Path.StartsWith(finding.Path, StringComparison.OrdinalIgnoreCase));
        }
        finally { held?.Dispose(); }
    });

    // With discardUnsaved the user confirmed this plan, and the same request sent again would ask them again.
    [Fact]
    public Task A_capture_of_a_confirmed_plan_is_not_repeated() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true,
            parameters: new JsonObject { ["discardUnsaved"] = true });
        var copies = 0;
        act.Assembly!.Saving = () =>
        {
            copies++;
            act.Assembly.Stamp++;
        };

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Equal(1, copies);
        Assert.Contains("update stamp changed during checkpoint capture", error.Message, StringComparison.Ordinal);
    });

    // Another open document's saved file is not part of the approval, and is unobserved while the preflight is repeated.
    [Fact]
    public Task Another_open_documents_file_written_during_the_repeat_is_refused() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1, realPreflight: true);
        var path = Path.Combine(Path.GetDirectoryName(act.Source)!, "bystander.sldprt");
        File.WriteAllText(path, "saved bystander");
        act.Bystanders[0].Path = path;
        var copies = 0;
        act.Assembly!.Saving = () =>
        {
            if (copies++ == 0)
                act.Assembly.Stamp++;
        };
        act.Phase = phase =>
        {
            if (phase == "repeat")
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        };

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains("changed while the capture was repeated", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acting", act.Events);
    });

    // A loaded part missing from the document list is in no session read, so the repeat compares its state itself.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task An_unlisted_part_is_compared_across_the_repeat(bool changed) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", component: true, unlisted: true);
        var copies = 0;
        act.Assembly!.Saving = () =>
        {
            if (copies++ == 0)
                act.Assembly.Stamp++;
        };
        act.Phase = phase =>
        {
            if (changed && phase == "repeat")
                act.Component!.Part.Drift("stamp");
        };

        var error = act.RunThrough();

        Assert.True(copies == 2, $"{copies} captures: {error}");
        if (changed)
        {
            Assert.Contains("changed while the capture was repeated", Assert.IsAssignableFrom<IOException>(error).Message,
                StringComparison.Ordinal);
            Assert.DoesNotContain("acting", act.Events);
        }
        else
            Assert.Null(error);
    });

    // The save flag passes only as off before our save-copy and on after it, together with the stamp moved by one.
    [Theory]
    [InlineData("on-before-the-copy")]
    [InlineData("on-after-the-copy")]
    [InlineData("on-without-the-stamp")]
    [InlineData("stamp-moved-by-two")]
    [InlineData("on-to-off")]
    [InlineData("another-document")]
    [InlineData("off-again-before-the-second-capture")]
    public Task Any_other_change_of_a_save_flag_is_refused(string change) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1, realPreflight: change != "on-to-off");
        var copies = 0;
        act.Assembly!.FreshlyOpened = change is "on-before-the-copy" or "another-document" or "off-again-before-the-second-capture";
        if (change == "on-to-off")
            act.Assembly.Dirty = true;
        act.Assembly.Saving = () =>
        {
            if (copies++ != 0)
                return;
            if (change == "on-after-the-copy")
                act.Assembly.Stamp++;
            else if (change == "on-without-the-stamp")
                act.Assembly.Dirty = true;
            else if (change == "stamp-moved-by-two")
                (act.Assembly.Stamp, act.Assembly.Dirty) = (act.Assembly.Stamp + 2, true);
            else if (change == "on-to-off")
                (act.Assembly.Stamp, act.Assembly.Dirty) = (act.Assembly.Stamp + 1, false);
            else if (change == "another-document")
                act.Bystanders[0].Drift("dirty");
        };
        act.Phase = phase =>
        {
            if (change == "on-before-the-copy" && phase == "saveAs.begin" ||
                change == "on-after-the-copy" && phase == "reopen.begin")
                act.Assembly.Dirty = true;
            else if (change == "off-again-before-the-second-capture" && phase == "repeat")
                act.Assembly.Dirty = false;
        };

        Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.DoesNotContain("acting", act.Events);
    });

    [Fact]
    public Task A_capture_is_repeated_with_a_declared_closed_input() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        var copies = 0;
        act.Assembly!.Saving = () =>
        {
            if (copies++ == 0)
                act.Assembly.Stamp++;
        };
        // As SolidWorks' own open would, this fails against an observation still armed on the input.
        act.Opening = () => new FileStream(act.Input!.Path, FileMode.Open, FileAccess.Read, FileShare.None).Dispose();

        Assert.Null(act.RunThrough());

        Assert.Equal(2, copies);
        Assert.NotNull(act.Input);
    });

    // The assembly does not take the input, so the worker closes it again. Its file stays observed: a write that put the
    // modification time back would otherwise pass the comparison at the end.
    [Fact]
    public Task An_input_written_after_the_worker_closed_it_is_refused() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        var input = Path.Combine(Path.GetDirectoryName(act.Source)!, "input.sldprt");
        act.Opening = () => new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.None).Dispose();
        var written = false;
        act.Closing = () =>
        {
            var time = File.GetLastWriteTimeUtc(input);
            File.WriteAllText(input, File.ReadAllText(input));
            File.SetLastWriteTimeUtc(input, time);
            written = true;
        };

        Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.True(written);
        Assert.Contains(act.Findings, finding => finding.Kind == "protectedFileChanged" || finding.Kind == "coverageLost");
    });

    [Theory]
    [InlineData("other-bytes")]
    [InlineData("time-only")]
    public Task An_input_written_during_the_repeat_is_refused(string change) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        var input = Path.Combine(Path.GetDirectoryName(act.Source)!, "input.sldprt");
        var copies = 0;
        act.Assembly!.Saving = () =>
        {
            if (copies++ == 0)
                act.Assembly.Stamp++;
        };
        act.Phase = phase =>
        {
            if (phase != "repeat")
                return;
            if (change == "other-bytes")
                File.WriteAllText(input, "someone else's");
            else
                File.SetLastWriteTimeUtc(input, DateTime.UtcNow.AddMinutes(1));
        };

        Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains(act.Findings, finding => finding.Kind == "protectedFileChanged");
        Assert.DoesNotContain("acting", act.Events);
    });

    [Fact]
    public Task A_moved_stamp_with_another_change_is_not_repeated() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true);
        var copies = 0;
        act.Assembly!.Saving = () =>
        {
            copies++;
            act.Assembly.Stamp++;
            act.Assembly.Properties = ["Tampered"];
        };

        Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Equal(1, copies);
        Assert.DoesNotContain("acting", act.Events);
    });

    // The shadow only observes: with it on, the act passes and takes its steps in the same order. These stand-ins raise no events,
    // so here it also cannot work, which the write must not notice either.
    [Theory]
    [InlineData("live-edit")]
    [InlineData("empty-assembly")]
    public Task The_clean_documents_shadow_changes_nothing_about_an_act(string route) => OnSta(() =>
    {
        using var plain = new ActHarness(route, bystanders: 1);
        Assert.Null(plain.RunThrough());
        Assert.Empty(plain.ShadowLines);

        using var shadowed = new ActHarness(route, bystanders: 1) { CleanDocuments = "shadow" };
        Assert.Null(shadowed.RunThrough());

        Assert.Equal(plain.Events, shadowed.Events);
        Assert.Contains(" route=", Assert.Single(shadowed.ShadowLines), StringComparison.Ordinal);
        Assert.Null(CleanDocuments.Current);
    });

    // On, the act passes over documents that raise events, leaves reads out, and its receipt says of which documents. The
    // stand-ins of the other acts raise none, so there nothing is left out.
    [Fact]
    public Task The_receipt_names_what_the_clean_documents_rule_left_unread() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1, events: true) { CleanDocuments = "on" };

        Assert.Null(act.RunThrough());

        var line = Assert.Single(act.ShadowLines);
        Assert.EndsWith(" mode=on", line, StringComparison.Ordinal);
        var named = Assert.Single(act.Result!["unchangedByNotices"]!.AsArray())!.GetValue<string>();
        Assert.Equal(named, Assert.Single(act.Findings, finding => finding.Kind == "documentsJudgedUnchanged").Detail);
        Assert.DoesNotContain(named, line, StringComparison.Ordinal);
        Assert.Null(CleanDocuments.Current);
    });

    // The snippet changes a bystander that was left unread before it ran: the write is refused, and only the other is named.
    [Fact]
    public Task A_bystander_the_snippet_changed_after_a_read_left_out_is_not_named_as_unchanged() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 2, events: true) { CleanDocuments = "on" };
        act.Snippet = () =>
        {
            act.Bystanders[0].Properties = ["Tampered"];
            act.Bystanders[0].Raise("AddCustomPropertyNotify", "Tampered", "", "value", 30);
        };

        Assert.NotNull(act.RunThrough());

        var named = Assert.Single(act.Findings, finding => finding.Kind == "documentsJudgedUnchanged").Detail;
        Assert.DoesNotContain("Bystander0", named, StringComparison.Ordinal);
        Assert.Contains("Bystander1", named, StringComparison.Ordinal);
    });

    // What the act tells the shadow, through a whole act over documents that raise events. A document wrongly declared as
    // expected to change would file a real disagreement as that. The live edit leaves the part derived from its target as it is,
    // and the assembly edit opens its declared input itself.
    [Theory]
    [InlineData("live-edit-referenced", "would_skip=2 fell_back=4(expected-to-change=4)")]
    [InlineData("empty-assembly", "would_skip=2 fell_back=2(expected-to-change=2)")]
    public Task The_shadow_is_told_what_an_act_expects_to_change_and_what_it_opens(string route, string answer) => OnSta(() =>
    {
        using var act = new ActHarness(route, bystanders: 1, withInput: route == "empty-assembly", events: true)
        { CleanDocuments = "shadow" };

        Assert.Null(act.RunThrough());

        var line = Assert.Single(act.ShadowLines);
        Assert.Contains(answer, line, StringComparison.Ordinal);
        Assert.Contains("disagreements=0 ", line, StringComparison.Ordinal);
    });

    // A created part takes the active window, so the bystander is read in full from then on; the part itself is the write's own,
    // neither an unexplained new document nor one the rule may skip.
    [Fact]
    public Task The_shadow_is_told_of_the_part_an_act_creates() => OnSta(() =>
    {
        using var act = new ActHarness("create-part", bystanders: 1, events: true) { CleanDocuments = "shadow" };
        act.Creating = () =>
        {
            var created = new Part { Title = "Part1" };
            act.Target = created.Model;
            return created.Model;
        };

        act.RunThrough();

        var line = Assert.Single(act.ShadowLines);
        Assert.Contains("expected-to-change=", line, StringComparison.Ordinal);
        Assert.Contains("active-document=", line, StringComparison.Ordinal);
        Assert.DoesNotContain("open-set", line, StringComparison.Ordinal);
        Assert.Contains("disagreements=0 ", line, StringComparison.Ordinal);
    });

    private static readonly string[] AllSettings = ["off", "shadow", "on"];
    private static readonly string[] OffAndOn = ["off", "on"];

    // The protected parts' own setting, through a whole assembly edit over a part that raises events. On, the second read of its
    // content is left out and the result says so; in shadow it is made and the line says it would not have been.
    [Fact]
    public Task An_untouched_protected_part_has_its_content_read_once_less_when_on() => OnSta(() =>
    {
        var reads = new Dictionary<string, int>();
        foreach (var setting in AllSettings)
        {
            using var act = new ActHarness("empty-assembly", component: true, events: true) { CleanProtectedParts = setting };

            Assert.Null(act.RunThrough());

            reads[setting] = act.Component!.Part.ContentReads;
            Assert.Equal(setting == "on", act.Result!.ContainsKey("protectedPartsUnchangedByNotices"));
            if (setting == "off")
                Assert.Empty(act.ShadowLines);
            else
                Assert.Contains("protected-parts documents=1 clean=1 later_reads=1 would_skip=1 fell_back=0 disagreements=0 ",
                    Assert.Single(act.ShadowLines), StringComparison.Ordinal);
        }

        Assert.Equal(reads["off"], reads["shadow"]);
        Assert.Equal(reads["off"] - 1, reads["on"]);
    });

    // A change the snippet makes to a protected part is refused in the same words with the rule off and on. A change of units
    // raises only UnitsChangeNotify, and the settings are read whatever the rule says, so it is refused without that notice too.
    [Theory]
    [InlineData("units", false)]
    [InlineData("units", true)]
    [InlineData("property", true)]
    [InlineData("sketch-relation", true)]
    [InlineData("stamp", false)]
    public Task A_protected_part_the_snippet_changed_is_refused_with_the_rule_on_as_with_it_off(string change, bool notice) => OnSta(() =>
    {
        var said = new List<string>();
        foreach (var setting in OffAndOn)
        {
            using var act = new ActHarness("empty-assembly", component: true, events: true) { CleanProtectedParts = setting };
            act.Snippet = () =>
            {
                var part = act.Component!.Part;
                switch (change)
                {
                    case "units":
                        part.Units = 3;
                        if (notice)
                            part.Raise("UnitsChangeNotify");
                        break;
                    case "property":
                        part.Properties = ["Tampered"];
                        part.Raise("AddCustomPropertyNotify", "Tampered", "", "value", 30);
                        break;
                    case "sketch-relation":
                        // Flag and stamp stay: only the sketch solve tells.
                        part.Properties = ["Tampered"];
                        part.Raise("SketchSolveNotify", "Sketch1");
                        break;
                    default:
                        part.Properties = ["Tampered"];
                        part.Drift("stamp");
                        break;
                }
            };

            said.Add(Assert.IsAssignableFrom<Exception>(act.RunThrough()).Message);
        }

        Assert.Equal(said[0], said[1]);
        Assert.Contains("component.sldprt", said[0], StringComparison.Ordinal);
    });

    // SPEC/11 §6.5 gives a weaker copy to live edits and saves, not to an export, so no mode gets an export past this.
    [Theory]
    [InlineData("export-run", true)]
    [InlineData("live-edit", false)]
    public Task Unverifiable_geometry_is_overridable_only_where_a_weaker_copy_exists(string route, bool noRelaxedPath) => OnSta(() =>
    {
        using var act = new ActHarness(route);
        act.Part.Tree = BlockSketch();

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Equal(SafetyRules.BackupCheckpointUnverifiableGeometry, SafetyRules.RuleOf(error));
        Assert.Equal(noRelaxedPath, SafetyRules.HasNoRelaxedPath(error));
        Assert.Equal(noRelaxedPath, error.Message.Contains("Ask the user before saving", StringComparison.Ordinal));
        Assert.DoesNotContain("acting", act.Events);
    });

    // A sketch holding a block, which the checkpoint's comparison cannot verify.
    private static Feature BlockSketch()
    {
        var relations = StandIn.Create<SketchRelationManager>(("GetRelations", _ => null), ("GetRelationsCount", _ => 0));
        var sketch = StandIn.Create<Sketch>(("get_RelationManager", _ => relations),
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(
                ("get_ArrayData", _ => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }))),
            ("GetSketchPoints2", _ => null), ("GetSketchSegments", _ => null),
            ("GetSketchBlockInstances", _ => new object[] { new() }), ("GetSketchTextSegments", _ => null));
        return StandIn.Create<Feature>(("get_Name", _ => "Sketch1"), ("GetTypeName2", _ => "ProfileFeature"),
            ("IsSuppressed2", _ => new bool[1]), ("IsSuppressed", _ => false), ("GetSpecificFeature2", _ => sketch),
            ("GetFirstSubFeature", _ => null), ("GetNextFeature", _ => null), ("GetNextSubFeature", _ => null),
            ("GetFirstDisplayDimension", _ => null));
    }

    [Theory]
    [InlineData("none", null)]
    [InlineData("dirtied", "save state")]
    [InlineData("nudged", "moved")]
    public void A_drift_the_edit_tolerance_would_hide_is_still_refused(string change, string? expected)
    {
        static AgentAssemblySnapshot With(double x, bool dirty)
        {
            double[] frame = [1, 0, 0, 0, 1, 0, 0, 0, 1, x, 0, 0, 1, 0, 0, 0];
            return new("Default", [new("id", "part-1", @"C:\a.sldprt", "Default", 3, false, false, frame, dirty)], [], []);
        }

        var current = With(change == "nudged" ? 1e-6 : 0, change == "dirtied").Components[0];

        var drift = AgentAssemblyCheckpoint.SourceDrift(With(0, false),
            [new(current.Name, current.Transform, current.DocumentDirty)]);

        if (expected is null)
            Assert.Null(drift);
        else
            Assert.Contains(expected, drift, StringComparison.Ordinal);
    }

    [Fact]
    public Task An_assembly_edit_compares_its_bystanders_without_looking_each_one_up() => OnSta(() =>
    {
        int ListingsAfterTheSnippet(int bystanders)
        {
            using var act = new ActHarness("empty-assembly", bystanders);
            var atSnippet = 0;
            act.Snippet = () => atSnippet = act.Listings;

            Assert.Null(act.RunThrough());
            return act.Listings - atSnippet;
        }

        Assert.Equal(ListingsAfterTheSnippet(1), ListingsAfterTheSnippet(3));
    });

    // The snippet's edit of its own target makes the repeated preflight refuse too; the comparison's refusal is the one reported.
    // The bridge answers stale-state, and tells the agent to run the same snippet again, only for a StaleMeasurementException.
    [Theory]
    [InlineData(null)]
    [InlineData("state:measured")]
    public Task An_export_that_changed_its_target_is_refused_for_that_and_not_as_a_stale_scope(string? expectedState) => OnSta(() =>
    {
        using var act = new ActHarness("export-run");
        act.Snippet = () => act.Part.Drift("stamp");
        var rechecks = 0;
        act.Rechecking = () =>
        {
            if (++rechecks == 2)
                AgentWriteAct.RequireApprovedTarget(act.App, busy: null, act.Approved, Request(expectedState));
        };

        var error = act.RunThrough()!;

        RequireSessionRefusal(error, "Bracket");
        Assert.False(File.Exists(act.Destination));
    });

    [Theory]
    [InlineData(null)]
    [InlineData("state:measured")]
    public Task A_batch_whose_snippet_changed_a_document_is_refused_for_that_and_not_as_a_stale_scope(string? expectedState) => OnSta(() =>
    {
        using var act = new ActHarness("export-batch-run", bystanders: 1);
        var bystander = act.Bystanders[0];
        var approved = (JsonObject)JsonSerializer.SerializeToNode(AgentDocuments.Inventory(act.App).Single(), AgentWritePreflight.Wire)!;
        act.Snippet = () => bystander.Drift("stamp");
        var rechecks = 0;
        act.Rechecking = () =>
        {
            if (++rechecks == 2)
                AgentWriteAct.RequireApprovedTarget(act.App, busy: null, approved, Request(expectedState));
        };

        var error = act.RunThrough()!;

        RequireSessionRefusal(error, "Bystander0");
        Assert.All(act.Batch, item => Assert.False(File.Exists(item.Destination)));
    });

    [Theory]
    [InlineData("export-run")]
    [InlineData("export-batch-run")]
    public Task A_repeated_preflights_refusal_stands_when_the_comparison_finds_nothing(string route) => OnSta(() =>
    {
        using var act = new ActHarness(route);
        var refusal = new IOException("The output folder is gone.");
        var rechecks = 0;
        act.Rechecking = () =>
        {
            if (++rechecks == 2)
                throw refusal;
        };

        Assert.Same(refusal, act.RunThrough());
    });

    private static void RequireSessionRefusal(Exception error, string title)
    {
        Assert.Equal($"The open SolidWorks model '{title}' changed during export.", error.Message);
        Assert.IsNotType<StaleMeasurementException>(error);
        var refusal = JobRunner.ClassifyControlledWriteFailure(error, cancelled: false, lost: false, ChangeBoundary.Acting,
            AgentWriteActRequest.Tool, false);
        Assert.Equal((ErrorCode.QueryFailed, default(string)), (refusal.Code, refusal.RuleId));
    }

    // The real preflight runs here, at planning and again in the act.
    [Fact]
    public Task The_act_takes_the_assembly_read_from_the_real_repeated_preflight() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", realPreflight: true);
        var atSnippet = 0;
        act.Snippet = () => atSnippet = act.Assembly!.SnapshotReads;

        Assert.Null(act.RunThrough());

        // The preflight's read and the checkpoint's comparison of the source with it.
        Assert.Equal(2, atSnippet);
    });

    [Fact]
    public Task The_real_repeated_preflight_is_told_of_the_checkpoint_and_does_not_probe_the_content_again() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", realPreflight: true);
        var atPreflight = 0;
        act.AtPreflight = () => atPreflight = act.Part.ContentReads;

        act.Run(stopAtRecheck: false);

        Assert.Equal(["acting"], act.Events);
        // Only the session comparison before Acting; a probe would walk the features twice more.
        Assert.Equal(atPreflight + 1, act.Part.ContentReads);
    });

    [Fact]
    public Task An_assembly_edit_with_a_component_runs_through() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", component: true);

        Assert.Null(act.RunThrough());
    });

    // Both pass Compare under the edit's tolerance; only the strict check before SW-Agent's own save-copy sees them.
    [Theory]
    [InlineData("moved", "moved")]
    [InlineData("dirtied", "save state")]
    public Task A_component_changed_after_the_repeated_preflight_is_refused_whatever_the_edits_tolerance(string change, string says) =>
        OnSta(() =>
        {
            using var act = new ActHarness("empty-assembly", component: true,
                parameters: new JsonObject { ["transformTolerance"] = 0.001 });
            act.AfterRecheckRead = () =>
            {
                if (change == "moved")
                    act.Component!.X += 1e-6;
                else
                    act.Component!.Part.Drift("dirty");
            };

            var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

            // "changed after" before Acting is what the bridge reports as scope-drift.
            Assert.StartsWith("The live assembly state changed after approval: ", error.Message, StringComparison.Ordinal);
            Assert.Contains(says, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("acting", act.Events);
        });

    [Fact]
    public Task A_move_within_the_tolerance_during_the_save_copy_still_passes() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", component: true,
            parameters: new JsonObject { ["transformTolerance"] = 0.001 });
        act.Assembly!.Saving = () => act.Component!.X += 1e-6;

        Assert.Null(act.RunThrough());
    });

    [Fact]
    public Task An_assembly_edit_with_an_opened_input_reads_that_input_and_no_bystander_at_its_start() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", bystanders: 1, withInput: true);
        var atSnippet = (Input: 0, Bystander: 0);
        act.Snippet = () => atSnippet = (act.Input!.ContentReads, act.Bystanders[0].ContentReads);

        Assert.Null(act.RunThrough());

        // The input: its starting state, and the protected read (features walked once). The bystander: the baseline and the check
        // after the checkpoint, as without an input.
        Assert.Equal((2, 2), atSnippet);
        Assert.DoesNotContain(act.Input!, act.Open);
    });

    // The checkpoint's geometry is what the saved file is compared with: a solid changed since, in a way no content read sees, is
    // still refused. Reading the geometry again after the checkpoint would pass it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_first_save_compares_the_saved_part_with_the_checkpoints_geometry(bool changedSince) => OnSta(() =>
    {
        using var act = new ActHarness("first-save-run");
        act.Part.Faces = 6;
        if (changedSince)
            act.Rechecking = () => act.Part.Faces = 7;
        act.Snippet = () => act.Runtime!.FirstSaveOpenPart(act.Part.Title, SwPath.From(act.NativeDestination!, CallerContext.Windows));

        var error = act.RunThrough();

        if (changedSince)
            Assert.Contains("could not be verified", error!.Message, StringComparison.Ordinal);
        else
            Assert.Null(error);
    });

    // SolidWorks' read-only open of a declared input breaks an observation of its file, as the stand-in's exclusive open does.
    [Fact]
    public Task An_assembly_edit_is_not_refused_for_the_workers_own_open_of_an_input() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        act.Opening = () => new FileStream(act.Input!.Path, FileMode.Open, FileAccess.Read, FileShare.None).Dispose();

        Assert.Null(act.RunThrough());
    });

    [Theory]
    [InlineData("opening")]
    [InlineData("snippet")]
    public Task An_assembly_edit_is_still_refused_when_someone_writes_an_input(string moment) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        void Write() => File.WriteAllText(act.Input!.Path, "someone else's");
        if (moment == "opening")
            act.Opening = Write;
        else
            act.Snippet = Write;

        Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains(act.Findings, finding => finding.Kind == "protectedFileChanged");
        Assert.Null(act.Result);
    });

    [Fact]
    public Task An_assembly_creation_refuses_an_input_rewritten_with_the_same_bytes_while_it_opens() => OnSta(() =>
    {
        using var act = new ActHarness("create-assembly-input");
        act.Opening = () => File.SetLastWriteTimeUtc(act.Input!.Path, DateTime.UtcNow.AddMinutes(1));

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains("was written during assembly creation", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("newDocument", act.Events);
    });

    private static void Tamper(Part part, string change)
    {
        if (change == "property")
            part.Properties = ["Tampered"];
        else
            part.Drift(change);
    }
}
