#!/usr/bin/env python3
r"""SPEC/11 S6 follow-ups, live: the assembly edit route and a part the assembly loads (#64), and the §6.4 loaded-part edit of a
part another open part is derived from.

Drives an installed test-instance bridge (tools/dev-install.ps1 -Instance <inst>) through its shim against a disposable
SolidWorks that spikes/Spike11.Safety started and holds with the s4a-export fixture (an assembly loading 8 parts hidden; derived
inserts block). Reuses the S4b runner's shim client and helpers. Writes every answer to evidence.jsonl in the run folder. Never
touches the production install or another SolidWorks.

  python3 tools/s11-route-gaps.py --ready 'C:\SwAgentBuild\routefix-spikes\runs\<run>\ready.json' --instance s11rf \
      --approval-helper 'C:\SwAgentBuild\routefix\tools\approve-dev-write.ps1' --runs 'C:\SwAgentBuild\routefix-runs'
"""

import argparse
import importlib.util
import json
from pathlib import Path
from subprocess import PIPE, Popen
from threading import Thread
from time import monotonic, sleep, strftime

_spec = importlib.util.spec_from_file_location("s4b", Path(__file__).with_name("s11-s4b-acceptance.py"))
s4b = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s4b)
Failed, Shim, ps, wsl, require, refusal, policy, waiver_rules = (s4b.Failed, s4b.Shim, s4b.ps, s4b.wsl, s4b.require, s4b.refusal,
                                                                  s4b.policy, s4b.waiver_rules)

# The edit an agent sent through the assembly route in the S6 acceptance (round 1 and 2): the component's model, reached through
# Component2.GetModelDoc2, changed and rebuilt.
ASSEMBLY_ROUTE_EDIT = r"""
var asm = (AssemblyDoc)ctx.Document!;
ModelDoc2? part = null;
foreach (var item in (object[])asm.GetComponents(true))
{
    var c = (Component2)item;
    if ((c.GetPathName() ?? "").EndsWith("\\" + ctx.Params.GetString("part"), StringComparison.OrdinalIgnoreCase)) { part = (ModelDoc2)c.GetModelDoc2(); break; }
}
var d = (Dimension)part!.Parameter("D1@Boss-Extrude1");
d.SetSystemValue3(ctx.Params.GetNumber("metres"), (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
part.EditRebuild3();
ctx.SetResult(d.SystemValue);
"""

# The §6.4 edit the S6 agents ended with: the part's own route, ctx.Document inside Kit.Batch.
PART_ROUTE_EDIT = r"""
var doc = ctx.Document!;
using (Kit.Batch(doc))
{
    var d = (Dimension)doc.Parameter("D1@Boss-Extrude1");
    d.SetSystemValue3(ctx.Params.GetNumber("metres"), (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
}
ctx.SetResult(((Dimension)doc.Parameter("D1@Boss-Extrude1")).SystemValue);
"""

STATE = ('var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]); '
         'ctx.SetResult(new { dirty = doc.GetSaveFlag(), visible = doc.Visible, stamp = doc.GetUpdateStamp() });')

# Review finding 1: a change the content read does not cover. The material of a part the assembly loads, set through its model.
MATERIAL_EDIT = r"""
var asm = (AssemblyDoc)ctx.Document!;
foreach (var item in (object[])asm.GetComponents(true))
{
    var c = (Component2)item;
    if ((c.GetPathName() ?? "").EndsWith("\\" + ctx.Params.GetString("part"), StringComparison.OrdinalIgnoreCase))
    {
        ((PartDoc)c.GetModelDoc2()).SetMaterialPropertyName2("", "SOLIDWORKS Materials", "Brass");
        break;
    }
}
ctx.SetResult("set");
"""

# Review finding 1: a document setting the content read does not cover (the unit system), set on a loaded part through its model.
UNITS_EDIT = r"""
var asm = (AssemblyDoc)ctx.Document!;
foreach (var item in (object[])asm.GetComponents(true))
{
    var c = (Component2)item;
    if ((c.GetPathName() ?? "").EndsWith("\\" + ctx.Params.GetString("part"), StringComparison.OrdinalIgnoreCase))
    {
        ((ModelDoc2)c.GetModelDoc2()).Extension.SetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0,
            (int)swUnitSystem_e.swUnitSystem_IPS);
        break;
    }
}
ctx.SetResult("set");
"""

# Third review, finding A: a part loaded read-only, made writable in place (spike 5 D4), then changed.
WRITABLE_UNITS_EDIT = r"""
var asm = (AssemblyDoc)ctx.Document!;
foreach (var item in (object[])asm.GetComponents(true))
{
    var c = (Component2)item;
    if ((c.GetPathName() ?? "").EndsWith("\\" + ctx.Params.GetString("part"), StringComparison.OrdinalIgnoreCase))
    {
        var model = (ModelDoc2)c.GetModelDoc2();
        if (!model.IsOpenedReadOnly() || model.SetReadOnlyState(false) != true || model.IsOpenedReadOnly())
            throw new InvalidOperationException("The part was not made writable.");
        model.Extension.SetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0, (int)swUnitSystem_e.swUnitSystem_IPS);
        break;
    }
}
ctx.SetResult("set");
"""

UNITS = ('var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]); '
         'ctx.SetResult(new { units = doc.Extension.GetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0), dirty = doc.GetSaveFlag() });')

MATERIAL = ('var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]); '
            'var name = ((PartDoc)doc).GetMaterialPropertyName2("", out var db); '
            'ctx.SetResult(new { material = name, dirty = doc.GetSaveFlag() });')

READ = ('var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]); '
        'var d = (Dimension)doc.Parameter("D1@Boss-Extrude1"); '
        'ctx.SetResult(new { mm = d.SystemValue * 1000, dirty = doc.GetSaveFlag(), visible = doc.Visible });')


class Run:
    def __init__(self, args):
        self.args = args
        self.ready = json.loads(Path(wsl(args.ready)).read_text(encoding="utf-8-sig"))
        self.pid, self.ticks = self.ready["pid"], self.ready["startTicks"]
        self.fixture = self.ready["fixture"]
        self.instance = args.instance
        local = ps("[Environment]::GetFolderPath('LocalApplicationData')")
        self.app = wsl(local + rf"\SwAgent-{self.instance}\app")
        self.data = local + rf"\SwAgentData-{self.instance}"
        self.shim = wsl(self.data + r"\bin\SwAgent.Shim.exe")
        self.folder = rf"{args.runs}\{strftime('%Y%m%d-%H%M%S')}-{args.label}"
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.helper = self.folder + r"\approve-dev-write.ps1"
        ps(f"Copy-Item -LiteralPath '{args.approval_helper}' -Destination '{self.helper}'")
        self.bridge = None
        self.client = None
        self.results = {}
        self.watching = True
        Thread(target=self.watch_memory_box, daemon=True).start()

    watch_memory_box = s4b.Run.watch_memory_box
    record = s4b.Run.record
    set_mode = s4b.Run.set_mode
    quit_bridge = s4b.Run.quit_bridge
    stop_bridge = s4b.Run.stop_bridge

    def start_bridge(self, mode):
        self.quit_bridge()
        self.bridge = Popen([self.app + "/SwAgent.Bridge.exe", "--instance", self.instance, "--test-commands",
                             "--test-approve-writes", "--sw-pid", str(self.pid), "--test-allow", f"{self.pid}@{self.ticks}"],
                            stdin=PIPE, cwd=self.app)
        sleep(2)
        self.client = Shim(self.shim, self.instance)
        deadline = monotonic() + 600
        while monotonic() < deadline:
            status = self.client.call("sw_status")
            if status.get("state") == "ready" and (status.get("solidWorks") or {}).get("pid") == self.pid:
                self.revision = status["solidWorks"].get("revision")
                self.record("bridge.attached", revision=self.revision, safetyMode=status.get("safetyMode"))
                return self.set_mode(mode)
            sleep(2)
        raise Failed("The bridge did not attach to the disposable SolidWorks.")

    def wait_change(self, payload, approve=None, timeout=900):
        deadline = monotonic() + timeout
        approved = False
        while payload.get("pending"):
            if monotonic() > deadline:
                raise Failed("The change did not finish: " + json.dumps(payload)[:2000])
            change = payload.get("changeId") or payload.get("id")
            if approve and not approved and payload.get("stage") == "confirming":
                action, destination = approve
                answer = ps(f"& '{self.helper}' -Instance {self.instance} -SolidWorksProcessId {self.pid} -SolidWorksStartTicks {self.ticks} "
                            f"-ChangeId {change} -Action '{action}' -Destination '{destination}' -AllowUnavailableInputDesktop -AsJson", timeout=120)
                self.record("approval", changeId=change, action=action, destination=destination, answer=answer)
                approved = True
            payload = self.client.call("sw_change", id=change, waitSeconds=5)
        return payload

    def snippet(self, label, approve=None, **arguments):
        arguments.setdefault("writeContract", "agent-v1")
        arguments.setdefault("recoveryPolicy", "agent-managed")
        result = self.client.call("sw_run_snippet", purpose=f"S6 follow-up: {label}.", **arguments)
        result = self.wait_change(result, approve=approve)
        self.record("snippet", label=label, result=result)
        return result

    def read(self, path, code=READ):
        """The part's D1 in mm, save flag and visibility (or a document's STATE), by an observed read (Auto only), then the mode put back."""
        mode = self.client.call("sw_status")["safetyMode"]["mode"]
        if mode != "auto":
            self.set_mode("auto")
        result = self.client.call("sw_run_snippet", code=code, effects="read-only", targets=[path], verification="observed",
                                  purpose="S6 follow-up runner: read the part.")
        while result.get("pending"):
            result = self.client.call("sw_change", id=result.get("id") or result.get("changeId"), waitSeconds=5)
        if mode != "auto":
            self.set_mode(mode)
        require(result.get("ok"), "The observed read failed", result)
        value = result.get("value")
        self.record("read", path=path, value=value)
        return value

    def close(self):
        self.watching = False
        try:
            self.stop_bridge()
        except Exception as error:  # noqa: BLE001 - cleanup reports and goes on
            self.record("cleanup.bridgeStopFailed", error=str(error))
        if not self.args.keep_fixture:
            Path(wsl(self.ready["release"])).write_text("released by the route-gaps runner", encoding="utf-8")
            self.record("fixture.released", release=self.ready["release"])
        self.evidence.close()


def case_of(result):
    error = result.get("error") or {}
    return dict(refusal(result), nextStep=error.get("nextStep"), ruleClass=error.get("ruleClass"), ok=result.get("ok"),
                outcome=result.get("outcome"), stage=result.get("stage"))


def run(r, expect_fixed):
    f = r.fixture
    holder, block, derived = f["holder"], f["block"], f["derived"]
    r.start_bridge("auto")
    r.results["revision"] = r.revision
    original = r.read(block)
    r.results["block_before"] = original
    r.results["holder_before"] = r.read(holder, STATE)
    r.results["derived_before"] = r.read(derived, STATE)

    # Guarded: the part's own route refuses the part the assembly loads (unchanged).
    r.set_mode("guarded")
    own = r.snippet("Guarded: the part's own live edit of the loaded part", code=PART_ROUTE_EDIT, effects="edits-open-document",
                    targets=[block], params=dict(metres=0.045))
    r.results["guarded_part_route"] = case = case_of(own)
    r.record("case", name="guarded_part_route", **case)
    require(case["ruleId"] == "scope.live-target-hidden", "The part's own route did not refuse as before", case)

    # #64: the assembly route reaches the part through Component2.GetModelDoc2.
    asm = r.snippet("Guarded: the assembly route changes a part the assembly loads", code=ASSEMBLY_ROUTE_EDIT, effects="edits-open-document",
                    targets=[holder], params=dict(part=Path(block.replace("\\", "/")).name, metres=0.045), approve=("Edit", holder))
    after = r.read(block)
    r.results["guarded_assembly_route"] = case = dict(case_of(asm), blockAfter=after, holderAfter=r.read(holder, STATE))
    r.record("case", name="guarded_assembly_route", **case)
    if expect_fixed:
        require(not case["ok"] and case["ruleId"] == "scope.assembly-edit-loaded-part" and case["overridable"] is True and case["nextStep"],
                "The assembly route did not refuse with the classified rule", case)
        require(abs(after["mm"] - original["mm"]) < 1e-6 and after["dirty"] == original["dirty"], "The part was not restored", case)

    # Auto: the assembly route still never keeps it; its next step names the part's own route.
    r.set_mode("auto")
    auto_asm = r.snippet("Auto: the assembly route changes a part the assembly loads", code=ASSEMBLY_ROUTE_EDIT, effects="edits-open-document",
                         targets=[holder], params=dict(part=Path(block.replace("\\", "/")).name, metres=0.046), approve=("Edit", holder))
    after_auto = r.read(block)
    r.results["auto_assembly_route"] = case = dict(case_of(auto_asm), blockAfter=after_auto)
    r.record("case", name="auto_assembly_route", **case)
    if expect_fixed:
        require(not case["ok"] and case["ruleId"] == "scope.assembly-edit-loaded-part" and case["overridable"] is False and
                case["reason"] == "no-relaxed-path" and "edits-open-document" in (case["nextStep"] or ""),
                "Auto's assembly-route refusal did not point to the part's own route", case)
        require(abs(after_auto["mm"] - original["mm"]) < 1e-6, "The part was not restored in Auto", case)

    # §6.4: the part's own route edits block in place; derived (an inserted part of block) updates with it.
    edit = r.snippet("Auto: the loaded-part edit of a part another part is derived from", code=PART_ROUTE_EDIT,
                     effects="edits-open-document", targets=[block], params=dict(metres=0.040))
    final = r.read(block)
    r.results["derived_after"] = r.read(derived, STATE)
    r.results["holder_after"] = r.read(holder, STATE)
    r.results["auto_loaded_part_edit"] = case = dict(
        case_of(edit), result=edit.get("result"), waivers=waiver_rules(edit), recoveryLevel=policy(edit).get("recoveryLevel"),
        dirtiedReferencing=edit.get("dirtiedReferencing"), referencingRebuilt=edit.get("referencingRebuilt"),
        verification=edit.get("verification"), diskBackup=edit.get("diskBackup"), blockAfter=final, changeId=edit.get("changeId"))
    r.record("case", name="auto_loaded_part_edit", **case)
    if expect_fixed:
        require(edit.get("ok") and abs(final["mm"] - 40) < 1e-6, "The loaded-part edit did not succeed", case)
        dirtied = [p.casefold() for p in case["dirtiedReferencing"] or []]
        require(derived.casefold() in dirtied and holder.casefold() in dirtied, "derived and the assembly were not listed as dirtiedReferencing", case)

    # Review finding 1: twin (clean, loaded hidden) gets a material through its model. The content read does not cover material, but
    # the part was clean and now has unsaved changes: refused, and reloaded from its saved file.
    twin = f["twin"]
    twin_before = r.read(twin, MATERIAL)
    r.set_mode("guarded")
    material = r.snippet("Guarded: the assembly route sets a loaded part's material", code=MATERIAL_EDIT, effects="edits-open-document",
                         targets=[holder], params=dict(part=Path(twin.replace("\\", "/")).name), approve=("Edit", holder))
    r.results["guarded_assembly_route_material"] = case = dict(case_of(material), twinBefore=twin_before, twinAfter=r.read(twin, MATERIAL))
    r.record("case", name="guarded_assembly_route_material", **case)
    if expect_fixed:
        require(not case["ok"] and case["code"] == "verify_failed" and case["ruleId"] == "scope.assembly-edit-loaded-part" and
                "Restored: 'twin.SLDPRT'" in (case["message"] or "") and case["twinAfter"] == twin_before,
                "The material change was not refused and reverted", case)

    # pin had unsaved changes before the edit (the fixture set its depth to 45 mm): no reload can bring back its state before the edit.
    # The snippet reaches component documents, so preflight planned a live copy of pin and the act took it before the snippet ran; the
    # refusal names pin as not restored and the copy. Run last: it leaves pin changed.
    pin = f["pin"]
    pin_before = r.read(pin)
    r.set_mode("guarded")
    dirty = r.snippet("Guarded: the assembly route changes a loaded part that had unsaved changes", code=ASSEMBLY_ROUTE_EDIT,
                      effects="edits-open-document", targets=[holder], params=dict(part=Path(pin.replace("\\", "/")).name, metres=0.047),
                      approve=("Edit", holder))
    r.results["guarded_assembly_route_dirty_part"] = case = dict(case_of(dirty), pinBefore=pin_before, pinAfter=r.read(pin))
    r.record("case", name="guarded_assembly_route_dirty_part", **case)
    if expect_fixed:
        require(not case["ok"] and case["ruleId"] == "scope.assembly-edit-loaded-part" and
                "Not restored: 'pin.SLDPRT' (it still holds the change" in (case["message"] or "") and "live copy" in (case["message"] or ""),
                "The dirty part was not reported as not restored with its copy", case)
        copies = [f for f in dirty.get("findings") or [] if f.get("kind") == "backupRetained" and "pin.SLDPRT" in (f.get("detail") or "")]
        require(copies, "No live copy of pin was taken before the snippet", case)


def run_standalone(r, expect_fixed):
    """C: a live edit of a visible part with only a part derived from it open in its own window, no assembly. Guarded edits it and
    leaves the derived part as it is (reported stale); Auto rebuilds the derived part under the waiver."""
    f = r.fixture
    block, derived = f["block"], f["derived"]
    r.start_bridge("auto")
    r.results["revision"] = r.revision
    before = r.results["block_before"] = r.read(block)
    derived_before = r.results["derived_before"] = r.read(derived, STATE)
    r.set_mode("guarded")
    # The fixture may hold an earlier run's edit already (40 mm): change it to a value it does not have.
    target_mm = 45 if abs(before["mm"] - 40) < 1e-6 else 40
    edit = r.snippet("Guarded: live edit of a visible part a derived part depends on", code=PART_ROUTE_EDIT, effects="edits-open-document",
                     targets=[block], params=dict(metres=target_mm / 1000))
    r.results["guarded_standalone_edit"] = case = dict(case_of(edit), result=edit.get("result"), dirtiedReferencing=edit.get("dirtiedReferencing"),
        referencingRebuilt=edit.get("referencingRebuilt"), staleReferencing=edit.get("staleReferencing"), undoNote=edit.get("undoNote"),
        warnings=edit.get("warnings"), blockAfter=r.read(block), derivedAfter=r.read(derived, STATE))
    r.record("case", name="guarded_standalone_edit", **case)
    if expect_fixed:
        require(edit.get("ok") and abs(case["blockAfter"]["mm"] - target_mm) < 1e-6 and not case["waivers"] and not case["referencingRebuilt"] and
                derived.casefold() in [p.casefold() for p in case["staleReferencing"] or []] and case["derivedAfter"] == derived_before and
                not case["dirtiedReferencing"] and not case["undoNote"] and any("not rebuilt" in w for w in case["warnings"] or []),
                "The Guarded standalone edit did not leave the derived part as it was, reported stale", case)
        r.set_mode("auto")
        target_mm = 40 if target_mm == 45 else 45
        auto = r.snippet("Auto: live edit of a visible part a derived part depends on", code=PART_ROUTE_EDIT, effects="edits-open-document",
                         targets=[block], params=dict(metres=target_mm / 1000))
        r.results["auto_standalone_edit"] = case = dict(case_of(auto), waivers=waiver_rules(auto), dirtiedReferencing=auto.get("dirtiedReferencing"),
            referencingRebuilt=auto.get("referencingRebuilt"), undoNote=auto.get("undoNote"), derivedAfter=r.read(derived, STATE))
        r.record("case", name="auto_standalone_edit", **case)
        require(auto.get("ok") and "proof.live-target-referenced" in case["waivers"] and
                derived.casefold() in [p.casefold() for p in case["referencingRebuilt"] or []], "Auto did not rebuild the derived part under the waiver", case)


def run_gaps(r, expect_fixed):
    """Review finding 9: the restore of a part open in its own window and loaded by two assemblies; then the §6.4 edit of it."""
    f = r.fixture
    holder, holder2, block, derived = f["holder"], f["holder2"], f["block"], f["derived"]
    r.start_bridge("auto")
    r.results["revision"] = r.revision
    original = r.read(block)
    r.results["block_before"] = original
    require(original["visible"], "The fixture did not open block in its own window", original)
    r.results["holder2_before"] = r.read(holder2, STATE)
    # --recheck (fourth review): only one units restore and the read-only-made-writable case.
    def want(name):
        return not r.args.recheck or name in ("guarded_assembly_route_units", "auto_assembly_route_read_only_made_writable")
    r.set_mode("guarded")
    asm = None if not want("guarded_assembly_route_visible") else r.snippet("Guarded: the assembly route changes a part open in its own window and loaded by two assemblies", code=ASSEMBLY_ROUTE_EDIT,
                    effects="edits-open-document", targets=[holder], params=dict(part=Path(block.replace("\\", "/")).name, metres=0.045),
                    approve=("Edit", holder))
    if asm is not None:
        r.results["guarded_assembly_route_visible"] = case = dict(case_of(asm), blockAfter=r.read(block), holder2After=r.read(holder2, STATE))
        r.record("case", name="guarded_assembly_route_visible", **case)
    if asm is not None and expect_fixed:
        require(not case["ok"] and case["ruleId"] == "scope.assembly-edit-loaded-part" and "Restored: 'block.SLDPRT'" in (case["message"] or "") and
                "holder2.SLDASM" in (case["message"] or "") and abs(case["blockAfter"]["mm"] - original["mm"]) < 1e-6 and not case["blockAfter"]["dirty"],
                "The visible part loaded by two assemblies was not restored and reported", case)
    # Third review: the unit system and the material of 'other' (clean, loaded hidden by holder). A unit-system change leaves the save
    # flag clear and the old content read the same; the settings read sees it. Each is refused and reloaded, in Guarded and in Auto.
    other = f["other"]
    other_name = Path(other.replace("\\", "/")).name
    units_before = r.read(other, UNITS)
    material_before = r.read(other, MATERIAL)
    for mode, label, code, reader, before in [
        ("guarded", "units", UNITS_EDIT, UNITS, units_before), ("auto", "units", UNITS_EDIT, UNITS, units_before),
        ("guarded", "material", MATERIAL_EDIT, MATERIAL, material_before), ("auto", "material", MATERIAL_EDIT, MATERIAL, material_before),
    ]:
        if not want(f"{mode}_assembly_route_{label}"):
            continue
        r.set_mode(mode)
        run = r.snippet(f"{mode.capitalize()}: the assembly route changes a loaded part's {label}", code=code, effects="edits-open-document",
                        targets=[holder], params=dict(part=other_name), approve=("Edit", holder))
        name = f"{mode}_assembly_route_{label}"
        r.results[name] = case = dict(case_of(run), otherBefore=before, otherAfter=r.read(other, reader))
        r.record("case", name=name, **case)
        if expect_fixed:
            require(not case["ok"] and case["code"] == "verify_failed" and case["ruleId"] == "scope.assembly-edit-loaded-part" and
                    f"Restored: '{other_name}'" in (case["message"] or "") and "undo history" in (case["message"] or "") and
                    case["otherAfter"] == before, f"The {label} change was not refused and reloaded in {mode}", case)
    # Third review, finding A: 'shared' was loaded read-only (a part from a shared folder) when the edit was planned, so SolidWorks did not
    # hold its file against other writers; the snippet makes it writable and changes its unit system. Refused, and not reloaded: the file
    # on disk may differ from the version loaded. Run after the other cases: it leaves 'shared' changed.
    shared = f["shared"]
    shared_before = r.read(shared, UNITS)
    r.set_mode("auto")
    ro = r.snippet("Auto: the assembly route makes a read-only loaded part writable and changes its unit system", code=WRITABLE_UNITS_EDIT,
                   effects="edits-open-document", targets=[holder], params=dict(part=Path(shared.replace("\\", "/")).name), approve=("Edit", holder))
    r.results["auto_assembly_route_read_only_made_writable"] = case = dict(case_of(ro), sharedBefore=shared_before, sharedAfter=r.read(shared, UNITS))
    r.record("case", name="auto_assembly_route_read_only_made_writable", **case)
    if expect_fixed:
        require(not case["ok"] and case["ruleId"] == "scope.assembly-edit-loaded-part" and
                "did not hold its saved file against other writers" in (case["message"] or "") and "Restored:" not in (case["message"] or "") and
                "refuses it too" not in (case["message"] or "") and case["sharedAfter"]["units"] != shared_before["units"], "The part made writable was reloaded or not reported", case)
    if r.args.recheck:
        return
    edit = r.snippet("Auto: the loaded-part edit of a part two assemblies load and a part is derived from", code=PART_ROUTE_EDIT,
                     effects="edits-open-document", targets=[block], params=dict(metres=0.040))
    r.results["auto_loaded_part_edit_two_holders"] = case = dict(case_of(edit), dirtiedReferencing=edit.get("dirtiedReferencing"),
        referencingRebuilt=edit.get("referencingRebuilt"), waivers=waiver_rules(edit), blockAfter=r.read(block))
    r.record("case", name="auto_loaded_part_edit_two_holders", **case)
    if expect_fixed:
        rebuilt = [p.casefold() for p in case["referencingRebuilt"] or []]
        require(edit.get("ok") and {derived.casefold(), holder.casefold(), holder2.casefold()} <= set(rebuilt) and
                rebuilt.index(derived.casefold()) < rebuilt.index(holder.casefold()), "The two-holder edit did not rebuild in dependency order", case)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ready", required=True, help="the spike's ready.json (Windows path)")
    parser.add_argument("--instance", required=True)
    parser.add_argument("--approval-helper", required=True)
    parser.add_argument("--runs", required=True, help="a Windows folder for the run's evidence")
    parser.add_argument("--label", default="route-gaps")
    parser.add_argument("--fixture", choices=["s4a", "standalone", "gaps"], default="s4a", help="the spike fixture the ready.json holds")
    parser.add_argument("--reproduce", action="store_true", help="record the cases without the fixed expectations (the bug reproduction)")
    parser.add_argument("--keep-fixture", action="store_true")
    parser.add_argument("--recheck", action="store_true", help="gaps only: one units restore and the read-only-made-writable case")
    args = parser.parse_args()
    r = Run(args)
    try:
        dict(s4a=run, standalone=run_standalone, gaps=run_gaps)[args.fixture](r, expect_fixed=not args.reproduce)
        r.record("summary", results=r.results, passed=True)
    except Failed as error:
        r.record("summary", results=r.results, passed=False, error=str(error))
        raise SystemExit(f"FAILED: {error}") from error
    finally:
        r.close()


if __name__ == "__main__":
    main()
