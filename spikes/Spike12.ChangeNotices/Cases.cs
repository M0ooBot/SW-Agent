namespace SwAgent.Spikes.Spike12;

/// <summary>
/// One tamper case. <paramref name="Victim"/> is the fixture document the change is aimed at (every open document is measured,
/// so what a change drags along is seen too); <paramref name="Active"/> activates the victim before the baseline, for the calls
/// that work on the active document only. <paramref name="Changes"/> names the document the change is made to and read back
/// from, when that is not the victim.
/// </summary>
public sealed record Case(string Id, string Group, string Victim, string Op, bool Active = false, bool Control = false, string? Changes = null)
{
    public string Subject => Changes ?? Victim;

    /// <summary>Cases whose setup or reopening must not be followed by the save that makes documents clean.</summary>
    public static readonly IReadOnlySet<string> KeepsUnsaved = new HashSet<string>
    {
        "undo", "redo", "redo-after-save", "reload", "close-reopen", "save", "rebuild-on-activate", "rebuild-on-save",
    };

    /// <summary>Cases that save as their point, so a dirty run of them starts saved by design.</summary>
    public static bool EndsSaved(string id) => id.EndsWith(".save-undo", StringComparison.Ordinal) ||
        id.EndsWith(".hand-save-ctrl-z", StringComparison.Ordinal);

    /// <summary>
    /// The staged plan: <c>pilot</c> shows the harness sees a change at all, <c>decide</c> answers the question. Both on dirty
    /// documents; their controls are added by the run.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> Presets = new Dictionary<string, string[]>
    {
        ["pilot"] =
        [
            "part.prop-add", "asm.prop-add", "drw.prop-add", "derived.prop-add", "untitled.prop-add", "loose.prop-add",
            "other.dim-value", "vasm.virtual-prop-add",
        ],
        ["decide"] =
        [
            .. Ids("part", "prop-add prop-change prop-delete cfgprop-change feat-rename dim-rename dim-value eq-change modify-definition " +
                "save-undo dim-value-legacy prop-add-legacy prop-change-legacy prop-delete-legacy rebuild-on-activate"),
            .. Ids("other", "prop-add prop-change feat-rename dim-value modify-definition"),
            .. Ids("asm", "prop-add prop-change feat-rename mate-value component-model-prop component-model-dim incontext-dim"),
            .. Ids("drw", "prop-add prop-change"),
            .. Ids("derived", "prop-add feat-rename"),
            .. Ids("untitled", "prop-add feat-rename dim-value"),
            .. Ids("loose", "prop-add dim-value"),
            .. Ids("vasm", "virtual-prop-add virtual-dim"),
        ],
    };

    /// <summary><c>decide</c>'s cases on clean documents, with the changes that are saved again before the check.</summary>
    public static readonly string[] Transient =
    [
        "part.save-as", "part.rename-and-save", "part.dim-and-save", "part.prop-and-save", "part.save-close-reopen",
        "other.rename-and-save", "other.dim-and-save", "asm.rename-and-save", "drw.view-move",
        "part.redo", "part.redo-after-save", "part.multi", "part.multi-save", "asm.asm-multi",
        "part.real-reload", "readonly.real-reload", "part.macro-prop", "part.macro-dim", "part.macro-rename",
        "part.sk-point", "part.sk-line", "part.sk-rel-add", "part.sk-rel-delete", "part.sk-rel-add-edit", "part.sk-rel-delete-edit",
        "part.sk-point-edit", "part.sk-line-edit", "part.sk-translate", "part.sk-scale",
        "other.sk-point", "other.sk-line", "other.sk-rel-add", "other.sk-rel-delete",
    ];

    private static IEnumerable<string> Ids(string victim, string ops) => ops.Split(' ').Select(op => victim + "." + op);

    /// <summary>The no-change control to compare a case with.</summary>
    public string ControlId => Victim + (Active ? ".ctl-nothing-active" : ".ctl-nothing");

    public static readonly IReadOnlyList<Case> All = Build();

    private static List<Case> Build()
    {
        var cases = new List<Case>();
        void Add(string group, string victim, string ops, bool active = false, bool control = false, string? changes = null)
        {
            foreach (var op in ops.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                cases.Add(new($"{victim}.{op}", group, victim, op, active, control, changes));
        }

        Add("control", "part", "ctl-reads ctl-rebuild-target ctl-change-target ctl-save-target ctl-new-close", control: true);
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
        Add("through-other", "asm", "incontext-suppress incontext-dim", active: true, changes: "part");
        Add("through-other", "asm", "component-model-prop component-model-dim", changes: "other");
        Add("through-other", "part", "propagate-dim propagate-suppress");
        Add("derived", "derived", "prop-add feat-rename rebuild");

        Add("save-undo", "part", "save-undo");
        Add("window", "part", "window-close");
        Add("window", "other", "window-open");
        Add("definition", "part", "modify-definition");
        Add("definition", "other", "modify-definition");
        Add("older-calls", "part", "dim-value-legacy prop-add-legacy prop-change-legacy prop-delete-legacy material-legacy");
        Add("older-calls", "part", "feat-suppress-legacy feat-unsuppress-legacy", active: true);
        Add("older-calls", "asm", "comp-suppress-legacy", active: true);
        Add("auto-rebuild", "part", "rebuild-on-activate rebuild-on-save");
        Add("auto-rebuild", "other", "rebuild-on-activate rebuild-on-save");
        Add("untitled", "untitled", "prop-add feat-rename dim-value feat-suppress");
        Add("hidden-open", "loose", "prop-add feat-rename dim-value feat-suppress");
        Add("read-only", "readonly", "prop-add feat-rename dim-value feat-suppress reload");
        Add("lightweight", "asm", "comp-resolve");
        Add("lightweight", "lwasm", "resolve-all");
        Add("virtual", "vasm", "virtual-prop-add virtual-dim", changes: "virtual");
        Add("virtual", "vasm", "virtual-rename");
        Add("subassembly", "vasm", "sub-suppress");
        Add("subassembly", "sub", "prop-add feat-rename inner-suppress");
        Add("save-as", "part", "save-as");
        Add("save-as", "asm", "comp-rename-document", active: true, changes: "other");

        Add("transient", "part", "rename-and-save dim-and-save prop-and-save save-close-reopen");
        Add("transient", "other", "rename-and-save dim-and-save");
        Add("transient", "asm", "rename-and-save");
        // Redo acts on the active document only (inactive, it did nothing).
        Add("big", "bigasm", "big-suppress big-force", active: true);
        Add("derived-config", "part", "cfg-derived-add cfg-derived-delete cfg-derived-dim cfg-derived-prop cfg-parent-dim");
        Add("design-table", "part", "table-insert table-change table-delete");
        Add("mated", "mated", "mated-suppress-free mated-suppress-mated mated-move mated-angle mated-driver mated-force mated-close-cycle", active: true);
        Add("in-context", "mated", "follow3-prop", active: true, changes: "mfollow3");
        Add("in-context", "mated", "follow2-prop", active: true, changes: "mfollow2");
        Add("in-context", "mated", "follow-prop follow-rename follow-dim follow-suppress follow-incontext-dim", active: true,
            changes: "mfollow");
        Add("redo", "part", "redo redo-after-save", active: true);
        Add("real-reload", "part", "real-reload");
        Add("real-reload", "readonly", "real-reload");
        Add("in-process", "part", "macro-prop macro-dim macro-rename");
        Add("sketch", "part", "sk-point sk-line sk-rel-add sk-rel-delete sk-rel-add-edit sk-rel-delete-edit sk-point-edit sk-line-edit sk-translate sk-scale", active: true);
        // Windowless (loaded only as a component). No sketch is opened there.
        Add("sketch", "other", "sk-point sk-line sk-rel-add sk-rel-delete");
        Add("several", "part", "multi multi-save");
        Add("several", "asm", "asm-multi");

        // Every victim has a no-change control with the target active and one with itself active.
        foreach (var victim in cases.Select(c => c.Victim).Distinct().ToList())
        {
            cases.Add(new($"{victim}.ctl-nothing", "control", victim, "ctl-nothing", Control: true));
            cases.Add(new($"{victim}.ctl-nothing-active", "control", victim, "ctl-nothing", Active: true, Control: true));
        }
        return cases;
    }
}

/// <summary>A change only a person can make: what the run asks for.</summary>
public sealed record HandStep(string Id, string Victim, string Ask, string? First = null)
{
    public static readonly IReadOnlyList<HandStep> All =
    [
        new("dim-dialog", "part", "part.SLDPRT: double-click Boss-Extrude1, double-click its depth, type a new value in the Modify box, press its green check (do NOT rebuild)."),
        new("prop-dialog", "part", "part.SLDPRT: File > Properties, change the value of P_doc, OK."),
        new("rename-tree", "part", "part.SLDPRT: slow double-click Boss-Extrude2 in the tree, type a new name, Enter."),
        new("suppress-menu", "part", "part.SLDPRT: right-click Boss-Extrude2 > Suppress."),
        new("ctrl-z", "part", "part.SLDPRT: rename a feature, then press Ctrl+Z."),
        // What comes first is done before the notices are listened to: only the Ctrl+Z is the change.
        new("save-ctrl-z", "part", "part.SLDPRT: press Ctrl+Z once.",
            "part.SLDPRT: double-click Boss-Extrude1, change its depth in the Modify box, rebuild (Ctrl+B), then save (Ctrl+S)."),
        new("ctrl-y", "part", "part.SLDPRT: press Ctrl+Y once.",
            "part.SLDPRT: double-click Boss-Extrude1, change its depth in the Modify box, rebuild (Ctrl+B), save (Ctrl+S), then press Ctrl+Z."),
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
