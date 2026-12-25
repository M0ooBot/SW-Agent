# Two minutes by hand with the flag held

This checks what only a person can see: whether SolidWorks still behaves while its "a command is in progress" flag is on.
Use a throwaway SolidWorks and a throwaway part, never real work.

**Set up.** Start SolidWorks, make a new part, sketch a rectangle and extrude it. Then, from WSL, in the repository:

    python3 tools/s12-reads-default-live-check.py 2026 --hand

That starts its own SolidWorks with a test part open, switches the flag on, waits while you work, and switches it off when you
press Enter. Work in the SolidWorks window it opened.

**With the flag on, do these and note anything odd:**

1. **Menus.** Click through Insert and Tools. Nothing that is normally clickable is greyed out.
2. **Start a sketch and leave it.** Click the Front plane, click Sketch, draw one line, then exit the sketch.
3. **Box select.** Drag a box across the model. The things inside it light up.
4. **Undo.** Press Ctrl+Z. The line or sketch goes away.
5. **Options.** Open Tools, Options. Close it with Cancel.

**Then press Enter** in the terminal, which switches the flag off, and repeat steps 1 to 4 quickly.

**What to report:** for each step, "same as usual" or what was different (greyed out, nothing happened, screen not redrawn,
needed a second click, froze). "Not sure" is a fine answer.
