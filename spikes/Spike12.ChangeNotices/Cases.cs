namespace SwAgent.Spikes.Spike12;

/// <summary>
/// One tamper case. <paramref name="Victim"/> is the fixture document the change is aimed at (every open document is measured,
/// so what a change drags along is seen too); <paramref name="Active"/> activates the victim before the baseline, for the calls
/// that work on the active document only.
/// </summary>
public sealed record Case(string Id, string Group, string Victim, string Op, bool Active = false, bool Control = false)
{
    public static readonly IReadOnlyList<Case> All = Build();

    private static List<Case> Build()
    {
        var cases = new List<Case>();
        void Add(string group, string victim, string ops, bool active = false, bool control = false)
        {
            foreach (var op in ops.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                cases.Add(new($"{victim}.{op}", group, victim, op, active, control));
        }

        Add("control", "part", "ctl-nothing ctl-reads ctl-rebuild-target ctl-change-target ctl-save-target ctl-new-close", control: true);
        Add("control", "part", "ctl-activate", control: true);
        Add("control", "asm", "ctl-activate", control: true);
        Add("control", "drw", "ctl-activate", control: true);

        Add("properties", "part", "prop-add prop-change prop-delete cfgprop-add cfgprop-change cfgprop-delete");
        Add("rename", "part", "feat-rename dim-rename cfg-rename");
        Add("dimension", "part", "dim-value dim-value-rebuild dim-value-other-config");
        Add("configuration", "part", "cfg-add cfg-switch cfg-delete");
        Add("feature", "part", "feat-suppress feat-unsuppress feat-add rollback rebuild force-rebuild");
        Add("feature", "part", "feat-delete", active: true);
        Add("equation", "part", "eq-add eq-change eq-delete");
        Add("material", "part", "material");
        Add("sketch", "part", "sketch-edit sketch-edit-norebuild sketch-edit-open", active: true);
        Add("appearance", "part", "appearance-doc appearance-feature");
        Add("display", "part", "body-hide display-state-add units");
        Add("display", "part", "sketch-hide plane-hide display-mode", active: true);
        Add("selection", "part", "select select-clear");
        Add("lifecycle", "part", "undo save reload close-reopen");

        // The hidden document: loaded only as a component of the assembly.
        Add("hidden-component", "other", "prop-add prop-change feat-rename dim-value feat-suppress eq-add material appearance-doc cfg-add");

        Add("assembly", "asm", "prop-add prop-change prop-delete cfg-add cfg-switch feat-rename rebuild force-rebuild eq-add appearance-doc");
        Add("mates", "asm", "mate-suppress mate-value mate-value-rebuild mate-add mate-delete");
        Add("component", "asm", "comp-move comp-suppress comp-unsuppress comp-lightweight comp-hide comp-color comp-config comp-add comp-rename");
        Add("component", "asm", "comp-delete comp-replace comp-fix", active: true);
        Add("selection", "asm", "select-comp select-clear-comp");
        Add("lifecycle", "asm", "save reload close-reopen");

        Add("drawing", "drw", "prop-add prop-change prop-delete note-add note-change view-move view-scale view-display view-add sheet-add sheet-rename layer-add");
        Add("drawing", "drw", "view-delete select-view", active: true);
        Add("lifecycle", "drw", "save reload close-reopen");

        // A change made through another open document.
        Add("through-other", "asm", "incontext-suppress incontext-dim", active: true);
        Add("through-other", "asm", "component-model-prop component-model-dim");
        Add("through-other", "part", "propagate-dim propagate-suppress");
        Add("derived", "derived", "prop-add feat-rename rebuild");
        return cases;
    }
}

/// <summary>A change only a person can make: what the run asks for.</summary>
public sealed record HandStep(string Id, string Victim, string Ask)
{
    public static readonly IReadOnlyList<HandStep> All =
    [
        new("dim-dialog", "part", "part.SLDPRT: double-click Boss-Extrude1, double-click its depth, type a new value in the Modify box, press its green check (do NOT rebuild)."),
        new("prop-dialog", "part", "part.SLDPRT: File > Properties, change the value of P_doc, OK."),
        new("rename-tree", "part", "part.SLDPRT: slow double-click Boss-Extrude2 in the tree, type a new name, Enter."),
        new("suppress-menu", "part", "part.SLDPRT: right-click Boss-Extrude2 > Suppress."),
        new("ctrl-z", "part", "part.SLDPRT: rename a feature, then press Ctrl+Z."),
        new("click-select", "part", "part.SLDPRT: click one face of the model (change nothing else)."),
        new("sketch-open", "part", "part.SLDPRT: edit Sketch3, draw one line, and leave the sketch OPEN."),
        new("appearance-pane", "part", "part.SLDPRT: drag an appearance from the task pane onto the part."),
        new("material-menu", "part", "part.SLDPRT: right-click Material > pick any material."),
        new("equation-dialog", "part", "part.SLDPRT: Tools > Equations, change the value of gv, OK."),
        new("hide-menu", "part", "part.SLDPRT: right-click Sketch3 > Hide (or Show)."),
        new("rollback-drag", "part", "part.SLDPRT: drag the rollback bar above Boss-Extrude2."),
        new("cfg-doubleclick", "part", "part.SLDPRT: ConfigurationManager, double-click the other configuration."),
        new("comp-drag", "asm", "asm.SLDASM: drag the floating component (other) with the mouse."),
        new("comp-hide-menu", "asm", "asm.SLDASM: right-click a component > Hide components."),
        new("mate-edit", "asm", "asm.SLDASM: double-click the distance mate, change the value, accept (do NOT rebuild)."),
        new("view-drag", "drw", "drw.SLDDRW: drag the drawing view."),
        new("note-edit", "drw", "drw.SLDDRW: double-click the note, change its text, click outside."),
        new("property-page-open", "part", "part.SLDPRT: right-click Boss-Extrude1 > Edit Feature, change the depth, and leave the PropertyManager OPEN."),
    ];
}
