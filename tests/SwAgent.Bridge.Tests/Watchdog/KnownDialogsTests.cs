using SwAgent.Bridge.Watchdog;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>
/// The known informational dialogs (SPEC/11 §14): a dialog is answered only when its whole text and its caption match an
/// entry, it shows no input, and its enabled buttons are exactly the entry's, OK alone for any SolidWorks.
/// </summary>
public sealed class KnownDialogsTests
{
    private const string Toolbar = KnownDialogs.ToolbarInconsistentText;
    private static readonly DialogButton Ok = new("OK", true);

    private static DialogControls Box(string text, params DialogButton[] buttons) => new("SOLIDWORKS Design", text, buttons, []);

    [Fact]
    public void The_toolbar_message_with_its_one_ok_button_is_answered_with_ok()
    {
        var decision = KnownDialogs.Decide(Box(Toolbar, Ok), owned: false);
        Assert.Equal(("toolbar-inconsistent", "OK"), (decision.Entry?.Id, decision.Press));
        Assert.True(decision.Acknowledge);
    }

    [Theory]
    [InlineData("Toolbar information is inconsistent, default toolbar setting will be used.")]
    [InlineData("  toolbar INFORMATION is inconsistent,\r\ndefault toolbar setting will be used.  ")]
    [InlineData("Toolbar information is inconsistent,<nbsp>default toolbar\tsetting will be used.")]
    public void Text_is_compared_whole_ignoring_case_and_runs_of_white_space(string text)
    {
        var shown = text.Replace("<nbsp>", ((char)0xA0).ToString(), StringComparison.Ordinal);
        Assert.Equal("toolbar-inconsistent", KnownDialogs.MatchText("SOLIDWORKS Premium", shown)?.Id);
    }

    [Theory]
    [InlineData("Toolbar information is inconsistent.")] // part of it
    [InlineData("Toolbar information is inconsistent, default toolbar setting will be used. Save the document?")] // more than it
    [InlineData("Toolbar information is inconsistent default toolbar setting will be used")] // punctuation counts
    [InlineData("")]
    public void Other_texts_do_not_match(string text)
    {
        Assert.Null(KnownDialogs.MatchText("SOLIDWORKS Design", text));
        Assert.False(KnownDialogs.Decide(Box(text, Ok), owned: true).Acknowledge);
    }

    [Fact]
    public void A_caption_that_is_not_solidworks_or_a_text_not_read_yet_does_not_match()
    {
        Assert.Null(KnownDialogs.MatchText("Notepad", Toolbar));
        Assert.Null(KnownDialogs.MatchText("SOLIDWORKS Design", null));
        Assert.Equal("second-session-journal", KnownDialogs.MatchText("SOLIDWORKS", KnownDialogs.SecondSessionJournalText.Replace("created. ", "created.  ", StringComparison.Ordinal))?.Id); // as 2026 shows it
        Assert.Null(KnownDialogs.MatchText("", KnownDialogs.SecondSessionJournalText));
    }

    [Fact]
    public void Ok_and_cancel_is_never_answered()
    {
        var decision = KnownDialogs.Decide(Box(Toolbar, Ok, new DialogButton("Cancel", true)), owned: true);
        Assert.False(decision.Acknowledge);
        Assert.Equal("toolbar-inconsistent", decision.Entry?.Id);
        Assert.Contains("Cancel", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_disabled_second_button_does_not_count_but_two_oks_no_button_or_another_label_do()
    {
        Assert.True(KnownDialogs.Decide(Box(Toolbar, Ok, new DialogButton("Help", false)), owned: false).Acknowledge);
        Assert.False(KnownDialogs.Decide(Box(Toolbar, Ok, Ok), owned: false).Acknowledge);
        Assert.False(KnownDialogs.Decide(Box(Toolbar), owned: false).Acknowledge);
        Assert.False(KnownDialogs.Decide(Box(Toolbar, new DialogButton("OK", false)), owned: false).Acknowledge);
        Assert.False(KnownDialogs.Decide(Box(Toolbar, new DialogButton("Yes", true)), owned: false).Acknowledge);
    }

    [Fact]
    public void An_accelerator_in_a_button_label_is_not_part_of_it()
    {
        Assert.Equal("OK", KnownDialogs.Decide(Box(Toolbar, new DialogButton("&OK", true)), owned: false).Press);
        Assert.Equal("Save & close", KnownDialogs.NormalizeButton("&Save && close"));
        Assert.Equal("", KnownDialogs.NormalizeButton("&"));
    }

    [Fact]
    public void A_dialog_with_an_input_is_never_answered()
    {
        var withCheckBox = new DialogControls("SOLIDWORKS Design", Toolbar, [Ok], ["check box"]);
        var decision = KnownDialogs.Decide(withCheckBox, owned: true);
        Assert.False(decision.Acknowledge);
        Assert.Contains("check box", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_text_not_on_the_list_is_never_answered_even_with_ok_alone()
    {
        var decision = KnownDialogs.Decide(Box("Rebuild errors occurred.", Ok), owned: true);
        Assert.Equal((null, null), (decision.Entry, decision.Press));
    }

    [Fact]
    public void A_save_in_new_version_prompt_is_never_answered()
    {
        // GOTCHAS §22, §100: "Yes" rewrites the file in the new version.
        var prompt = Box("This document was saved in an older version of SOLIDWORKS. Do you want to save it in the current version?",
            new DialogButton("&Yes", true), new DialogButton("&No", true), new DialogButton("Cancel", true));
        Assert.False(KnownDialogs.Decide(prompt, owned: true).Acknowledge);
    }

    [Fact]
    public void An_owned_only_entry_answers_its_one_named_button_only_in_a_solidworks_sw_agent_started()
    {
        KnownDialog addIn = new("test-add-in", "SOLIDWORKS", "Load the add-in again?", ["Load", "Do not load"], "Do not load", OwnedOnly: true, "test");
        var prompt = Box("Load the add-in again?", new DialogButton("Load", true), new DialogButton("Do not load", true));
        Assert.Equal("Do not load", KnownDialogs.Decide(prompt, owned: true, [addIn]).Press);
        Assert.False(KnownDialogs.Decide(prompt, owned: false, [addIn]).Acknowledge);
        Assert.False(KnownDialogs.Decide(Box("Load the add-in again?", new DialogButton("Do not load", true)), owned: true, [addIn]).Acknowledge); // a button missing

        var notOwnedOnly = addIn with { OwnedOnly = false };
        Assert.False(KnownDialogs.Decide(prompt, owned: true, [notOwnedOnly]).Acknowledge); // several buttons need owned-only
    }

    [Fact]
    public void Every_entry_is_well_formed_and_only_ok_entries_apply_to_the_users_solidworks()
    {
        Assert.Equal(KnownDialogs.Known.Count, KnownDialogs.Known.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(KnownDialogs.Known, entry =>
        {
            Assert.Matches("^[a-z0-9]+(-[a-z0-9]+)*$", entry.Id);
            Assert.False(string.IsNullOrWhiteSpace(entry.Evidence));
            Assert.Equal(KnownDialogs.NormalizeText(entry.Text), entry.Text);
            Assert.Contains(entry.Press, entry.Buttons);
            if (!entry.OwnedOnly)
            {
                Assert.Equal(["OK"], entry.Buttons);
                Assert.Equal("OK", entry.Press);
            }
        });
        Assert.Equal("toolbar-inconsistent", KnownDialogs.Known[0].Id);
    }
}
