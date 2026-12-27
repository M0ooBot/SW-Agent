namespace SwAgent.Core.Safety;

/// <summary>
/// What a checked part edit says when a drawing of the part is open (SPEC/11 §6.4 item 8): the route rebuilds each referencing
/// assembly and compares it, and has no such check for a drawing.
/// </summary>
public static class DrawingHolderRefusal
{
    /// <summary>The refusal's text.</summary>
    /// <param name="part">The part, by path or title.</param>
    /// <param name="drawings">The open drawings that show it, by path or title.</param>
    /// <param name="unrestrictedOffered">Whether the safety mode runs unrestricted snippets, which take an open drawing.</param>
    public static string Message(string part, IReadOnlyList<string> drawings, bool unrestrictedOffered)
    {
        ArgumentException.ThrowIfNullOrEmpty(part);
        ArgumentNullException.ThrowIfNull(drawings);
        var one = drawings.Count == 1;
        var named = string.Join(", ", drawings.Select(drawing => $"'{drawing}'"));
        var text = $"The {(one ? "drawing" : "drawings")} {named} {(one ? "is" : "are")} open and {(one ? "shows" : "show")} '{part}'. " +
            "A checked edit cannot check how a drawing rebuilds, so it was refused and nothing was changed. " +
            $"Ask the user to close the {(one ? "drawing" : "drawings")}, saving {(one ? "it" : "them")} first if needed (keep the part open " +
            "in its own window), then submit again.";
        return unrestrictedOffered
            ? text + " Or leave " + (one ? "it" : "them") + " open and make the change with an unrestricted snippet " +
              "(effects \"unrestricted\"), which this safety mode allows: SW-Agent then keeps recovery copies but does not check the result."
            : text;
    }
}
