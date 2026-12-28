"""Q5: what SW-Agent's own saves report in a session where one save was vetoed, through a test instance's bridge.

    python3 spikes/Spike16.SaveVeto/live.py --year 2026 --instance s16 --exe <built driver, Windows path>

Starts a disposable SolidWorks, has the driver build the parts, then runs each check in the clean session, puts the session in
the state (a vetoed Save3 of an undeclared part, that part closed, then SW-Agent's own live copy in the next job) and runs the
checks again. Ends with a person's save: the bridge stopped, the driver saving by the Save command with nothing subscribed.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import shutil
import signal
import subprocess
from time import monotonic

TOOLS = Path(__file__).resolve().parents[2] / "tools"
_spec = importlib.util.spec_from_file_location("drawing", TOOLS / "s12-drawing-live-check.py")
drawing = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(drawing)
s2, wsl = drawing.s2, drawing.wsl
_run = importlib.util.spec_from_file_location("spike16_run", Path(__file__).with_name("run.py"))
sessions = importlib.util.module_from_spec(_run)
_run.loader.exec_module(sessions)

OPEN = r'''
int errors = 0, warnings = 0;
var model = ctx.Sw.OpenDoc6(ctx.Params.GetString("path"), 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"Did not open ({errors}).");
if (ctx.Params.GetBool("change"))
{
    _ = model.Extension.get_CustomPropertyManager("").Add3("Unsaved", 30, Guid.NewGuid().ToString("N"), 1);
    model.SetSaveFlag();
}
ctx.SetResult(model.GetSaveFlag());
'''
SAVE3 = r'''
var model = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
int errors = 0, warnings = 0;
var saved = model.Save3(1, ref errors, ref warnings);
ctx.SetResult(new { saved, errors, unsaved = model.GetSaveFlag() });
'''
FLAG = 'ctx.SetResult(((ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"))).GetSaveFlag());'
CLOSE = 'ctx.Sw.CloseDoc(((ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"))).GetTitle()); ctx.SetResult(1);'
CLOSE_ALL = drawing.RESET
KIT_SAVE = 'Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]); ctx.SetResult(1);'
EDIT = r'''
var model = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
using (Kit.Batch(model))
    ((Dimension)model.Parameter("D1@Boss-Extrude1")).SystemValue += 0.001;
ctx.SetResult(1);
'''
EXPORT = ('Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), '
          'ctx.Params.GetString("fileName"))); ctx.SetResult(1);')
NEW = 'var made = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0); ctx.SetResult(made.GetTitle());'
FIRST_SAVE = ('Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("title"), Path.Combine(ctx.Params.GetFolder("output"), '
              'ctx.Params.GetString("fileName"))); ctx.SetResult(1);')


def brief(result):
    error = result.get("error") or {}
    documents = (result.get("report") or {}).get("documents") or {}
    findings = [f.get("kind") for f in result.get("findings") or []]
    return dict(ok=result.get("ok"), result=result.get("result"), code=error.get("code") or error.get("ruleId"),
                message=(error.get("message") or "")[:240], findings=findings,
                saved=len(documents.get("saved") or []), wroteCopies=len(documents.get("wroteCopies") or []),
                summary=((result.get("report") or {}).get("summary") or result.get("summary") or "")[:200])


class Session:
    def __init__(self, run, work):
        self.r, self.work, self.count, self.rows = run, work, 0, []

    def part(self):
        """A fresh copy of a saved fixture part."""
        self.count += 1
        leaf = f"live{self.count}.SLDPRT"
        shutil.copy2(wsl(self.work + r"\spare.SLDPRT"), wsl(self.work + "\\" + leaf))
        return self.work + "\\" + leaf

    def unrestricted(self, label, code, **arguments):
        return self.r.ok(label, code, **arguments)

    def checked(self, label, code, target, effects="edits-open-document", params=None, output=None):
        arguments = dict(code=code, purpose=f"Spike16: {label}.", effects=effects, params=params or {},
                         targets=[self.r.call("sw_describe_document", target=target)["documentRef"]],
                         writeContract="agent-v1", recoveryPolicy="agent-managed")
        if output:
            arguments["outputFolder"] = output
        return self.r.call("sw_run_snippet", timeout=600, **arguments)

    def empty_folder(self):
        self.count += 1
        folder = self.work + f"\\out{self.count}"
        Path(wsl(folder)).mkdir()
        return folder

    def note(self, phase, check, result, **more):
        row = dict(phase=phase, check=check, **brief(result), **more)
        self.rows.append(row)
        print("ROW " + json.dumps(row), flush=True)

    def open(self, path, change):
        self.unrestricted("open", OPEN, params=dict(path=path, change=change))

    def flag(self, path):
        return self.unrestricted("flag", FLAG, params=dict(path=path)).get("result")

    def checks(self, phase):
        steps = [("plain Save3 of a declared part", True, lambda p: self.r.snippet("save3", SAVE3, params=dict(path=p), targets=[p])),
                 ("Kit save, unrestricted", True, lambda p: self.r.snippet("kit save", KIT_SAVE, targets=[p])),
                 ("checked edit, no save", False, lambda p: self.checked("edit", EDIT, p, params=dict(path=p))),
                 ("checked STEP export", False, lambda p: self.checked("export", EXPORT, p, "writes-new-files",
                                                                       dict(fileName="part.step"), self.empty_folder()))]
        for name, change, act in steps:
            path = self.part()
            self.open(path, change)
            result = act(path)
            self.note(phase, name, result, unsavedAfter=self.flag(path), changeId=result.get("changeId"))
            self.unrestricted("close", CLOSE_ALL, params=dict(pid=self.r.sw[0]))
        # First save of a new part.
        title = self.unrestricted("new", NEW).get("result")
        self.count += 1
        leaf = f"first{self.count}.SLDPRT"
        folder = self.empty_folder()
        result = self.checked("first save", FIRST_SAVE, "doc:" + title, "writes-new-files", dict(title=title, fileName=leaf), folder)
        self.note(phase, "first save", result, unsavedAfter=self.flag(folder + "\\" + leaf) if result.get("ok") else None)
        self.unrestricted("close", CLOSE_ALL, params=dict(pid=self.r.sw[0]))

    def armed(self):
        path = self.part()
        self.open(path, True)
        result = self.r.snippet("probe", SAVE3, params=dict(path=path), targets=[path])
        self.unrestricted("close", CLOSE_ALL, params=dict(pid=self.r.sw[0]))
        return bool((result.get("result") or {}).get("unsaved"))

    def arm(self):
        """One vetoed save of an undeclared part, which is then closed: no save flag is touched by anything else."""
        path = self.part()
        self.open(path, True)
        result = self.r.snippet("veto", SAVE3, params=dict(path=path))
        self.note("arm", "vetoed save", result)
        self.unrestricted("close refused", CLOSE, params=dict(path=path))


def driver(args, run, work, steps, build):
    output = subprocess.run([wsl(args.exe), "--pid", str(run.sw[0]), "--work", work, "--steps", steps, "--build", build],
                            capture_output=True, text=True, timeout=900)
    rows = [json.loads(line) for line in output.stdout.splitlines() if line.startswith("{")]
    if output.returncode != 0:
        raise drawing.Failed(f"The driver failed: {(output.stdout + output.stderr)[-800:]}")
    return [row for row in rows if row.get("ev") == "probe"]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--year", choices=sorted(s2.SOLIDWORKS), default="2026")
    parser.add_argument("--instance", default="s16")
    parser.add_argument("--exe", required=True)
    args = parser.parse_args()
    signal.signal(signal.SIGTERM, lambda *_: (_ for _ in ()).throw(KeyboardInterrupt()))
    args.keep_solidworks = False
    run = drawing.Run(args)
    work = run.folder + r"\work"
    began, started = monotonic(), sessions.windows_now()
    try:
        run.start_solidworks()
        driver(args, run, work, "", "yes")
        run.start_bridge("auto")
        session = Session(run, work)
        session.checks("clean")
        # One veto does not always put the session in the state: repeat until a plain save shows it.
        for attempt in range(1, 7):
            session.arm()
            if session.armed():
                break
        print(f"ROW " + json.dumps(dict(phase="arm", check="attempts", attempts=attempt, armed=session.armed())), flush=True)
        session.checks("after a veto")
        session.unrestricted("close", CLOSE_ALL, params=dict(pid=run.sw[0]))
        run.stop_bridge()
        for row in driver(args, run, work, "user:spare.SLDPRT", "no"):
            print("ROW " + json.dumps(dict(phase="after a veto, bridge stopped", check="a person's Save command",
                                           unsavedAfter=row["unsaved"], written=row["written"], heard=row["heard"])), flush=True)
    finally:
        try:
            sessions.close(run, started)
        finally:
            print(f"FOLDER {run.folder} minutes={(monotonic() - began) / 60:.1f}", flush=True)


if __name__ == "__main__":
    main()
