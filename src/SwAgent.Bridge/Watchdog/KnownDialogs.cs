using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SwAgent.Bridge.Watchdog;

/// <summary>A button of a dialog as UI Automation and Win32 show it.</summary>
/// <param name="Name">Its label (an accelerator <c>&amp;</c> left in; <see cref="KnownDialogs.NormalizeButton"/> takes it out).</param>
/// <param name="Enabled">It takes input.</param>
internal sealed record DialogButton(string Name, bool Enabled);

/// <summary>What a dialog shows at one moment (SPEC/11 §14): read through UI Automation, with Win32's child windows beside it.</summary>
/// <param name="Title">Its caption.</param>
/// <param name="Text">Its message text (static controls, or UI Automation's text elements).</param>
/// <param name="Buttons">Every push button it shows, enabled or not, title bar buttons left out.</param>
/// <param name="Inputs">The other controls a person could change or follow (edit boxes, check boxes, radio buttons, lists, links), by control type; empty for a plain message box.</param>
internal sealed record DialogControls(string Title, string Text, IReadOnlyList<DialogButton> Buttons, IReadOnlyList<string> Inputs)
{
    /// <summary>Whether another read shows the same: caption, text, buttons (labels and states, in order) and inputs.</summary>
    /// <param name="other">The other read.</param>
    /// <returns>True when nothing differs.</returns>
    public bool SameAs(DialogControls? other) =>
        other is not null && string.Equals(Title, other.Title, StringComparison.Ordinal) && string.Equals(Text, other.Text, StringComparison.Ordinal)
        && Buttons.SequenceEqual(other.Buttons) && Inputs.SequenceEqual(other.Inputs, StringComparer.Ordinal);

    /// <summary>
    /// Whether the read is complete enough to decide to leave the dialog alone for good: it shows text and at least one
    /// enabled button. A box being built shows no text, or its buttons still disabled, for a moment.
    /// </summary>
    public bool Complete => !string.IsNullOrWhiteSpace(Text) && Buttons.Any(b => b.Enabled);
}

/// <summary>A SolidWorks dialog SW-Agent may answer (SPEC/11 §14, DESIGN.md §7.3).</summary>
/// <param name="Id">A stable name, as the health history and the bridge log show it.</param>
/// <param name="TitlePrefix">Its caption starts with this (ignoring case), or null for any caption: SolidWorks puts its product name there ("SOLIDWORKS Design", "SOLIDWORKS Premium"...).</param>
/// <param name="Text">Its whole message text, compared after <see cref="KnownDialogs.NormalizeText"/>.</param>
/// <param name="Buttons">The exact set of enabled buttons it shows, compared after <see cref="KnownDialogs.NormalizeButton"/>.</param>
/// <param name="Press">The button pressed; one of <paramref name="Buttons"/>.</param>
/// <param name="OwnedOnly">Answered only in a SolidWorks SW-Agent started itself; required for every entry with more than one button.</param>
/// <param name="Evidence">Where and how the dialog was seen, and why the answer changes no file.</param>
/// <param name="Notice">What the user should still know once it is answered, said in the tray notice; null for nothing.</param>
internal sealed record KnownDialog(string Id, string? TitlePrefix, string Text, IReadOnlyList<string> Buttons, string Press, bool OwnedOnly, string Evidence,
    string? Notice = null);

/// <summary>What <see cref="KnownDialogs.Decide(DialogControls, bool)"/> says about a dialog.</summary>
/// <param name="Entry">The entry its title and text match, or null.</param>
/// <param name="Press">The button to press, or null to leave the dialog alone.</param>
/// <param name="Reason">Why it is answered or left alone, for the bridge log.</param>
internal sealed record DialogDecision(KnownDialog? Entry, string? Press, string Reason)
{
    /// <summary>Whether the dialog is to be answered.</summary>
    public bool Acknowledge => Press is not null;
}

/// <summary>
/// The maintained list of SolidWorks dialogs SW-Agent answers (SPEC/11 §14, DESIGN.md §7.3): informational boxes whose
/// only enabled button is OK, so there is no choice to get wrong. The bridge never answers any other dialog of the
/// user's SolidWorks. An entry matches a dialog's whole text (not a phrase in it), its caption's start, and the exact set
/// of enabled buttons, read through UI Automation at the moment it is answered; a dialog with any other control a person
/// could change (an edit box, a check box, a link) is never answered. Only in a SolidWorks SW-Agent started itself may an
/// entry name one button of several, and each such entry needs evidence that the choice changes no file. Add an entry
/// only with the dialog as SolidWorks showed it (its text, buttons and window structure) and where it was seen.
/// </summary>
internal static partial class KnownDialogs
{
    /// <summary>The OK button's label.</summary>
    public const string Ok = "OK";

    /// <summary>The toolbar message's text.</summary>
    public const string ToolbarInconsistentText = "Toolbar information is inconsistent, default toolbar setting will be used.";

    /// <summary>The second-session journal message's text.</summary>
    public const string SecondSessionJournalText = "A journal file could not be created. Auto recover will not work. Another session of SOLIDWORKS may already be running on this machine.";

    /// <summary>The known dialogs.</summary>
    public static IReadOnlyList<KnownDialog> Known { get; } =
    [
        // SolidWorks 2026 SP1.1 (34.1.1), 2026-12-06, a disposable process started from the desktop (PID 11004), and often
        // before on this machine: while SolidWorks starts, a task dialog (#32770, caption "SOLIDWORKS Design") owned by
        // the splash window (class Afx:..., caption "splash", shown and disabled), its text drawn by DirectUIHWND (UI
        // Automation: a Text element, AutomationId ContentText) and one OK button (Win32 child Button "OK" in a
        // CtrlNotifySink; UI Automation: CCPushButton, AutomationId CommandButton_1, no Invoke pattern; MSAA: push button,
        // default action "Push"; pressed with TDM_CLICK_BUTTON 1). SolidWorks does not finish starting until it is answered. Screenshot:
        // docs/spikes/s0e-toolbar-dialog-34.1.1.png. Cause (S0e): the user profile's toolbar layout
        // (HKCU\Software\SolidWorks\SOLIDWORKS 2026\User Interface) says 128 bars in General-Summary but holds 112
        // General-Bar keys, the last empty: a SolidWorks ended while it saved its layout at exit. OK only acknowledges;
        // SolidWorks uses its default toolbars either way and opens no document.
        new("toolbar-inconsistent", "SOLIDWORKS", ToolbarInconsistentText, [Ok], Ok, OwnedOnly: false,
            "SolidWorks 34.1.1 startup, 2026-12-06 (docs/spikes/s0e-toolbar-dialog-34.1.1.png): task dialog over the splash, OK only"),

        // SolidWorks 2026 (34.0.0), Smoke runs from 2026-11-18 (SmokeDialogs): a second SolidWorks 2026 on the machine
        // shows this once while it starts, a top-level #32770 of the process whose owner (the frame being made) is not
        // shown yet, with static text and one native OK button; its start-up does not complete until it is answered. Seen
        // again live on 2026-12-06 through the bridge: on 34.1.1 a task dialog captioned "SOLIDWORKS Design" (Win32 child
        // Button "OK"), on 32.5.0 captioned "SOLIDWORKS"; the text shows two spaces after "created.". OK only acknowledges
        // that auto recover is off for that session, which the tray notice says.
        new("second-session-journal", "SOLIDWORKS", SecondSessionJournalText, [Ok], Ok, OwnedOnly: false,
            "SolidWorks 34.0.0 second-session startup, Smoke runs 2026-11-18; 34.1.1 and 32.5.0 through the bridge, 2026-12-06: OK only (on 34.1.1 an OK-only message box, its OK control id IDCANCEL)",
            "Auto recover is off in this SolidWorks session."),
    ];

    /// <summary>The entry a dialog's caption and text match, before its buttons are read; null when none.</summary>
    /// <param name="title">Its caption.</param>
    /// <param name="text">Its text; null while it is not read yet.</param>
    /// <returns>The entry, or null.</returns>
    public static KnownDialog? MatchText(string? title, string? text) => MatchText(title, text, Known);

    /// <summary>The entry of a list a dialog's caption and text match (tests give their own list).</summary>
    /// <param name="title">Its caption.</param>
    /// <param name="text">Its text; null while it is not read yet.</param>
    /// <param name="known">The entries.</param>
    /// <returns>The entry, or null.</returns>
    internal static KnownDialog? MatchText(string? title, string? text, IReadOnlyList<KnownDialog> known)
    {
        ArgumentNullException.ThrowIfNull(known);
        if (text is null)
            return null;
        var seen = NormalizeText(text);
        var caption = NormalizeText(title ?? "");
        return known.FirstOrDefault(entry =>
            string.Equals(seen, NormalizeText(entry.Text), StringComparison.OrdinalIgnoreCase)
            && (entry.TitlePrefix is null || caption.StartsWith(entry.TitlePrefix, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Whether to answer a dialog, and with which button: its caption and text match an entry; it shows no input; its
    /// enabled buttons are exactly the entry's (no more, none missing, none twice); and an entry with more than one
    /// button, or marked owned-only, applies only to a SolidWorks SW-Agent started.
    /// </summary>
    /// <param name="seen">What the dialog shows now.</param>
    /// <param name="owned">The dialog belongs to a SolidWorks SW-Agent started itself (study slot, test instance).</param>
    /// <returns>The decision.</returns>
    public static DialogDecision Decide(DialogControls seen, bool owned) => Decide(seen, owned, Known);

    /// <summary>The decision of <see cref="Decide(DialogControls, bool)"/> against a list of entries (tests give their own).</summary>
    /// <param name="seen">What the dialog shows now.</param>
    /// <param name="owned">The dialog belongs to a SolidWorks SW-Agent started itself.</param>
    /// <param name="known">The entries.</param>
    /// <returns>The decision.</returns>
    internal static DialogDecision Decide(DialogControls seen, bool owned, IReadOnlyList<KnownDialog> known)
    {
        ArgumentNullException.ThrowIfNull(seen);
        if (MatchText(seen.Title, seen.Text, known) is not { } entry)
            return new(null, null, "its text is not on the known list");
        if (seen.Inputs.Count > 0)
            return new(entry, null, $"it shows {string.Join(", ", seen.Inputs)} besides its buttons");
        if (entry.Buttons.Count != 1 && !entry.OwnedOnly)
            return new(entry, null, "an entry with several buttons must be owned-only");
        if (entry.OwnedOnly && !owned)
            return new(entry, null, "the entry applies only to a SolidWorks SW-Agent started");
        var enabled = seen.Buttons.Where(b => b.Enabled).Select(b => NormalizeButton(b.Name)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var expected = entry.Buttons.Select(NormalizeButton).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (!enabled.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase))
            return new(entry, null, enabled.Count == 0 ? "it shows no enabled button" : $"its enabled buttons are {Quote(enabled)}, not {Quote(expected)}");
        var press = enabled.First(b => string.Equals(b, NormalizeButton(entry.Press), StringComparison.OrdinalIgnoreCase));
        return new(entry, press, $"it matches {entry.Id} and its enabled button{(expected.Count == 1 ? " is" : "s are")} {Quote(expected)}");
    }

    /// <summary>
    /// A message text as compared: Unicode-normalized (NFKC: a no-break space is a space), runs of white space as one space,
    /// curly quotes as straight ones, trimmed. Case is ignored by the comparison.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The normalized text.</returns>
    public static string NormalizeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = text.Normalize(NormalizationForm.FormKC)
            .Replace((char)0x2018, '\'').Replace((char)0x2019, '\'').Replace((char)0x201C, '"').Replace((char)0x201D, '"');
        return Spaces().Replace(normalized, " ").Trim();
    }

    /// <summary>A button label as compared: its accelerator marker taken out (<c>&amp;OK</c> is OK, <c>&amp;&amp;</c> is a literal ampersand), then <see cref="NormalizeText"/>.</summary>
    /// <param name="name">The label.</param>
    /// <returns>The normalized label.</returns>
    public static string NormalizeButton(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var builder = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] == '&')
            {
                if (i + 1 < name.Length && name[i + 1] == '&')
                {
                    builder.Append('&');
                    i++;
                }
                continue;
            }
            builder.Append(name[i]);
        }
        return NormalizeText(builder.ToString());
    }

    private static string Quote(IEnumerable<string> names) => "[" + string.Join(", ", names.Select(n => string.Create(CultureInfo.InvariantCulture, $"“{n}”"))) + "]";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
