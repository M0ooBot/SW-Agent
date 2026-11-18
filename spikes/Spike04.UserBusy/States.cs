namespace SwAgent.Spikes.Spike04;

/// <summary>One state the user puts SolidWorks in: how to get there (from the state before it in the list, and, for
/// the hidden-open test, from idle), and how to leave it.</summary>
internal sealed record UserState(string Name, string Enter, string Leave, bool Modal = false, string? EnterFromIdle = null)
{
    public string FromIdle => EnterFromIdle ?? Enter;
}

/// <summary>The states spike 4 polls (SPEC/00 spike 4: sketch, Extrude PropertyManager, Measure, idle; plus a selection,
/// a sketch tool mid-use, and a modal dialog, which DESIGN.md §8.4's precheck also has to tell apart).</summary>
internal static class States
{
    public static readonly IReadOnlyList<UserState> All =
    [
        new("idle",
            "Click an empty area of the graphics view, press Esc twice, and leave SolidWorks idle with nothing selected.",
            "Nothing to undo: just press Enter."),
        new("selection",
            "Click one face of the model so it is selected (highlighted), and leave it selected.",
            "Press Esc in the graphics view to clear the selection."),
        new("sketch",
            "Select Front Plane in the FeatureManager tree and click Sketch (Sketch tab). Draw a circle: Circle tool, click " +
            "a centre, click again for the radius. Press Esc so no tool is active, and stay in the sketch.",
            "Stay in the sketch for the next state: just press Enter."),
        new("sketchTool",
            "Still in the sketch, pick the Line tool and click once in the view to start a line; leave the line following " +
            "the mouse (do not click again, and keep the mouse still).",
            "Press Esc twice to drop the line, then exit the sketch with the exit icon at the top right of the view (the " +
            "sketch with your circle stays in the tree).",
            EnterFromIdle:
            "Select Front Plane in the FeatureManager tree and click Sketch. Pick the Line tool and click once in the view to " +
            "start a line; leave the line following the mouse (do not click again, and keep the mouse still)."),
        new("extrude",
            "Select the sketch with your circle in the FeatureManager tree, then click Features > Extruded Boss/Base. The " +
            "Extrude PropertyManager opens with a yellow preview. Leave it open; do not click OK.",
            "Click the red X (Cancel) at the top of the PropertyManager.",
            EnterFromIdle:
            "If the tree has no sketch with a circle in it yet, make one first (Front Plane, Sketch, Circle, then exit the " +
            "sketch). Select that sketch in the tree, then click Features > Extruded Boss/Base. The Extrude PropertyManager " +
            "opens with a yellow preview. Leave it open; do not click OK."),
        new("measure",
            "Click Tools > Evaluate > Measure, then click one face of the model so the Measure window shows a result. Leave " +
            "the Measure window open.",
            "Close the Measure window (its X)."),
        new("options",
            "Click Tools > Options (the gear icon): the System Options dialog opens. Leave it open. While it is open the " +
            "spike's calls may be refused or wait; that is one of the results.",
            "Click Cancel in the Options dialog.",
            Modal: true),
    ];

    /// <summary>Where a hidden open mid-command is tried (SPEC/00: "with the user mid-command").</summary>
    public static readonly IReadOnlyList<string> Disturbed = ["sketchTool", "extrude", "measure"];

    public static UserState Named(string name) => All.Single(s => s.Name == name);
}
