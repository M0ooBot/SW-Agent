using SwAgent.Core.Ipc;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Verification;

/// <summary>The observed read's before-and-after comparison (SPEC/11 §6.1 items 4 and 5), over recorded snapshots.</summary>
public sealed class ObservedSessionTests
{
    private const string Assembly = @"C:\Fixture\top.SLDASM";
    private const string Part = @"C:\Fixture\gear.SLDPRT";
    private static readonly DateTime Start = new(2026, 12, 6, 4, 0, 0, DateTimeKind.Utc);
    private static readonly ObservedFile Saved = new(Start.AddHours(-1), 1000);
    private static readonly HashSet<string> Targets = new([Assembly], StringComparer.OrdinalIgnoreCase);

    private static ObservedDocument Doc(string path, bool visible = true, bool dirty = false, int stamp = 7, string? configuration = "Default",
        ObservedFile? file = null) => new(path, Path.GetFileName(path), visible, dirty, stamp, configuration, file ?? Saved);

    private static ObservedSession Session(IReadOnlyDictionary<string, ObservedFile?>? files = null, int? selections = 0, params ObservedDocument[] documents) =>
        new(documents, Assembly, selections, [true, true, true], @"C:\Fixture", files ?? new Dictionary<string, ObservedFile?>(), Start);

    [Fact]
    public void An_unchanged_session_has_no_findings()
    {
        var before = Session(null, 0, Doc(Assembly), Doc(Part, visible: false));
        Assert.Empty(ObservedSession.Compare(before, before with { }, Targets));
    }

    [Fact]
    public void A_target_change_is_an_input_change_and_another_is_changed_during_the_job()
    {
        var before = Session(null, 0, Doc(Assembly), Doc(Part, visible: false));
        var after = Session(null, 0, Doc(Assembly, stamp: 8), Doc(Part, visible: false, dirty: true, configuration: "Other"));
        var findings = ObservedSession.Compare(before, after, Targets);
        Assert.Equal(["inputChanged", "changedDuringJob"], findings.Select(finding => finding.Kind));
        Assert.Contains("update stamp", findings[0].Detail, StringComparison.Ordinal);
        Assert.Contains("unsaved changes now", findings[1].Detail, StringComparison.Ordinal);
        Assert.Contains("active configuration", findings[1].Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(findings, finding => finding.Kind == ObservedSession.SaveKind);
    }

    [Fact]
    public void A_rewritten_saved_file_is_a_save_and_comes_first()
    {
        var before = Session(null, 0, Doc(Assembly), Doc(Part, dirty: true));
        var after = Session(null, 0, Doc(Assembly, visible: false), Doc(Part, file: new(Start.AddSeconds(3), 1200)));
        var findings = ObservedSession.Compare(before, after, Targets);
        Assert.Equal(ObservedSession.SaveKind, findings[0].Kind);
        Assert.Equal(Part, findings[0].Path);
        Assert.Contains(findings, finding => finding.Kind == "uiChanged" && finding.Path == Assembly);
    }

    [Fact]
    public void Unsaved_changes_that_vanish_without_a_write_are_not_a_save()
    {
        var before = Session(null, 0, Doc(Part, dirty: true));
        var finding = Assert.Single(ObservedSession.Compare(before, Session(null, 0, Doc(Part)), Targets));
        Assert.Equal("changedDuringJob", finding.Kind);
        Assert.Contains("unsaved changes are gone", finding.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Documents_that_open_or_close_are_reported_and_one_saved_to_a_new_file_is_a_save()
    {
        const string Untitled = @"C:\Fixture\Part9.SLDPRT";
        var before = Session(null, 0, Doc(Assembly), Doc(Part));
        var after = Session(null, 0, Doc(Assembly), Doc(@"C:\Fixture\other.SLDPRT"), Doc(Untitled, file: new(Start.AddSeconds(1), 10)));
        var findings = ObservedSession.Compare(before, after, Targets);
        Assert.Contains(findings, finding => finding.Kind == "missingDocument" && finding.Path == Part);
        Assert.Contains(findings, finding => finding.Kind == "unexpectedDocument" && finding.Path.EndsWith("other.SLDPRT", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.Kind == ObservedSession.SaveKind && finding.Path == Untitled);
    }

    [Fact]
    public void A_closed_target_file_written_during_the_read_is_a_save()
    {
        var files = new Dictionary<string, ObservedFile?> { [Part] = Saved };
        var before = Session(files, 0, Doc(Assembly));
        var after = Session(new Dictionary<string, ObservedFile?> { [Part] = new(Start.AddSeconds(2), 1000) }, 0, Doc(Assembly));
        var finding = Assert.Single(ObservedSession.Compare(before, after, Targets));
        Assert.Equal((ObservedSession.SaveKind, Part), (finding.Kind, finding.Path));
    }

    [Fact]
    public void A_resolved_lightweight_component_is_a_change_of_its_assembly()
    {
        var before = Session(null, 0, Doc(Assembly) with { Lightweight = 4 });
        var finding = Assert.Single(ObservedSession.Compare(before, Session(null, 0, Doc(Assembly) with { Lightweight = 3 }), Targets));
        Assert.Equal("inputChanged", finding.Kind);
        Assert.Contains("4 to 3: a component was resolved", finding.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(60, 30)]
    [InlineData(600, 570)]
    [InlineData(20, 10)]
    public void An_observed_read_stops_its_script_early_enough_to_settle_before_the_deadline_kill(int budget, int stop) =>
        Assert.Equal(TimeSpan.FromSeconds(stop), SwAgent.Host.Jobs.ObservedReadExecutor.StopAfter(TimeSpan.FromSeconds(budget)));

    [Fact]
    public void An_active_document_change_is_reported()
    {
        var before = Session(null, 0, Doc(Assembly), Doc(Part));
        var finding = Assert.Single(ObservedSession.Compare(before, before with { Active = Part, Selections = 3 }, Targets));
        Assert.Equal(("activeChanged", Part), (finding.Kind, finding.Path));
        Assert.Contains(Assembly, finding.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_selection_change_on_the_same_active_document_is_reported()
    {
        var finding = Assert.Single(ObservedSession.Compare(Session(null, 0, Doc(Assembly)), Session(null, 2, Doc(Assembly)), Targets));
        Assert.Equal("selectionChanged", finding.Kind);
    }

    [Fact]
    public void Findings_are_bounded_but_a_save_is_never_left_out()
    {
        var parts = Enumerable.Range(0, 30).Select(index => Doc($@"C:\Fixture\p{index}.SLDPRT")).ToArray();
        var before = Session(null, 0, [.. parts, Doc(Part)]);
        var after = Session(null, 0, [.. parts.Select(part => part with { Stamp = 99 }), Doc(Part, file: new(Start.AddSeconds(1), 5))]);
        var findings = ObservedSession.Compare(before, after, Targets);
        Assert.Equal(SnippetWireLimits.Findings + 1, findings.Count);
        Assert.Equal(ObservedSession.SaveKind, findings[0].Kind);
        Assert.Equal("findingsOverflow", findings[^1].Kind);
        Assert.Contains("19 more", findings[^1].Detail, StringComparison.Ordinal);
    }
}
