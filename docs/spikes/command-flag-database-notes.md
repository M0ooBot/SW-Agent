# CommandInProgress is counted: corrections for SW-Macro-Database

SW-Macro-Database is another repository and is not changed from here. These are the texts to put in it.

**The fact** (SolidWorks 2026 and 2024, set and read from outside, 2026-12-25): `ISldWorks.CommandInProgress` is counted.
`True`, `True`, `False` reads `True`; a second `False` reads `False`; three `True` need three `False`. `False` while already
`False` does not go below zero. A `True` without its `False` stayed for 12 minutes idle and across worker process restarts.

## `entries/curves/08-rebuild-once-at-the-end.md`

Replace the code and usage under `## The pattern` with:

```python
def set_rebuild_suppressed(self, suppressed):
    """Hold the rebuild off while several curves are reloaded.

    SolidWorks counts this flag: every True needs its own False, and it reads
    True until the last one. Set it only while it reads False, give back exactly
    what you set, and never write back a value you read.
    """
    if suppressed:
        if not self._app.CommandInProgress:
            self._app.CommandInProgress = True
            self._held = True
    elif getattr(self, "_held", False):
        self._app.CommandInProgress = False
        self._held = False


def rebuild(self):
    """Rebuild the active document. Called once, after the last curve."""
    return bool(call(self._active(), "ForceRebuild3", False))
```

```python
sw.set_rebuild_suppressed(True)
try:
    for curve in curves:
        sw.reload_curve(curve.name, curve.path)
finally:
    sw.set_rebuild_suppressed(False)
sw.rebuild()
```

`set_rebuild_suppressed` is not re-entrant: call it once around the whole batch, not again inside it.

Add after that block:

> **The flag is counted, so do not treat it as a switch.** `old = app.CommandInProgress`, `app.CommandInProgress = True`, …,
> `app.CommandInProgress = old` leaves it on for good whenever `old` was `True`: both lines that write `True` count. Restart
> SolidWorks, or set `False` once for each `True` still counted, to clear it.
>
> **Inside SW-Agent, never set `CommandInProgress` yourself; use `using (Kit.Batch(...))`.**

Keep the section `## The \`finally\` is not optional`, and replace its first sentence with:

> **A `True` left behind stays.** The user's screen and menus may stop updating, nothing says why, and it outlives the script
> that set it.

## `API-LEDGER.md`, the `CommandInProgress` row

Replace the row with:

| Member | Purpose | Status |
|---|---|---|
| `CommandInProgress` | A speed hint for out-of-process callers around a batch; features made under it came out right after one rebuild. **Counted**: every `True` needs its own `False` and it reads `True` until the last one, also after the setting process ends. Set it only while it reads `False`, give back exactly that one in a `finally`, never write back a value read earlier. Under SW-Agent do not set it: use `Kit.Batch` | Verified, SW 2026 and 2024 (counting confirmed 2026-12-25) |

## `entries/sketches/04-dimensions.md`, the value dialog

A separate correction, for user options. Replace the paragraph that starts "**Turn off the value dialog first.**" with:

> **Turn off the value dialog first, and give the user's setting back.** `swInputDimValOnCreate` ("Input dimension value",
> Tools > Options > System Options > General) is the user's own option, kept in the registry for each SolidWorks version.
> With it on, `AddDimension2` opens a modal box that blocks every COM call. Inside SW-Agent, declare
> `params.preferences: ["swInputDimValOnCreate"]` and add the dimensions inside
> `Kit.Prefs.With(swUserPreferenceToggle_e.swInputDimValOnCreate, false, () => { ... });`, which restores it, also after a
> crash. Never call `SetUserPreferenceToggle` for this inside SW-Agent. Outside SW-Agent, read the value first and set it
> back in a `finally`; a process or SolidWorks that dies between the two can leave it off.
