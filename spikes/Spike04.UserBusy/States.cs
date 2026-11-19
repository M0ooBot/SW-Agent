namespace SwAgent.Spikes.Spike04;

/// <summary>One state the user puts SolidWorks in: how to get there (from the state before it in the list, and, for
/// the hidden-open test, from idle), and how to leave it.</summary>
internal sealed record UserState(string Name, string Enter, string Leave, bool Modal = false, string? EnterFromIdle = null)
{
    public string FromIdle => EnterFromIdle ?? Enter;

    /// <summary>A state that would not survive the user coming back to the terminal (a context menu, an in-place rename,
    /// the Modify box) or that must be watched in SolidWorks: the user does <see cref="Prepare"/> first, presses Enter,
    /// and then has a few seconds to do <see cref="Enter"/> in SolidWorks; the polls run between two beeps.</summary>
    public bool Timed { get; init; }

    /// <summary>For a timed state: what to set up before pressing Enter (null: nothing).</summary>
    public string? Prepare { get; init; }

    /// <summary>For a timed state: what to ask after the polls (null: a general question).</summary>
    public string? Question { get; init; }

    /// <summary>For the hidden-open test: one more question after "did anything change" (P4-7 a for Measure).</summary>
    public string? DisturbQuestion { get; init; }

    /// <summary>The fixture the state is entered in: the spike opens it visibly and makes it SolidWorks' active document
    /// (announced) before the state's steps, if it is not the active one already (P4-7 d).</summary>
    public TestDocument Document { get; init; } = TestDocument.Part;
}

/// <summary>The spike's fixtures a state can be entered in.</summary>
internal enum TestDocument
{
    Part,
    Assembly,
    Drawing,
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
            "Close the Measure window (its X).")
        {
            DisturbQuestion = "Look at the Measure window now: does it still show the result (the numbers) for the face you " +
                "clicked, and does its title still name the part (\"Measure - part.SLDPRT\")?",
        },
        new("options",
            "Click Tools > Options (the gear icon): the System Options dialog opens. Leave it open. While it is open the " +
            "spike's calls may be refused or wait; that is one of the results.",
            "Click Cancel in the Options dialog.",
            Modal: true),
    ];

    /// <summary>The re-run's states (P4-7 b, c, e; finding 04), polled only when asked for (--states or --preset p47).
    /// The floating layouts (P4-8) are recorded for the owned-window rule; each is put back afterwards, since
    /// SolidWorks keeps its layout for the user's own sessions too.</summary>
    public static readonly IReadOnlyList<UserState> ReRun =
    [
        new("extrudeClosed",
            "First make a closed sketch: select Front Plane in the FeatureManager tree, click Sketch, draw a circle (Circle " +
            "tool, click a centre, click again), then click the exit icon at the top right of the view so you are OUT of the " +
            "sketch. Then click that new sketch in the tree and click Features > Extruded Boss/Base. The Extrude " +
            "PropertyManager opens with a yellow preview. Leave it open; do not click OK.",
            "Click the red X (Cancel) at the top of the PropertyManager."),
        new("massProps",
            "Click Tools > Evaluate > Mass Properties. Leave its window open.",
            "Close the Mass Properties window (its X or its Close button)."),
        new("modify",
            "Click the SolidWorks button in the taskbar (do not click inside SolidWorks yet), then double-click one of the " +
            "dimension numbers in the view. A small Modify box opens with the value. Do not change it.",
            "If the Modify box is still open, click the red X in it (nothing changes). Then right-click the Annotations folder " +
            "in the tree and click Show Feature Dimensions again, to hide the dimensions.")
        {
            Timed = true,
            Prepare = "In the FeatureManager tree, right-click the Annotations folder (near the top of the tree) and click " +
                "Show Feature Dimensions: the model's dimensions appear in the view as numbers.",
            Question = "Between the beeps: did the Modify box open and stay open while the spike polled? Did anything change in it?",
        },
        new("rename",
            "Click the SolidWorks button in the taskbar, click one feature in the FeatureManager tree (for example " +
            "Boss-Extrude1), and press F2: its name turns into a small edit box. Do not type; leave it like that.",
            "If the name's edit box is still open, click in it and press Esc (the name stays as it was).")
        {
            Timed = true,
            Question = "Between the beeps: did the name stay an edit box while the spike polled, or did it close by itself?",
        },
        new("contextMenu",
            "Click the SolidWorks button in the taskbar, then right-click one face of the model: a menu opens. Do not click " +
            "anything in it; keep the mouse still.",
            "If the menu is still open, press Esc in SolidWorks to close it.")
        {
            Timed = true,
            Question = "Between the beeps: did the right-click menu stay open while the spike polled, or did it close by itself?",
        },
        new("floatPm",
            "Open a PropertyManager: in the FeatureManager tree, right-click a feature such as Boss-Extrude1 and click Edit " +
            "Feature. Then, at the top of the left pane, drag the PropertyManager's tab (the second small tab) out over the " +
            "model and let go, so the PropertyManager floats as its own window. Leave it floating and open. (If it will not " +
            "come loose, just say so in the line below.)",
            "First put the layout back as it was: drag the floating PropertyManager by its tab back onto the left pane (or " +
            "double-click its title bar) until it is docked there again. Then click the red X (Cancel) in it. If the " +
            "PropertyManager vanished instead, right-click the same feature and click Edit Feature again, dock the " +
            "PropertyManager on the left pane, then Cancel. SolidWorks remembers its layout for your own sessions."),
        new("floatTaskPane",
            "Open the Task Pane: click one of the small tab icons at the right edge of the SolidWorks window (the house icon, " +
            "SOLIDWORKS Resources, is fine). Then drag the Task Pane by its top bar into the middle of the screen and let go, " +
            "so it floats as its own window. Leave it there. (If it will not come loose, just say so.)",
            "Put it back: drag the Task Pane to the right edge of SolidWorks until it docks (or double-click its title bar), " +
            "then click in the model so it slides shut. SolidWorks remembers its layout for your own sessions."),
        new("floatToolbar",
            "Right-click an empty spot in the row of CommandManager tabs at the top (to the right of the last tab), point " +
            "to Toolbars, and click Standard Views. A small toolbar appears. If it sits at an edge, drag it by its dotted " +
            "end into the middle of the model, so it floats. Leave it there.",
            "Hide it again: right-click the same empty spot, point to Toolbars, and click Standard Views."),
        new("floatCommandManager",
            "Drag the CommandManager (the big row of buttons at the top, with the Features and Sketch tabs) by an empty spot " +
            "in its tab row, to the right of the last tab, down into the middle of the model, and let go, so it floats as " +
            "its own window. Leave it there. (If it will not come loose, just say so.)",
            "Put it back: double-click the floating CommandManager's title bar (or drag it back onto the top edge). SolidWorks " +
            "remembers its layout for your own sessions."),
        new("undockFm",
            "At the top of the left pane are small tabs; the first one (a tree icon) is the FeatureManager tree. Drag that tab " +
            "out over the model and let go, so the tree floats as its own window. Leave it there. (If it will not come " +
            "loose, just say so.)",
            "Put it back: drag the floating tree onto the left pane (or double-click its title bar). SolidWorks remembers its " +
            "layout for your own sessions."),
        new("lineWatch",
            "Click the SolidWorks button in the taskbar, then click once in the middle of the view to start a line. Keep the " +
            "mouse still over the view (do not click again) and watch the half-drawn line.",
            "Press Esc twice to drop the line, then exit the sketch with the exit icon at the top right of the view.")
        {
            Timed = true,
            Prepare = "Select Front Plane in the FeatureManager tree and click Sketch. Click the Line tool, but do not click in " +
                "the view yet.",
            Question = "Between the beeps, with the mouse still over the view: did the half-drawn line stay, vanish, or " +
                "flicker while the spike polled?",
        },
    ];

    /// <summary>The re-run P4-7 (--preset p47): (b) and (c) and (e) as polled states, then (a) the three hidden-open
    /// tests with the user watching SolidWorks, Measure twice.</summary>
    public static readonly IReadOnlyList<string> PresetP47States =
        ["extrudeClosed", "massProps", "modify", "rename", "contextMenu", "floatPm", "floatTaskPane", "floatToolbar",
         "floatCommandManager", "undockFm", "lineWatch"];

    public static readonly IReadOnlyList<string> PresetP47Disturb = ["sketchTool", "extrude", "measure", "measure"];

    /// <summary>P4-7 (d): the rule P4-1 (window list, GetRunningCommandInfo other than -3, an active sketch) in an
    /// assembly, with a part edited in context and the Mate PropertyManager, and in a drawing, with a sketch tool on the
    /// sheet and Smart Dimension. Polled only when asked for (--states or --preset p47d).</summary>
    public static readonly IReadOnlyList<UserState> AssemblyAndDrawing =
    [
        new("asmIdle",
            "The spike's test assembly is now the document in front in SolidWorks (its name, assembly.SLDASM, is in the " +
            "title bar at the top). Click an empty white area of the view, press Esc twice, and leave it like that, with " +
            "nothing selected.",
            "Nothing to undo: just press Enter.")
        { Document = TestDocument.Assembly },
        new("asmEditPart",
            "In the tree on the left, click the first part under the assembly (its name starts with \"part\", for example " +
            "part<1>) so it is highlighted. Then, at the top left, on the Assembly tab, click Edit Component. The part " +
            "turns blue and the rest of the assembly goes see-through (the title bar at the top may change too). Leave it " +
            "in that mode. (If you cannot find Edit Component: right-click the part in the tree and " +
            "click the small Edit Part icon at the top of the menu that opens.)",
            "Go back to the assembly: on the Assembly tab, click Edit Component again (the same button, top left). The " +
            "colours come back to normal.")
        { Document = TestDocument.Assembly },
        new("asmMate",
            "On the Assembly tab at the top, click Mate (the paper-clip icon). The Mate panel (PropertyManager) opens on the " +
            "left. Do not click anything in the view; leave the panel open.",
            "Click the red X (Cancel) at the top of the Mate panel on the left.")
        { Document = TestDocument.Assembly },
        new("drwIdle",
            "The spike's test drawing is now the document in front in SolidWorks (assembly.SLDDRW in the title bar; a sheet " +
            "with three views of the assembly). Click an empty white area of the sheet (away from the views), press Esc " +
            "twice, and leave it like that, with nothing selected.",
            "Nothing to undo: just press Enter.")
        { Document = TestDocument.Drawing },
        new("drwSketch",
            "Click the SolidWorks button in the taskbar, then click once on an empty white area of the sheet (away from the " +
            "views) to start a line. Keep the mouse still over the sheet (do not click again); the half-drawn line follows " +
            "the mouse.",
            "Click SolidWorks' title bar (the top strip with the file name, not the sheet), then press Esc twice to drop " +
            "the line. If a short line got drawn anyway, that is fine: nothing is saved.")
        {
            Document = TestDocument.Drawing,
            Timed = true,
            Prepare = "Click the Sketch tab at the top of SolidWorks (next to Annotation), then click Line. Do not click on " +
                "the sheet yet.",
            Question = "Between the beeps, with the mouse still over the sheet: did the half-drawn line stay, vanish, or " +
                "flicker while the spike polled?",
        },
        new("drwDimension",
            "Click the Annotation tab at the top of SolidWorks, then click Smart Dimension (the first big button on the " +
            "left). The mouse pointer gets a small dimension sign. Do not click on the sheet; leave the tool on.",
            "Click SolidWorks' title bar (the top strip with the file name, not the sheet), then press Esc twice to " +
            "put the tool away.")
        { Document = TestDocument.Drawing },
    ];

    /// <summary>P4-7 (d) (--preset p47d): the assembly states, then the drawing states; no hidden-open test.</summary>
    public static readonly IReadOnlyList<string> PresetP47dStates =
        ["asmIdle", "asmEditPart", "asmMate", "drwIdle", "drwSketch", "drwDimension"];

    /// <summary>Every state a --states list may name.</summary>
    public static IEnumerable<UserState> Known => All.Concat(ReRun).Concat(AssemblyAndDrawing);

    /// <summary>Where a hidden open mid-command is tried (SPEC/00: "with the user mid-command").</summary>
    public static readonly IReadOnlyList<string> Disturbed = ["sketchTool", "extrude", "measure"];

    public static UserState Named(string name) => Known.Single(s => s.Name == name);
}
