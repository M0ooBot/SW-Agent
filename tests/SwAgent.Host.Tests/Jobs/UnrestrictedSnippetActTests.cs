using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Jobs;
using Xunit;
using static SwAgent.Host.Jobs.UnrestrictedSnippetAct;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/11 §7.3 and §7.4 without SolidWorks: how the unrestricted snippet's receipt classifies what changed (from the inventories
/// and the notifications, or the notifications alone), the output-folder comparison, the retention of copy folders, the
/// overwrite check of the save-as veto, the space check of the copies and the scope of the Kit write grants.
/// </summary>
public sealed class UnrestrictedSnippetActTests
{
    private static readonly InstanceRef Instance = new(4242, new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
    private static readonly DateTimeOffset At = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly AgentDocumentState Target = Doc("target", dirty: false);
    private static readonly AgentDocumentState Bystander = Doc("bystander", dirty: true);
    private static readonly AgentDocumentState Other = Doc("other", dirty: false);

    private static AgentDocumentState Doc(string name, bool dirty, bool visible = true, int stamp = 1) =>
        new("document:" + name.PadRight(32, 'x'), $@"C:\Work\{name}.SLDPRT", name + ".SLDPRT", "Default", dirty, stamp, 1, visible);

    private static Session SessionOf(params AgentDocumentState[] documents) =>
        new([.. documents.Select(document => new SessionDocument(document, null))], null, 0, [true, true, true], @"C:\Work");

    private static UnrestrictedSnippetActRequest Act()
    {
        var request = new UnrestrictedSnippetRequest(Instance, "worker-1", "ctx.SetResult(1);", "Fix a dimension.", [Target.Path], null, [], 10, "session-1");
        var plan = new UnrestrictedSnippetPlan(request, "34.1.1", [Target], [], [Target, Bystander, Other]);
        return new("c_01M94WR4QPB5WRQMK53ZA9QY14", "session-1", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
    }

    private static readonly UnrestrictedCopies Copies = new("c_01M94WR4QPB5WRQMK53ZA9QY14",
        [new(Bystander.DocumentRef, Bystander.Title, Bystander.Path, @"C:\b\live\bystander.SLDPRT", Type: 1)],
        [new(Bystander.Path, @"C:\b\disk\bystander.SLDPRT", 10, new string('d', 64), false)], false, []);

    private static UnrestrictedEvents.Notice Notice(AgentDocumentState state, string kind, string? file = null) =>
        new(state.DocumentRef, state.Title, kind, file, At);

    private static JsonObject Receipt(Session before, Session? after, UnrestrictedEvents.Notice[] notices, OutputListing.Changes? output = null,
        List<JobFinding>? findings = null, UnrestrictedCopies? copies = null) =>
        UnrestrictedSnippetAct.Receipt(Act(), @"C:\b", before, after, copies ?? Copies, notices, false,
            new HashSet<string>([Bystander.DocumentRef], StringComparer.Ordinal), new HashSet<string>([Target.DocumentRef], StringComparer.Ordinal),
            null, null, false, (false, false), [], output ?? OutputListing.Changes.None, finding => findings?.Add(finding));

    private static string[] Titles(JsonObject receipt, string list) =>
        [.. receipt["documents"]![list]!.AsArray().Select(row => row!["title"]!.GetValue<string>())];

    private static string[] Rules(JsonObject receipt, string list) =>
        [.. receipt[list]!.AsArray().Select(row => row!["ruleId"]!.GetValue<string>())];

    [Fact]
    public void A_closed_dirty_bystander_is_a_breach_named_with_its_live_copy_and_its_vetoed_save_is_listed()
    {
        var receipt = Receipt(SessionOf(Target, Bystander), SessionOf(Target with { Dirty = true, Stamp = 2 }),
            [Notice(Bystander, UnrestrictedEvents.SaveVetoed, Bystander.Path), Notice(Bystander, UnrestrictedEvents.Closed)]);

        Assert.Equal("verified", receipt["stage"]!.GetValue<string>());
        Assert.Equal(["bystander.SLDPRT"], Titles(receipt, "closed"));
        Assert.Equal(["target.SLDPRT"], Titles(receipt, "dirtied"));
        var breach = Assert.Single(receipt["floorBreached"]!.AsArray())!;
        Assert.Equal(SafetyRules.FloorAskDiscardUnsaved, breach["ruleId"]!.GetValue<string>());
        Assert.Equal(@"C:\b\live\bystander.SLDPRT", breach["earlierState"]!["liveCopy"]!.GetValue<string>());
        var vetoed = Assert.Single(receipt["vetoedSaves"]!.AsArray())!;
        Assert.Equal((SafetyRules.FloorSaveWritesBystanders, "save"), (vetoed["ruleId"]!.GetValue<string>(), vetoed["call"]!.GetValue<string>()));
        Assert.Null(vetoed["stillUnsaved"]); // closed: no document to read
    }

    [Theory]
    [InlineData(true, true, "The live copy named here holds the unsaved changes, and the disk copy")]
    [InlineData(true, false, "There is no copy of the saved file")]
    [InlineData(false, true, "There is no live copy")]
    [InlineData(false, false, "There is no copy of it")]
    public void A_closed_dirty_document_is_told_only_of_the_copies_that_exist(bool live, bool saved, string sentence)
    {
        var copies = new UnrestrictedCopies("c_01M94WR4QPB5WRQMK53ZA9QY14",
            [new(Bystander.DocumentRef, Bystander.Title, Bystander.Path, live ? @"C:\b\live\bystander.SLDPRT" : null, Type: 1)],
            saved ? Copies.Disk : [], false, []);

        var receipt = Receipt(SessionOf(Bystander), SessionOf(), [], copies: copies);

        var message = Assert.Single(receipt["floorBreached"]!.AsArray())!["message"]!.GetValue<string>();
        Assert.Contains(sentence, message, StringComparison.Ordinal);
        Assert.Equal(live, message.Contains("The live copy named here", StringComparison.Ordinal));
    }

    [Fact]
    public void A_save_past_the_veto_is_a_breach_and_a_copy_or_export_is_not_a_save()
    {
        var receipt = Receipt(SessionOf(Target, Bystander, Other), SessionOf(Target, Bystander with { Dirty = false, Stamp = 2 }, Other),
            [Notice(Bystander, UnrestrictedEvents.Saved, Bystander.Path), Notice(Other, UnrestrictedEvents.WroteCopy, @"C:\Out\other.STEP"),
                Notice(Target, UnrestrictedEvents.OverwriteVetoed, @"C:\Work\existing.SLDPRT")]);

        Assert.Equal(["bystander.SLDPRT"], Titles(receipt, "saved"));
        Assert.Empty(receipt["documents"]!["savedOrDiscarded"]!.AsArray());
        var copy = Assert.Single(receipt["documents"]!["wroteCopies"]!.AsArray())!;
        Assert.Equal(("other.SLDPRT", @"C:\Out\other.STEP"), (copy["title"]!.GetValue<string>(), copy["fileName"]!.GetValue<string>()));
        Assert.Equal([SafetyRules.FloorSaveWritesBystanders], Rules(receipt, "floorBreached"));
        var overwrite = Assert.Single(receipt["vetoedSaves"]!.AsArray())!;
        Assert.Equal((SafetyRules.FloorOverwriteUndeclared, "save-as"), (overwrite["ruleId"]!.GetValue<string>(), overwrite["call"]!.GetValue<string>()));
    }

    // After a refused save SolidWorks writes later saves to the document's own file and reports them as copies
    // (docs/spikes/write-real-gap.md on write-speed-bench), so the path, not the kind, says what was saved.
    [Theory]
    [InlineData(@"C:\Work\bystander.SLDPRT")]
    [InlineData(@"c:\work\BYSTANDER.sldprt")]
    [InlineData(@"C:/Work/./bystander.SLDPRT")]
    public void A_copy_written_to_the_documents_own_path_is_a_save_of_it(string written)
    {
        var findings = new List<JobFinding>();
        var receipt = Receipt(SessionOf(Target, Bystander), SessionOf(Target, Bystander with { Stamp = 2 }),
            [Notice(Bystander, UnrestrictedEvents.WroteCopy, written)], findings: findings);

        var saved = Assert.Single(receipt["documents"]!["saved"]!.AsArray())!;
        Assert.Equal("bystander.SLDPRT", saved["title"]!.GetValue<string>());
        Assert.Equal((@"C:\b\live\bystander.SLDPRT", @"C:\b\disk\bystander.SLDPRT"),
            (saved["earlierState"]!["liveCopy"]!.GetValue<string>(), saved["earlierState"]!["diskCopy"]!.GetValue<string>()));
        Assert.Empty(receipt["documents"]!["wroteCopies"]!.AsArray());
        // Bystander's save was to be refused, so this one got past the veto, as a plain save would have.
        Assert.Equal([SafetyRules.FloorSaveWritesBystanders], Rules(receipt, "floorBreached"));
        var warning = Assert.Single(receipt["warnings"]!.AsArray())!.GetValue<string>();
        Assert.Equal(@"C:\Work\bystander.SLDPRT: the file was written, but SolidWorks still marks the document as unsaved. This can happen after a refused save, but changes made after this save are not in the file. Check, or save again, before closing without saving. The mark goes away when SolidWorks is restarted, which is for the user to decide, after saving other open work; anything changed after this save is lost.", warning);
        Assert.Contains(findings, finding => finding.Kind == "savedStillShownUnsaved");
    }

    // What a Kit save that passed with the document still shown unsaved leaves in the receipt.
    [Fact]
    public void A_declared_target_saved_but_still_shown_unsaved_is_listed_as_saved_with_one_warning()
    {
        var dirty = Target with { Dirty = true };
        var receipt = Receipt(SessionOf(dirty), SessionOf(dirty with { Stamp = dirty.Stamp + 1 }),
            [Notice(dirty, UnrestrictedEvents.WroteCopy, dirty.Path)]);

        Assert.Single(receipt["documents"]!["saved"]!.AsArray());
        Assert.Empty(receipt["documents"]!["wroteCopies"]!.AsArray());
        Assert.Empty(receipt["documents"]!["dirtied"]!.AsArray());
        Assert.Empty(receipt["floorBreached"]!.AsArray());
        Assert.Contains("for the user to decide", Assert.Single(receipt["warnings"]!.AsArray())!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void The_unsaved_warning_needs_a_document_that_still_shows_unsaved(bool stillDirty, bool afterCheck)
    {
        var receipt = Receipt(SessionOf(Target, Bystander), afterCheck ? SessionOf(Target, Bystander with { Dirty = stillDirty }) : null,
            [Notice(Bystander, UnrestrictedEvents.WroteCopy, Bystander.Path)]);

        Assert.Equal(["bystander.SLDPRT"], Titles(receipt, "saved"));
        Assert.Empty(receipt["documents"]!["wroteCopies"]!.AsArray());
        Assert.Null(receipt["warnings"]);
    }

    [Theory]
    [InlineData(@"C:\Out\bystander.SLDPRT")]
    [InlineData(null)]
    public void A_copy_written_anywhere_else_stays_a_copy(string? written)
    {
        var receipt = Receipt(SessionOf(Bystander), SessionOf(Bystander), [Notice(Bystander, UnrestrictedEvents.WroteCopy, written)]);

        Assert.Empty(receipt["documents"]!["saved"]!.AsArray());
        Assert.Equal(["bystander.SLDPRT"], Titles(receipt, "wroteCopies"));
        Assert.Null(receipt["warnings"]);
    }

    // Which file is its own is not known for an untitled document that still has none, so the notice stays what SolidWorks said.
    [Fact]
    public void A_document_that_has_no_path_is_not_guessed_about()
    {
        var untitled = Bystander with { Path = "" };
        var receipt = Receipt(SessionOf(untitled), SessionOf(untitled), [Notice(untitled, UnrestrictedEvents.WroteCopy, Bystander.Path)]);

        Assert.Empty(receipt["documents"]!["saved"]!.AsArray());
        Assert.Equal(["bystander.SLDPRT"], Titles(receipt, "wroteCopies"));
        Assert.Null(receipt["warnings"]);
    }

    // The first save of an untitled document: the file written is the path it has after the job.
    [Fact]
    public void A_write_to_the_path_an_untitled_document_got_is_its_first_save()
    {
        var untitled = Other with { Path = "", Dirty = true };
        var receipt = Receipt(SessionOf(untitled), SessionOf(Other with { Dirty = true }),
            [Notice(untitled, UnrestrictedEvents.WroteCopy, Other.Path)]);

        var saved = Assert.Single(receipt["documents"]!["saved"]!.AsArray())!;
        Assert.Equal(Other.Path, saved["savedAs"]!.GetValue<string>());
        Assert.Empty(receipt["documents"]!["wroteCopies"]!.AsArray());
        Assert.StartsWith(Other.Path + ": the file was written", Assert.Single(receipt["warnings"]!.AsArray())!.GetValue<string>(), StringComparison.Ordinal);
    }

    // A path that changed with no save-as notice hides no save: the original file was overwritten, and the new one written.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_write_is_a_save_when_the_path_changed_with_no_notice(bool toTheNewPath)
    {
        var moved = Bystander with { Path = @"C:\Work\moved.SLDPRT", Dirty = false };
        var receipt = Receipt(SessionOf(Bystander), SessionOf(moved),
            [Notice(Bystander, UnrestrictedEvents.WroteCopy, toTheNewPath ? moved.Path : Bystander.Path)]);

        var saved = Assert.Single(receipt["documents"]!["saved"]!.AsArray())!;
        Assert.Equal(@"C:\b\disk\bystander.SLDPRT", saved["earlierState"]!["diskCopy"]!.GetValue<string>());
        Assert.Equal(toTheNewPath ? moved.Path : null, saved["savedAs"]?.GetValue<string>());
        Assert.Empty(receipt["documents"]!["wroteCopies"]!.AsArray());
        Assert.Equal([SafetyRules.FloorSaveWritesBystanders], Rules(receipt, "floorBreached"));
    }

    // The path is followed from notice to notice: to the new name after a rename, and past a save-as onto the same name.
    [Theory]
    [InlineData(@"C:\Work\renamed.SLDPRT")]
    [InlineData(@"C:\Work\other.SLDPRT")]
    public void A_write_after_a_save_as_to_the_path_it_gave_is_a_save(string name)
    {
        var receipt = Receipt(SessionOf(Other), SessionOf(Other with { Path = name, Dirty = true }),
            [Notice(Other, UnrestrictedEvents.SavedAs, name), Notice(Other, UnrestrictedEvents.WroteCopy, name)]);

        Assert.Equal(["other.SLDPRT"], Titles(receipt, "saved"));
        Assert.Empty(receipt["documents"]!["wroteCopies"]!.AsArray());
        Assert.Single(receipt["warnings"]!.AsArray());
    }

    // After a rename a write to the original path still overwrote the original file, but not the one the document is now.
    [Fact]
    public void A_write_to_the_original_path_after_a_rename_is_a_save_of_that_file()
    {
        var renamed = Bystander with { Path = @"C:\Work\renamed.SLDPRT" };
        var receipt = Receipt(SessionOf(Bystander), SessionOf(renamed),
            [Notice(Bystander, UnrestrictedEvents.SavedAs, renamed.Path), Notice(Bystander, UnrestrictedEvents.WroteCopy, Bystander.Path)]);

        var saved = Assert.Single(receipt["documents"]!["saved"]!.AsArray())!;
        Assert.Equal((renamed.Path, @"C:\b\disk\bystander.SLDPRT"),
            (saved["savedAs"]!.GetValue<string>(), saved["earlierState"]!["diskCopy"]!.GetValue<string>()));
        Assert.Empty(receipt["documents"]!["wroteCopies"]!.AsArray());
        Assert.Equal([SafetyRules.FloorSaveWritesBystanders], Rules(receipt, "floorBreached"));
        Assert.Null(receipt["warnings"]);
    }

    // Its changes were written, so nothing says they were discarded: one breach, for the save.
    [Theory]
    [InlineData(UnrestrictedEvents.Saved, true)]
    [InlineData(UnrestrictedEvents.Saved, false)]
    [InlineData(UnrestrictedEvents.WroteCopy, true)]
    [InlineData(UnrestrictedEvents.WroteCopy, false)]
    public void A_protected_document_saved_and_then_closed_is_one_breach(string kind, bool afterCheck)
    {
        var receipt = Receipt(SessionOf(Target, Bystander), afterCheck ? SessionOf(Target) : null,
            [Notice(Bystander, kind, Bystander.Path), Notice(Bystander, UnrestrictedEvents.Closed)]);

        Assert.Equal([SafetyRules.FloorSaveWritesBystanders], Rules(receipt, "floorBreached"));
        Assert.Equal(["bystander.SLDPRT"], Titles(receipt, "closed"));
        // A change after the save would be gone with the close, and the one breach says so without claiming there was one.
        Assert.Contains("It was saved and then closed by the snippet. Any change made to it after that save is lost.",
            receipt["floorBreached"]![0]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_protected_document_saved_and_left_open_is_not_told_of_a_close()
    {
        var receipt = Receipt(SessionOf(Bystander), SessionOf(Bystander with { Dirty = false }),
            [Notice(Bystander, UnrestrictedEvents.Saved, Bystander.Path)]);

        Assert.DoesNotContain("closed", receipt["floorBreached"]![0]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    // A declared target has no breach to say it in: it is warned about when a change was noticed after the last save, and
    // whenever SolidWorks reported that save as a copy, since the document then stays marked unsaved and a later change raises
    // no notice (docs/spikes/12-change-notices.md: only the first change that dirties it does).
    [Theory]
    [InlineData(UnrestrictedEvents.Saved, true, true)]
    [InlineData(UnrestrictedEvents.Saved, false, false)]
    [InlineData(UnrestrictedEvents.WroteCopy, false, true)]
    public void A_target_changed_between_its_save_and_its_close_is_warned_about(string kind, bool changedAfter, bool warned)
    {
        var receipt = Receipt(SessionOf(Target), SessionOf(),
            [Notice(Target, UnrestrictedEvents.Modified), Notice(Target, kind, Target.Path),
                .. changedAfter ? [Notice(Target, UnrestrictedEvents.Modified)] : Array.Empty<UnrestrictedEvents.Notice>(),
                Notice(Target, UnrestrictedEvents.Closed)]);

        if (warned)
            Assert.Equal(@"C:\Work\target.SLDPRT: it was saved and then closed by the snippet. Any change made to it after that save is lost.",
                Assert.Single(receipt["warnings"]!.AsArray())!.GetValue<string>());
        else
            Assert.Null(receipt["warnings"]);
    }

    // Closed after the write, the receipt is the one a plain save and a close give, whole: the declared target, and the
    // bystander whose unsaved changes the veto was to keep unsaved, with and without an after-check.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void A_write_to_the_own_path_before_a_close_is_reported_as_a_save_before_a_close(bool bystander, bool afterCheck)
    {
        var closed = bystander ? Bystander : Other;
        JsonObject Closing(string kind) => Receipt(SessionOf(Target, closed), afterCheck ? SessionOf(Target) : null,
            [Notice(closed, kind, closed.Path), Notice(closed, UnrestrictedEvents.Closed)]);

        var plain = Closing(UnrestrictedEvents.Saved);
        var reported = Closing(UnrestrictedEvents.WroteCopy);

        Assert.Equal([closed.Title], Titles(reported, "saved"));
        Assert.Empty(reported["documents"]!["wroteCopies"]!.AsArray());
        // The one difference: without a breach to say it in, the reported copy warns that a later change would be lost.
        Assert.Null(plain["warnings"]);
        Assert.Equal(bystander, reported["warnings"] is null);
        reported.Remove("warnings");
        Assert.Equal(plain.ToJsonString(), reported.ToJsonString());
    }

    // Only the save-as notices say where the document was: closed, it has no path after the job to compare with.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_write_to_the_path_a_save_as_gave_is_a_save_of_a_document_closed_later(bool andBack)
    {
        const string Renamed = @"C:\Work\renamed.SLDPRT";
        var receipt = Receipt(SessionOf(Other), SessionOf(),
            [Notice(Other, UnrestrictedEvents.SavedAs, Renamed), Notice(Other, UnrestrictedEvents.WroteCopy, Renamed),
                .. andBack ? [Notice(Other, UnrestrictedEvents.SavedAs, Other.Path)] : Array.Empty<UnrestrictedEvents.Notice>(),
                Notice(Other, UnrestrictedEvents.Closed)]);

        var saved = Assert.Single(receipt["documents"]!["saved"]!.AsArray())!;
        Assert.Equal(andBack ? Other.Path : Renamed, saved["savedAs"]!.GetValue<string>());
        Assert.Empty(receipt["documents"]!["wroteCopies"]!.AsArray());
    }

    // The write came first, so the path was still the document's.
    [Fact]
    public void A_write_to_the_own_path_before_a_rename_is_a_save()
    {
        var renamed = Other with { Path = @"C:\Work\renamed.SLDPRT" };
        var receipt = Receipt(SessionOf(Other), SessionOf(renamed),
            [Notice(Other, UnrestrictedEvents.WroteCopy, Other.Path), Notice(Other, UnrestrictedEvents.SavedAs, renamed.Path)]);

        var saved = Assert.Single(receipt["documents"]!["saved"]!.AsArray())!;
        Assert.Equal(renamed.Path, saved["savedAs"]!.GetValue<string>());
        Assert.Empty(receipt["documents"]!["wroteCopies"]!.AsArray());
        Assert.Null(receipt["warnings"]);
    }

    // Nothing else says it of a declared target: it was closed with changes that no save wrote.
    [Theory]
    [InlineData(true, false, true)] // unsaved when the job started
    [InlineData(false, true, true)] // changed by the snippet
    [InlineData(false, false, false)]
    public void A_target_closed_without_a_save_says_its_unsaved_changes_are_gone(bool dirty, bool changed, bool warned)
    {
        var target = Target with { Dirty = dirty };
        var receipt = Receipt(SessionOf(target), SessionOf(),
            [.. changed ? [Notice(target, UnrestrictedEvents.Modified)] : Array.Empty<UnrestrictedEvents.Notice>(),
                Notice(target, UnrestrictedEvents.Closed)]);

        if (warned)
            Assert.StartsWith(@"C:\Work\target.SLDPRT: closed, and no save of it was noticed, so what was not saved is gone.",
                Assert.Single(receipt["warnings"]!.AsArray())!.GetValue<string>(), StringComparison.Ordinal);
        else
            Assert.Null(receipt["warnings"]);
    }

    // The live copy is of the document as it was before the snippet, not as it was when closed.
    [Fact]
    public void The_warning_of_a_close_says_when_the_live_copy_was_taken()
    {
        var copies = new UnrestrictedCopies("c_01M94WR4QPB5WRQMK53ZA9QY14",
            [new(Target.DocumentRef, Target.Title, Target.Path, @"C:\b\live\target.SLDPRT", Type: 1)], [], false, []);
        var receipt = Receipt(SessionOf(Target with { Dirty = true }), SessionOf(), [Notice(Target, UnrestrictedEvents.Closed)], copies: copies);

        Assert.EndsWith("The live copy listed for it under closed holds its unsaved changes as they were before the snippet.",
            Assert.Single(receipt["warnings"]!.AsArray())!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_cleared_flag_with_no_save_notice_is_saved_or_discarded()
    {
        var receipt = Receipt(SessionOf(Target, Bystander), SessionOf(Target, Bystander with { Dirty = false, Stamp = 3 }), []);

        Assert.Empty(receipt["documents"]!["saved"]!.AsArray());
        Assert.Equal(["bystander.SLDPRT"], Titles(receipt, "savedOrDiscarded"));
        Assert.Equal([SafetyRules.FloorAskDiscardUnsaved], Rules(receipt, "floorBreached"));
    }

    [Fact]
    public void A_document_opened_hidden_and_left_open_is_listed_with_its_visibility_and_warned_about()
    {
        var hidden = Doc("hidden", dirty: false, visible: false);
        var findings = new List<JobFinding>();
        var receipt = Receipt(SessionOf(Target), SessionOf(Target, hidden), [], findings: findings);

        var opened = Assert.Single(receipt["documents"]!["opened"]!.AsArray())!;
        Assert.False(opened["visible"]!.GetValue<bool>());
        Assert.Contains("opened hidden", Assert.Single(receipt["warnings"]!.AsArray())!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains(findings, finding => finding.Kind == "hiddenDocumentLeftOpen");
    }

    [Fact]
    public void Without_an_after_check_the_notices_still_report_saves_closes_and_breaches()
    {
        var receipt = Receipt(SessionOf(Target, Bystander), null,
            [Notice(Target, UnrestrictedEvents.Saved, Target.Path), Notice(Bystander, UnrestrictedEvents.Closed)]);

        Assert.Equal(("after-check-failed", "notices-only"), (receipt["stage"]!.GetValue<string>(), receipt["verificationLevel"]!.GetValue<string>()));
        Assert.Equal(["target.SLDPRT"], Titles(receipt, "saved"));
        Assert.Equal(["bystander.SLDPRT"], Titles(receipt, "closed"));
        Assert.Empty(receipt["documents"]!["dirtied"]!.AsArray());
        Assert.Equal([SafetyRules.FloorAskDiscardUnsaved], Rules(receipt, "floorBreached"));
        Assert.Contains("dirty and changed documents", receipt["skippedComparisons"]!.AsArray().Select(item => item!.GetValue<string>()));
    }

    [Fact]
    public void A_replaced_output_file_is_a_breach_named_with_its_disk_copy()
    {
        var output = new OutputListing.Changes(@"C:\Out", [new(@"C:\Out\a.step", @"C:\b\disk\a.step")], [], [@"C:\Out\b.step"], false);
        var receipt = Receipt(SessionOf(Target), SessionOf(Target), [], output);

        var breach = Assert.Single(receipt["floorBreached"]!.AsArray())!;
        Assert.Equal((SafetyRules.FloorOverwriteUndeclared, "replaced", @"C:\b\disk\a.step"),
            (breach["ruleId"]!.GetValue<string>(), breach["change"]!.GetValue<string>(), breach["earlierState"]!["diskCopy"]!.GetValue<string>()));
        Assert.Equal(@"C:\Out\b.step", Assert.Single(receipt["outputFolder"]!["added"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public void The_output_listing_finds_replaced_removed_and_added_files()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentOutputListing");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "a.step"), "one");
            File.WriteAllText(Path.Combine(folder.FullName, "b.step"), "two");
            var before = OutputListing.Read(folder.FullName, CancellationToken.None)!;
            var copies = new UnrestrictedCopies("c", [], [new(Path.Combine(folder.FullName, "a.step"), @"C:\b\disk\a.step", 3, new string('a', 64), false, Output: true)],
                false, [], Output: before.Files);
            File.WriteAllText(Path.Combine(folder.FullName, "a.step"), "changed");
            File.Delete(Path.Combine(folder.FullName, "b.step"));
            File.WriteAllText(Path.Combine(folder.FullName, "c.step"), "new");

            var changes = OutputListing.Compare(copies, OutputListing.Read(folder.FullName, CancellationToken.None));

            Assert.Equal((Path.Combine(folder.FullName, "a.step"), @"C:\b\disk\a.step"), (Assert.Single(changes.Replaced).Path, changes.Replaced[0].DiskCopy));
            Assert.Equal(Path.Combine(folder.FullName, "b.step"), Assert.Single(changes.Removed).Path);
            Assert.Equal(Path.Combine(folder.FullName, "c.step"), Assert.Single(changes.Added));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Retention_keeps_the_newest_copy_folders_and_leaves_other_backups_alone()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentCopyRetention");
        try
        {
            var data = new DataRoot(folder.FullName);
            for (var index = 0; index < UnrestrictedCopyRetention.KeepNewest + 5; index++)
            {
                var copies = Directory.CreateDirectory(Path.Combine(data.BackupsDir, $"c_{index:D2}"));
                var manifest = Path.Combine(copies.FullName, UnrestrictedCopies.FileName);
                File.WriteAllText(manifest, "{}");
                File.SetLastWriteTimeUtc(manifest, At.UtcDateTime.AddMinutes(index));
            }
            Directory.CreateDirectory(Path.Combine(data.BackupsDir, "c_other"));
            var findings = new List<JobFinding>();

            UnrestrictedCopyRetention.Prune(data, "c_24", findings.Add);

            var left = Directory.GetDirectories(data.BackupsDir).Select(path => Path.GetFileName(path)).ToHashSet();
            Assert.Contains("c_other", left);
            Assert.Contains("c_24", left); // the current change is never pruned
            Assert.Equal(Enumerable.Range(4, 20).Select(index => $"c_{index:D2}").Append("c_24").ToHashSet(),
                left.Where(name => name != "c_other").ToHashSet());
            Assert.Equal(4, findings.Count(finding => finding.Kind == "copiesPruned"));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void The_save_as_veto_refuses_only_existing_files_that_are_not_declared()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentOverwrite");
        try
        {
            var existing = Path.Combine(folder.FullName, "existing.STEP");
            var declared = Path.Combine(folder.FullName, "declared.SLDPRT");
            File.WriteAllText(existing, "x");
            File.WriteAllText(declared, "x");
            var targets = new HashSet<string>([declared], StringComparer.OrdinalIgnoreCase);

            Assert.True(RefusesOverwrite(existing, targets));
            Assert.False(RefusesOverwrite(declared, targets));
            Assert.False(RefusesOverwrite(Path.Combine(folder.FullName, "new.STEP"), targets));
            Assert.False(RefusesOverwrite("<not a path>", targets));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Copies_need_twice_their_size_free_and_a_missing_file_counts_as_empty()
    {
        var root = Path.GetTempPath();
        Assert.Null(NoRoom(root, 0, "disk copies"));
        Assert.Contains("no disk copies were taken", NoRoom(root, long.MaxValue / 2, "disk copies"), StringComparison.Ordinal);
        Assert.Equal(0, SizeOf(Path.Combine(root, Guid.NewGuid().ToString("N") + ".SLDPRT")));
        Assert.Equal(0, SizeOf(""));
    }

    [Fact]
    public void The_Kit_write_grants_refuse_anything_outside_the_declared_scope_before_asking_SolidWorks()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentUnrestrictedKit");
        try
        {
            var output = Directory.CreateDirectory(Path.Combine(folder.FullName, "out")).FullName;
            var closed = Path.Combine(folder.FullName, "closed.SLDPRT");
            File.WriteAllText(Path.Combine(output, "taken.STEP"), "x");
            var request = new UnrestrictedSnippetRequest(Instance, "worker-1", "ctx.SetResult(1);", "Export.", [Target.Path, closed], output, [], 10, "session-1");
            var plan = new UnrestrictedSnippetPlan(request, "34.1.1", [Target], [closed], [Target]);
            var read = new JobKitRuntime(() => throw new InvalidOperationException("no SolidWorks is asked for"), CallerContext.Windows,
                _ => throw new InvalidOperationException("no hidden open is made"), CancellationToken.None);
            var kit = new UnrestrictedKitRuntime(read, null!, plan, null!, () => true, _ => { }, CancellationToken.None);

            Assert.Equal(SafetyRules.FloorSaveWritesBystanders, Rule(() => kit.SaveOpenPart(Sw(@"C:\Work\undeclared.SLDPRT"))));
            Assert.Equal(SafetyRules.ContractOutputFolder, Rule(() => kit.Export(Sw(closed), Sw(System.IO.Path.Combine(folder.FullName, "outside.STEP")))));
            Assert.Equal(SafetyRules.FloorOverwriteUndeclared, Rule(() => kit.Export(Sw(closed), Sw(System.IO.Path.Combine(output, "taken.STEP")))));
            Assert.Equal(SafetyRules.FloorReadSaved, Rule(() => kit.Export(Sw(@"C:\Work\undeclared.SLDPRT"), Sw(System.IO.Path.Combine(output, "new.STEP")))));
            Assert.Equal(SafetyRules.FloorSaveWritesBystanders, Rule(() => kit.FirstSaveOpenPart("Part9", Sw(System.IO.Path.Combine(output, "new.SLDPRT")))));
        }
        finally { folder.Delete(recursive: true); }

        static SwPath Sw(string path) => SwPath.From(path, CallerContext.Windows);

        static string? Rule(Action call) => Assert.ThrowsAny<IOException>(call).Data[SafetyRules.DataKey] as string;
    }
}
