"""Opt-in installed checks for one fresh, pinned Spike09 Drive assembly per invocation."""

from hashlib import sha256
import json
from math import atan2, isclose, pi, remainder
import re
from pathlib import Path


CASES = (
    "clean", "dirty", "moved", "preserve-refused", "preserve-allowed",
    "scope", "scope-preserve", "scope-left-mate", "scope-left-motion", "scope-throws",
    "whole-left-mate", "cleanup-altered", "busy", "unprotected",
)

FRONT = '"Front Plane"'
TOP = '"Top Plane"'
KEEP = "X3MatrixKeep"
ANGLE = "X3MatrixAngle"
UNSAVED = "X3MatrixUnsaved"
NEW = "X3MatrixNew"
NEIGHBOUR = "X3MatrixNeighbour"
RENAMED_PLANE = "X3MatrixRenamedPlane"
EDIT_COMPONENT_COMMANDS = {119: "swCommands_EditComponent", 868: "swCommands_Edit_Incontext",
                           965: "swCommands_Edit_Part"}
INSERT_FRONT = "X3MatrixInsertedFront"
INSERT_SECOND = "X3MatrixSecondMate"

READ_FIXTURE = r"""
var asm = (AssemblyDoc)doc;
var group = (Feature)doc.FirstFeature();
while (group != null && group.GetTypeName2() != "MateGroup") group = (Feature)group.GetNextFeature();
var mateGroup = group ?? throw new InvalidOperationException("The disposable assembly has no mate group.");
Feature[] Mates()
{
    var list = new List<Feature>();
    for (var item = (Feature?)mateGroup.GetFirstSubFeature(); item != null; item = (Feature?)item.GetNextSubFeature())
        list.Add(item);
    return list.ToArray();
}
Feature Plane(string name) => (Feature)asm.FeatureByName(name);
Feature OccurrencePlane(string component, string name) =>
    (Feature)asm.GetComponentByName(component).FeatureByName(name);
double[] Dimensions(Feature feature)
{
    var values = new List<double>();
    for (var display = feature.GetFirstDisplayDimension() as DisplayDimension; display != null;
         display = feature.GetNextDisplayDimension(display) as DisplayDimension)
        values.Add(display.GetDimension2(0).SystemValue);
    return values.ToArray();
}
"""

FIXTURE = "var doc = ctx.Document!;\n" + READ_FIXTURE + r"""
void Healthy(Feature feature)
{
    if (feature.GetErrorCode2(out bool warning) != 0 || warning || feature.IsSuppressed())
        throw new InvalidOperationException($"Unhealthy fixture mate {feature.Name}.");
}
Feature Mate(string name, Feature left, Feature right, bool angle = false, double radians = 0, double? distance = null)
{
    var before = Mates().Select(mate => mate.Name).ToHashSet();
    doc.ClearSelection2(true);
    try
    {
        if (before.Contains(name) || !left.Select2(false, 1) || !right.Select2(true, 1))
            throw new InvalidOperationException($"Fixture mate {name} is ambiguous or its endpoints could not be selected.");
        var type = angle ? swMateType_e.swMateANGLE :
            distance.HasValue ? swMateType_e.swMateDISTANCE : swMateType_e.swMateCOINCIDENT;
        var align = angle ? swMateAlign_e.swMateAlignALIGNED : swMateAlign_e.swMateAlignCLOSEST;
        var mate = asm.AddMate5((int)type, (int)align, false,
            distance ?? 0, distance ?? 0, distance ?? 0, 0, 0, radians, radians, radians, false, false, 0, out int status);
        if (mate == null || status != (int)swAddMateError_e.swAddMateError_NoError)
            throw new InvalidOperationException($"Fixture mate {name} was refused ({status}).");
        var feature = Mates().Single(item => !before.Contains(item.Name));
        feature.Name = name;
        if (feature.Name != name)
            throw new InvalidOperationException($"SolidWorks did not name the fixture mate {name}.");
        Healthy(feature);
        return feature;
    }
    finally { doc.ClearSelection2(true); }
}
void RemoveMate(Feature feature)
{
    doc.ClearSelection2(true);
    try
    {
        if (!feature.Select2(false, 0) || !doc.Extension.DeleteSelection2(0))
            throw new InvalidOperationException($"Could not remove temporary mate {feature.Name}.");
    }
    finally { doc.ClearSelection2(true); }
}
void Rebuild()
{
    if (!doc.EditRebuild3()) throw new InvalidOperationException("The fixture did not rebuild.");
}
"""

SNAPSHOT = r"""
var equations = doc.GetEquationMgr();
ctx.SetResult(new {
    planes = new[] { "Front Plane", "Right Plane", "Top Plane", "X3MatrixRenamedPlane" }
        .Where(name => Plane(name)?.GetTypeName2() == "RefPlane").ToArray(),
    mates = Mates().OrderBy(mate => mate.Name).Select(mate => new {
        name = mate.Name, type = mate.GetTypeName2(), error = mate.GetErrorCode2(out bool warning),
        warning, suppressed = mate.IsSuppressed(), dimensions = Dimensions(mate),
    }).ToArray(),
    equations = Enumerable.Range(0, equations.GetCount()).Select(index => new {
        text = equations.Equation[index], value = equations.Value[index], global = equations.GlobalVariable[index],
    }).ToArray(),
});
"""

READ_OCCURRENCES = r"""
var rawComponents = (object[])asm.GetComponents(false);
if (rawComponents.Length != asm.GetComponentCount(false))
    throw new InvalidOperationException("The read did not return the full assembly occurrence inventory.");
var occurrences = rawComponents.Cast<Component2>().Select(component =>
{
    var path = component.GetPathName();
    if (component.GetModelDoc2() is not ModelDoc2 child ||
        !String.Equals(child.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException($"Unresolved occurrence {component.Name2}.");
    var transform = (double[])component.Transform2.ArrayData;
    if (transform.Length != 16 || transform.Any(value => !double.IsFinite(value)))
        throw new InvalidOperationException($"Incomplete transform for {component.Name2}.");
    return new {
        name = component.Name2, path, configuration = component.ReferencedConfiguration, transform,
        suppression = component.GetSuppression2(), @fixed = component.IsFixed(), @virtual = component.IsVirtual,
        documentDirty = child.GetSaveFlag(),
    };
}).ToArray();
var modelPath = doc.GetPathName();
var configuration = ((Configuration)doc.GetActiveConfiguration()).Name;
"""

ANGLE_DEPENDENTS = r"""
var angle = Mates().Single(mate => mate.Name == "X3MatrixAngle");
var raw = angle.GetChildren();
var dependents = raw is null ? Array.Empty<Feature>() : ((object[])raw).Cast<Feature>().ToArray();
if (dependents.Length != angle.IGetChildCount())
    throw new InvalidOperationException("The angle mate's native dependents could not be checked.");
var angleDependents = dependents.Select(feature => feature.Name).OrderBy(name => name).ToArray();
"""

DRIVE = r"""
var angle = Mate("X3MatrixAngle", Plane("Top Plane"), OccurrencePlane("Drive-1", "Top Plane"), true, Math.PI / 6);
var dim = ((DisplayDimension)angle.GetFirstDisplayDimension()).GetDimension2(0);
var full = dim.FullName;
var name = full[..full.LastIndexOf('@')];
var manager = doc.GetEquationMgr();
int global = manager.Add2(-1, "\"X3MatrixGlobal\" = 30deg", true);
int link = manager.Add2(-1, $"\"{name}\" = \"X3MatrixGlobal\"", true);
if (global < 0 || link < 0) throw new InvalidOperationException("Fixture drive equations were refused.");
void Step(int degrees)
{
    manager.Equation[global] = $"\"X3MatrixGlobal\" = {degrees}deg";
    manager.EvaluateAll();
    Rebuild();
    Healthy(angle);
    if (Math.Abs(dim.SystemValue - degrees * Math.PI / 180) > 1e-9)
        throw new InvalidOperationException($"The fixture drive did not reach {degrees} degrees.");
}
Step(60);
"""

INSERT = r"""
var path = ctx.Params.GetFiles("targets").Skip(1).Single();
var inserted = asm.AddComponent5(path, 0, "", false, "", 0.12, 0, 0);
if (inserted == null || inserted.IsFixed() || !String.Equals(inserted.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("The disposable saved occurrence did not insert as a floating part.");
var front = Mate("X3MatrixInsertedFront", Plane("Front Plane"), OccurrencePlane(inserted.Name2, "Front Plane"));
var second = MATRIX_SECOND_MATE;
Rebuild();
Healthy(front);
Healthy(second);
ctx.SetResult(inserted.Name2);
"""

ALTER_DISTANCE = r"""
var changed = Mates().Single(mate => mate.Name == "X3MatrixSecondMate");
var distance = ((DisplayDimension)changed.GetFirstDisplayDimension()).GetDimension2(0);
if (Math.Abs(distance.SystemValue - .01) > 1e-9 || distance.SetSystemValue3(.02,
        (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null) != 0)
    throw new InvalidOperationException("Could not alter the original fixture mate distance.");
Rebuild();
Healthy(changed);
if (Math.Abs(distance.SystemValue - .02) > 1e-9)
    throw new InvalidOperationException("The edited fixture mate did not retain its new distance.");
ctx.SetResult(distance.SystemValue);
"""


def mate_call(name, component, plane, assembly_plane=None):
    return f'Mate("{name}", Plane({assembly_plane or plane}), OccurrencePlane("{component}", {plane}));'


def names(items):
    return {item["name"] for item in items}


def keyed(items):
    return {item["name"]: item for item in items}


def delta(left, right):
    return max(abs(a - b) for a, b in zip(left, right, strict=True))


def run_case(args, report, write, cleanup, tool, windows, require):
    """Run after exact process and inventory checks by the launcher."""
    case = report["matrixCase"] = args.matrix
    empty = {"components": [], "mates": []}
    no_change = {"components": [], "mates": [], "equations": False, "features": None, "configurations": False}

    def record(reply):
        path = Path(report["dataRoot"]) / "changes" / f'{reply["changeId"]}.json'
        return json.loads(path.read_text(encoding="utf-8"))

    def no_tray(reply):
        require(all(item["stage"] != "confirming" for item in record(reply)["stages"]), reply)

    def ok(reply):
        require(reply.get("ok") and reply["actDispatched"], reply)
        no_tray(reply)
        return reply

    def failed(reply, code="verify_failed", dispatched=True):
        require(not reply.get("ok") and reply.get("actDispatched", False) is dispatched
                and reply.get("error", {}).get("code") == code, reply)
        if dispatched:
            no_tray(reply)
        return reply

    def unchanged(reply):
        require(reply["changed"] == no_change and reply["removed"] == empty, reply)

    def observe(label):
        state = ok(write(label, FIXTURE + SNAPSHOT, expectNoNetChange=True))
        unchanged(state)
        require(state["created"] == empty and not state["moved"] and not state["returned"], state)
        return state

    def read_assembly(label, prior, *, check_angle_dependents=False):
        target = windows(args.assembly)
        code = r"""
var target = ctx.Params.GetFiles("targets").Single();
if (ctx.Sw.GetOpenDocumentByName(target) is not ModelDoc2 doc || doc is not AssemblyDoc ||
    !doc.Visible || !String.Equals(doc.GetPathName(), target, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("The verified read did not find the exact live disposable assembly.");
""" + READ_FIXTURE + READ_OCCURRENCES
        fields = "    modelPath, configuration, occurrences,\n"
        if check_angle_dependents:
            code += ANGLE_DEPENDENTS
            fields += "    angleDependents,\n"
        code += SNAPSHOT.replace("    planes =", fields + "    planes =", 1)
        reply = report[label] = tool("sw_run_snippet", code=code, purpose=label, effects="read-only", targets=[target])
        require(reply.get("ok") and not reply.get("truncated"), reply)
        value = reply["value"]
        require(value["modelPath"].casefold() == target.casefold()
                and value["configuration"] == prior["document"]["configuration"], reply)
        occurrences = value["occurrences"]
        expected = keyed(prior["occurrences"])
        require(len(occurrences) == len(expected) and names(occurrences) == expected.keys(), reply)
        for occurrence in occurrences:
            old = expected[occurrence["name"]]
            require(occurrence["path"].casefold() == old["path"].casefold()
                    and occurrence["configuration"] == old["configuration"], occurrence)
        document = report[label + "Document"] = tool("sw_describe_document", target=target)
        require(document.get("ok") and document["documentRef"] == prior["document"]["documentRef"]
                and document["path"].casefold() == target.casefold()
                and document["configuration"] == value["configuration"], document)
        return {"result": value, "occurrences": occurrences}

    def evidence(reply, kind):
        records = [json.loads(item["detail"]) for item in reply["findings"] if item["kind"] == kind]
        require(len(records) == 1, reply)
        return records[0]

    def checkpoint(reply, prior):
        copy_root = (Path(report["dataRoot"]) / "backups" / reply["changeId"]).resolve()
        findings = [item for item in reply["findings"] if item["kind"] == "checkpointRetained"]
        require(len(findings) == 1, reply)
        retained = findings[0]
        checkpoint_id = retained["detail"]
        require(re.fullmatch(r"checkpoint-[0-9a-f]{32}", checkpoint_id), retained)
        path = copy_root / checkpoint_id / f"{checkpoint_id}.sldasm"
        require(path.resolve().is_relative_to(copy_root)
                and windows(path).casefold() == retained["path"].casefold(), retained)
        copy = json.loads(path.with_name("checkpoint.json").read_text(encoding="utf-8"))
        if reply.get("ok"):
            require(reply["checkpoint"] == copy, reply)
        report.setdefault("checkedCopies", {})[reply["changeId"]] = copy
        require(copy["document"] == prior["document"] and copy["recoveryGuarantee"] == "manual-assembly-copy"
                and copy["liveContentSha256"]
                and any("matched the reopened copy" in note for note in copy["verifiedChecks"])
                and any("original dependency paths" in note for note in copy["observationGaps"]), copy)
        require(sha256(path.read_bytes()).hexdigest().casefold() == copy["sha256"].casefold(), copy)

    def same_survivors(before, after, keep=None):
        prev = keyed(before["occurrences"])
        next_ = keyed(after["occurrences"])
        if keep is not None:
            prev = {name: item for name, item in prev.items() if name in keep}
            next_ = {name: item for name, item in next_.items() if name in keep}
        require(prev.keys() == next_.keys(), [prev, next_])
        for name, item in prev.items():
            other = next_[name]
            require(delta(item["transform"], other["transform"]) <= 1e-9
                    and {k: v for k, v in item.items() if k not in ("identity", "transform")}
                    == {k: v for k, v in other.items() if k not in ("identity", "transform")}, [item, other])

    def same_rest(before, after, expected_mates):
        prev, next_ = before["result"], after["result"]
        require(prev["equations"] == next_["equations"] and prev["planes"] == next_["planes"], next_)
        before_mates, after_mates = keyed(prev["mates"]), keyed(next_["mates"])
        require(after_mates.keys() == expected_mates and
                all(after_mates[name] == mate for name, mate in before_mates.items()), next_)
        require(all(mate["error"] == 0 and not mate["warning"] and not mate["suppressed"]
                    for mate in after_mates.values()), next_)

    def assert_motions(motions, prior=None, after=None, *, minimum_delta=1e-5):
        expected = {"Drive-1", "Drive-2", "Follower-1"}
        require(len(motions) == len(expected) and {motion["before"]["name"] for motion in motions} == expected, motions)
        for motion in motions:
            old, new = motion["before"], motion["after"]
            require(old["name"] == new["name"] and old["identity"] == new["identity"]
                    and len(old["transform"]) == len(new["transform"]) == 16
                    and delta(old["transform"], new["transform"]) > minimum_delta, motion)
            if prior is not None:
                require(delta(keyed(prior["occurrences"])[old["name"]]["transform"], old["transform"]) <= 1e-9, motion)
            if after is not None:
                require(delta(keyed(after["occurrences"])[new["name"]]["transform"], new["transform"]) <= 1e-9, motion)

    if case == "busy":
        # The spike enters and verifies the exact assembly edit target on its STA before ready.
        witness = report["fixtureReady"]["witness"]
        command = witness["runningCommand"]
        require(witness["target"] == "Follower-1" and (command == -3 or command in EDIT_COMPONENT_COMMANDS), witness)
        reply = write("rejectInContextEdit", r'throw new InvalidOperationException("Unexpected act dispatch.");')
        failed(reply, code="user_busy", dispatched=False)
        message = reply["error"]["message"]
        if command == -3:
            require(message.endswith("component 'Follower-1' edited in context"), reply)
        else:
            name = EDIT_COMPONENT_COMMANDS[command]
            require(message.endswith(f"({name}, {command})") or message.endswith(f"{name} ({command})"), reply)
        return

    initial = observe("matrixInitial")
    initial_mates = names(initial["result"]["mates"])
    if case == "unprotected":
        folder = args.assembly.resolve().parent
        child_path = windows(folder / "Follower.SLDPRT")
        def describe():
            child = tool("sw_describe_document", target=child_path)
            require(child.get("ok") and child["dirty"] is True, child)
            return {key: child[key] for key in ("documentRef", "path", "stamp", "dirty", "configuration")}

        before = report["dirtyChildBefore"] = describe()
        witness = report["fixtureReady"]["witness"]
        require(witness["target"].casefold() == child_path.casefold() and witness["stamp"] == before["stamp"]
                and witness["dirty"] is True and "ProfileFeature:X3QualificationUnsavedChild" in witness["features"], witness)
        require(initial["unprotected"] == ["Follower-1"], initial)
        reply = ok(write("renamePlaneBesideUnsavedChild", FIXTURE + r"""
Plane("Right Plane").Name = "X3MatrixRenamedPlane";
var child = (PartDoc)asm.GetComponentByName("Follower-1").GetModelDoc2();
var marker = (Feature)child.FeatureByName("X3QualificationUnsavedChild");
if (marker is null || marker.GetTypeName2() != "ProfileFeature")
    throw new InvalidOperationException("The known unsaved child sketch is missing.");
var sketch = (Sketch)marker.GetSpecificFeature2();
var circle = ((object[])sketch.GetSketchSegments()).OfType<SketchArc>().Single();
ctx.SetResult(new { sketch = marker.Name, radius = circle.GetRadius() });
"""))
        require(reply["created"] == reply["removed"] == empty and not reply["moved"] and not reply["returned"]
                and reply["changed"]["features"] is not None
                and reply["result"]["sketch"] == "X3QualificationUnsavedChild"
                and isclose(reply["result"]["radius"], .01, rel_tol=0, abs_tol=1e-9), reply)
        checkpoint(reply, initial)
        require("loaded child geometry and unsaved component state are outside the checkpoint" in
                reply["checkpoint"]["observationGaps"], reply)
        live = observe("afterUnprotectedEdit")
        require(set(live["result"]["planes"]) ==
                (set(initial["result"]["planes"]) - {"Right Plane"}) | {RENAMED_PLANE}, live)
        require(live["result"]["mates"] == initial["result"]["mates"]
                and live["result"]["equations"] == initial["result"]["equations"], live)
        same_survivors(initial, live)
        plan = record(reply)
        report["unprotectedPreflight"] = plan["approval"]["plan"]["evidence"]["unprotected"]
        require(report["unprotectedPreflight"] == reply["unprotected"] == ["Follower-1"], reply)
        report["dirtyChildAfter"] = describe()
        require(report["dirtyChildAfter"] == before, before)
        return

    require(initial["document"]["dirty"] is False, initial)
    if case in ("clean", "dirty", "cleanup-altered"):
        base = initial
        if case == "dirty":
            ok(write("stageDirtyAssembly", FIXTURE + mate_call(UNSAVED, "Follower-1", FRONT) +
                     '\nPlane("Right Plane").Name = "X3MatrixRenamedPlane";\nRebuild();'))
            base = observe("dirtyAssemblyBeforeInsert")
            require(base["document"]["dirty"] is True and UNSAVED in names(base["result"]["mates"])
                    and "X3MatrixRenamedPlane" in base["result"]["planes"], base)
        path = windows(args.assembly.resolve().parent / "Follower.SLDPRT")
        second = f'Mate("{INSERT_SECOND}", Plane({TOP}), OccurrencePlane(inserted.Name2, {TOP}))'
        if case == "cleanup-altered":
            second = f'Mate("{INSERT_SECOND}", Plane({FRONT}), OccurrencePlane("Follower-1", {FRONT}), distance: .01)'
        insert = INSERT.replace("MATRIX_SECOND_MATE", second)
        reply = ok(write("insertSavedOccurrenceWithTwoMates", FIXTURE + insert, extra_targets=[path]))
        checkpoint(reply, base)
        unchanged(reply)
        inserted = reply["result"]
        created = reply["created"]
        require(names(created["components"]) == {inserted} and len(created["components"]) == 1
                and created["components"][0]["path"].casefold() == path.casefold()
                and names(created["mates"]) == {INSERT_FRONT, INSERT_SECOND} and len(created["mates"]) == 2
                and not reply["returned"], reply)
        inserted_mates = keyed(created["mates"])
        for mate, expected in [(INSERT_FRONT, inserted),
                               (INSERT_SECOND, "Follower-1" if case == "cleanup-altered" else inserted)]:
            require({end["component"] for end in inserted_mates[mate]["endpoints"] if end["component"]} == {expected},
                    inserted_mates[mate])
        if case == "cleanup-altered":
            require({item["before"]["name"] for item in reply["moved"]} <= {"Follower-1"}, reply)
        else:
            require(not reply["moved"], reply)
        live = observe("afterInsert")
        same_rest(base, live, names(base["result"]["mates"]) | {INSERT_FRONT, INSERT_SECOND})
        if case == "cleanup-altered":
            require(names(live["occurrences"]) == names(base["occurrences"]) | {inserted}, live)
            # User-side changes are staged by a second guarded write on the same disposable target.
            neighbour = sorted(initial_mates)[0]
            edit = ok(write("stageRenamedNewAndAlteredBindings", FIXTURE +
                     f'\nMates().Single(mate => mate.Name == "{neighbour}").Name = "{NEIGHBOUR}";\n' +
                     f'\nMate("{NEW}", Plane({TOP}), OccurrencePlane("Drive-1", {TOP}), true, Math.PI / 6);\n' +
                     ALTER_DISTANCE))
            changes = edit["changed"]["mates"]
            require(len(changes) == 2 and any(change["before"]["name"] == INSERT_SECOND
                    and change["after"]["name"] == INSERT_SECOND
                    and change["before"]["dimensions"] != change["after"]["dimensions"] for change in changes), edit)
            altered = observe("beforePartialCleanup")
            result = cleanup("partialCleanup", reply, [INSERT_FRONT, inserted], retained=[INSERT_SECOND])
            require([artifact["disposition"] for artifact in result["artifacts"]] == ["partial"], result)
            final = observe("afterPartialCleanup")
            require(names(final["occurrences"]) == names(altered["occurrences"]) - {inserted}, final)
            same_survivors(altered, final, names(final["occurrences"]))
            require(final["result"]["planes"] == altered["result"]["planes"]
                    and final["result"]["equations"] == altered["result"]["equations"]
                    and keyed(final["result"]["mates"]) == {
                        name: mate for name, mate in keyed(altered["result"]["mates"]).items() if name != INSERT_FRONT}
                    and {NEIGHBOUR, NEW, INSERT_SECOND} <= names(final["result"]["mates"]), final)
            return
        same_survivors(base, live, names(base["occurrences"]))
        cleanup("removeExactInsertedObjects", reply, [INSERT_FRONT, INSERT_SECOND, inserted])
        final = observe("afterFullCleanup")
        same_rest(base, final, names(base["result"]["mates"]))
        same_survivors(base, final)
        return

    if case in ("moved", "preserve-refused", "preserve-allowed"):
        params = {}
        if case != "moved":
            params["preserveExisting"] = True
        if case == "preserve-allowed":
            params["mayChange"] = [item["identity"] for item in initial["occurrences"]
                                   if item["name"] in ("Drive-1", "Drive-2", "Follower-1")]
            require(len(params["mayChange"]) == 3, params)
        reply = write("solveExistingOccurrenceMotion", FIXTURE +
                      f'\nMate("{ANGLE}", Plane({TOP}), OccurrencePlane("Drive-1", {TOP}), true, Math.PI / 3);\n'
                      'Rebuild();', **params)
        if case == "preserve-refused":
            failed(reply)
            motion = evidence(reply, "assemblyDifference")["moved"]
        else:
            unchanged(ok(reply))
            require(names(reply["created"]["mates"]) == {ANGLE}, reply)
            motion = reply["moved"]
        checkpoint(reply, initial)
        solved = observe("beforeMotionCleanup")
        assert_motions(motion, prior=initial, after=solved)
        cleanup("removeMotionMate", reply, [ANGLE])
        final = observe("afterMotionCleanup")
        same_rest(initial, final, initial_mates)
        same_survivors(solved, final)
        return

    if case == "whole-left-mate":
        reply = failed(write("wholeScopeLeavesAngle", FIXTURE +
                             f'\nMate("{ANGLE}", Plane({TOP}), OccurrencePlane("Drive-1", {TOP}), true, Math.PI / 6);\n'
                             'Rebuild();', expectNoNetChange=True))
        require(names(evidence(reply, "assemblyScopeDifference")["created"]["mates"]) == {ANGLE}, reply)
        checkpoint(reply, initial)
        left = read_assembly("beforeWholeScopeCleanup", initial)
        same_rest(initial, left, initial_mates | {ANGLE})
        same_survivors(initial, left)
        cleanup("removeWholeScopeAngle", reply, [ANGLE])
        final = read_assembly("afterWholeScopeCleanup", initial)
        same_rest(initial, final, initial_mates)
        same_survivors(left, final)
        return

    ok(write("stageDirtyScopeAssembly", FIXTURE + '\nPlane("Right Plane").Name = "X3MatrixRenamedPlane";'))
    before = observe("scopeBefore")
    require(before["document"]["dirty"] is True and "X3MatrixRenamedPlane" in before["result"]["planes"], before)
    leave_mate = case in ("scope-left-mate", "scope-throws")
    leave_motion = case == "scope-left-motion"
    params = {}
    if case == "scope-preserve":
        params = {"preserveExisting": True, "mayChange": [keyed(before["occurrences"])["Drive-1"]["identity"]]}
    code = FIXTURE + "\n" + mate_call(KEEP, "Follower-1", FRONT) + "\nRebuild();\n"
    if leave_mate or leave_motion:
        code += "try {\n"
    code += "using (Kit.Assembly.Restoring(doc))\n{\n" + DRIVE
    if not (leave_mate or leave_motion):
        code += """
ctx.SetResult(((object[])asm.GetComponents(false)).Cast<Component2>()
    .Select(component => new { name = component.Name2, transform = (double[])component.Transform2.ArrayData })
    .ToArray());
"""
    if not leave_motion:
        code += "Step(30);\n"
    code += "manager.Delete(link);\nmanager.Delete(global);\n"
    if not leave_mate:
        code += "RemoveMate(angle);\nRebuild();\n"
    if case == "scope-throws":
        code += """
try { throw new InvalidOperationException("X3MatrixScopeBodyFailure"); }
catch (InvalidOperationException failure) when (failure.Message == "X3MatrixScopeBodyFailure")
{
    ctx.Skipped("rest of restoring-scope body", failure.Message);
    throw;
}
"""
    code += "}\n"
    if leave_mate or leave_motion:
        code += "} catch (System.IO.IOException) { }\n"
    reply = write("scopedDrive", code, **params)
    if leave_mate or leave_motion:
        failed(reply)
        threw = any(item["kind"] == "scriptSkipped" and item["detail"] == "X3MatrixScopeBodyFailure"
                    for item in reply["findings"])
        require(threw is (case == "scope-throws"), reply)
        scope = evidence(reply, "assemblyScopeDifference")
        require(scope["equationsChanged"] is False and not scope["changedComponents"]
                and not scope["changedMates"] and scope.get("featuresChanged") is None
                and not scope["configurationsChanged"] and scope["removed"] == empty, scope)
        outer = evidence(reply, "assemblyDifference")
        expected_created = {KEEP, ANGLE} if leave_mate else {KEEP}
        require(not outer["created"]["components"] and names(outer["created"]["mates"]) == expected_created
                and outer["removed"] == empty, outer)
        if leave_mate:
            require(not scope["created"]["components"] and names(scope["created"]["mates"]) == {ANGLE}
                    and not scope["moved"], scope)
        else:
            require(scope["created"] == empty, scope)
            assert_motions(scope["moved"], prior=before)
    else:
        unchanged(ok(reply))
        require(names(reply["created"]["mates"]) == {KEEP} and not reply["created"]["components"]
                and not reply["moved"] and reply["nativeRebuildSamples"] >= 2, reply)
        # Rebuild notifications keep each first displacement. The snippet separately samples the solved 60° pose.
        assert_motions(reply["returned"], prior=before, minimum_delta=1e-9)
        entry = keyed(before["occurrences"])
        turned = keyed(reply["result"])
        expected_yaw = {"Drive-1": pi / 6, "Drive-2": -pi / 6, "Follower-1": pi / 6}
        require(turned.keys() == entry.keys(), turned)
        for name, occurrence in entry.items():
            a, b = occurrence["transform"], turned[name]["transform"]
            require(len(a) == len(b) == 16, turned[name])
            if name in expected_yaw:
                change = remainder(atan2(b[1], b[0]) - atan2(a[1], a[0]), 2 * pi)
                require(isclose(change, expected_yaw[name], rel_tol=0, abs_tol=1e-9), [name, change])
            else:
                require(delta(a, b) <= 1e-9, [name, a, b])
    checkpoint(reply, before)
    if leave_mate or leave_motion:
        kept = read_assembly("beforeScopeCleanup", before, check_angle_dependents=leave_mate)
    else:
        kept = observe("beforeScopeCleanup")
    expected = initial_mates | {KEEP} | ({ANGLE} if leave_mate else set())
    same_rest(before, kept, expected)
    if not leave_motion:
        same_survivors(before, kept)
    else:
        assert_motions(scope["moved"], after=kept)
    removed, retained = [KEEP], []
    if leave_mate:
        dependents = kept["result"]["angleDependents"]
        if dependents:
            retained.append(ANGLE)
        else:
            removed.append(ANGLE)
    cleaned = cleanup("removeCreatedScopeMates", reply, removed, retained=retained)
    require([item["disposition"] for item in cleaned["artifacts"]] == ["partial" if retained else "removed"], cleaned)
    if leave_mate or leave_motion:
        final = read_assembly("afterScopeCleanup", before, check_angle_dependents=bool(retained))
    else:
        final = observe("afterScopeCleanup")
    same_rest(before, final, expected - set(removed))
    same_survivors(kept, final)
    if retained:
        require(final["result"]["angleDependents"] == kept["result"]["angleDependents"]
                and keyed(final["result"]["mates"])[ANGLE] == keyed(kept["result"]["mates"])[ANGLE], final)
