"""Opt-in installed checks for one fresh, pinned Spike09 Drive assembly per invocation."""

from hashlib import sha256
import json
from math import atan2, isclose, pi, remainder
import re
from pathlib import Path


CASES = (
    "clean", "dirty", "moved", "preserve-refused", "preserve-allowed",
    "scope", "scope-preserve", "scope-left-mate", "scope-left-motion", "scope-throws",
    "whole-left-mate", "cleanup-altered", "receipt-after-validation", "busy", "unprotected",
)

VIRTUAL_CASES = ("virtual", "virtual-saved")
OCCURRENCE_CASES = ("suppressed", "lightweight", *VIRTUAL_CASES)
STAGED_CASES = ("busy", "unprotected", *OCCURRENCE_CASES)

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


OCCURRENCE_SNIPPET = """
var assembly = (AssemblyDoc)ctx.Document!;
var name = ctx.Params.GetString("fixtureOccurrence");
var extension = ctx.Document!.Extension;
var original = Convert.FromBase64String(ctx.Params.GetString("fixtureNativeToken"));
Component2 Rebind(string token)
{
    var bytes = Convert.FromBase64String(token);
    var native = extension.GetObjectByPersistReference3(bytes, out int status);
    bool Matches(Component2 item) => item.Name2 == name && extension.GetPersistReference3(item) is byte[] current &&
        extension.IsSamePersistentID(original, current) == (int)swObjectEquality.swObjectSame &&
        extension.IsSamePersistentID(bytes, current) == (int)swObjectEquality.swObjectSame;
    if (status == 0)
    {
        var item = native as Component2 ?? (native is Feature feature ? feature.GetSpecificFeature2() as Component2 : null);
        if (item != null && Matches(item)) return item;
    }
    else if (status == (int)swPersistReferencedObjectStates_e.swPersistReferencedObject_Suppressed)
    {
        if (assembly.GetComponents(false) is not object[] candidates || candidates.Length > 65_536 ||
            candidates.Length != assembly.GetComponentCount(false) || candidates.Any(item => item is not Component2))
            throw new InvalidOperationException("The suppressed occurrence inventory is malformed or exceeds the verified bound.");
        var matches = candidates.Cast<Component2>().Where(item =>
            item.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentSuppressed && Matches(item)).ToArray();
        if (matches.Length == 1) return matches[0];
    }
    throw new InvalidOperationException($"The occurrence token did not rebind to {name} ({status}).");
}
var occurrence = Rebind(Convert.ToBase64String(original));
object ReadOccurrence()
{
    var model = occurrence.GetModelDoc2() as ModelDoc2;
    object? geometry = null;
    if (ctx.Params.GetString("fixtureGeometry") == "yes" && model != null)
    {
        if (model is not PartDoc part ||
            part.GetBodies2((int)swBodyType_e.swSolidBody, false) is not object[] { Length: 1 } bodies ||
            bodies[0] is not Body2 body || body.GetBodyBox() is not double[] { Length: 6 } box ||
            box.Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("The saved embedded body cannot be measured.");
        geometry = new[] { new { faces = body.GetFaceCount(), edges = body.GetEdgeCount(), box } };
    }
    return new {
        geometry, childDirty = model?.GetSaveFlag(),
        name = occurrence.Name2, path = occurrence.GetPathName(), configuration = occurrence.ReferencedConfiguration,
        suppression = occurrence.GetSuppression2(), @virtual = occurrence.IsVirtual, @fixed = occurrence.IsFixed(),
        loaded = model != null, transform = occurrence.Transform2?.ArrayData as double[],
        childPath = model?.GetPathName(), childTitle = model?.GetTitle(),
    };
}
"""


def same_fixture_geometry(left, right):
    if left is None or right is None:
        return left is right
    return (len(left) == len(right) == 1 and left[0]["faces"] == right[0]["faces"] > 0
            and left[0]["edges"] == right[0]["edges"] > 0
            and len(left[0]["box"]) == len(right[0]["box"]) == 6
            and delta(left[0]["box"], right[0]["box"]) <= 1e-8)


def validate_occurrence_stage(ready, mode, exact_source):
    staged = ready.get("occurrence")
    if mode not in OCCURRENCE_CASES:
        return staged is None
    if not isinstance(staged, dict):
        return False
    virtual = mode in VIRTUAL_CASES
    states = {"suppressed": {0}, "lightweight": {1, 4}, "virtual": {2, 3}, "virtual-saved": {2, 3}}
    if (staged.get("virtual") is not virtual or staged.get("loaded") is not virtual or
            staged.get("suppression") not in states[mode] or
            not all(isinstance(staged.get(key), str) and staged[key] for key in
                    ("name", "configuration", "persistentReference"))):
        return False
    if not isinstance(staged.get("fixtureSourcePath"), str) or staged["fixtureSourcePath"].casefold() != exact_source.casefold():
        return False
    if not virtual:
        return (isinstance(staged.get("externalPath"), str) and isinstance(staged.get("path"), str) and
                staged["externalPath"].casefold() == staged["path"].casefold() == exact_source.casefold() and
                all(staged.get(key) is None for key in ("virtualDocument", "childPath", "childTitle")))
    child = staged.get("virtualDocument")
    if mode == "virtual-saved" and (not isinstance(child, dict) or child.get("dirty") is not False or
                                     child.get("visible") is not False or not staged.get("geometry")):
        return False
    return (staged.get("externalPath") is None and isinstance(staged.get("childPath"), str) and
            isinstance(staged.get("childTitle"), str) and bool(staged["childTitle"]) and
            (child is None or isinstance(child, dict) and child.get("type") == 1 and
             child.get("path") == staged["childPath"] and child.get("title") == staged["childTitle"]))


def run_occurrence_case(args, report, write, tool, require, no_tray, checkpoint):
    ready = report["fixtureReady"]
    staged = ready["occurrence"]
    case = args.matrix
    is_virtual = case in VIRTUAL_CASES
    clean_virtual = case == "virtual-saved"
    expected_initial = {"suppressed": {0}, "lightweight": {1, 4}, "virtual": {2, 3}, "virtual-saved": {2, 3}}[case]
    require(staged["virtual"] is is_virtual and staged["loaded"] is is_virtual
            and staged["suppression"] in expected_initial and staged["configuration"]
            and staged["persistentReference"], staged)

    def bystanders():
        fields = ("documentRef", "path", "title", "configuration", "dirty", "stamp", "type", "visible")
        results = [tool("sw_describe_document", target=part) for part in ready["parts"]]
        require(all(item.get("ok") and item["path"].casefold() == part.casefold()
                    for item, part in zip(results, ready["parts"], strict=True)), results)
        return [{key: item[key] for key in fields} for item in results]

    before_bystanders = report["bystandersBeforeOccurrence"] = bystanders()
    assembly_before = tool("sw_describe_document", target=ready["target"])
    require(assembly_before.get("ok") and assembly_before["type"] == 2, assembly_before)
    params = {"fixtureOccurrence": staged["name"], "fixtureNativeToken": staged["persistentReference"],
              "fixtureGeometry": "yes" if clean_virtual else "no"}
    document_fields = ("documentRef", "path", "title", "configuration", "dirty", "stamp", "type", "visible")
    final_native = staged
    observed = write("describeOccurrenceWithoutLoading", OCCURRENCE_SNIPPET + "ctx.SetResult(ReadOccurrence());",
                     expectNoNetChange=True, **params)
    if case == "lightweight":
        error = observed.get("error", {})
        require(not observed.get("ok") and observed.get("actDispatched") is False
                and error.get("code") == "preflight_failed"
                and "Resolve lightweight occurrences" in error.get("message", "")
                and not any(finding.get("kind") == "checkpointRetained" for finding in observed.get("findings", [])), observed)
        no_tray(observed)
        backup = Path(report["dataRoot"]) / "backups" / observed["changeId"]
        require(not backup.exists(), observed)
        require(tool("sw_describe_document", target=ready["target"])["stamp"] == assembly_before["stamp"], observed)
        bridge_logs = tuple((Path(report["dataRoot"]) / "logs").glob("bridge-*.log"))
        require(bridge_logs and all("SOLIDWORKS CAM Warning" not in log.read_text(encoding="utf-8", errors="replace")
                                    for log in bridge_logs), bridge_logs)
        report["lightweightRefusal"] = {"actDispatched": False, "checkpointCreated": False, "camWarningObserved": False}
        if args.cam_mode == "active":
            report["camGuardWitness"] = report["lightweightRefusal"]
    elif args.expect_occurrence_refusal:
        error = observed.get("error", {})
        require(not observed.get("ok") and not observed.get("actDispatched", False)
                and error.get("code") == "preflight_failed"
                and any(word in error.get("message", "").casefold()
                        for word in ("virtual", "unresolved", "suppression", "lightweight")), observed)
        require(tool("sw_describe_document", target=ready["target"])["stamp"] == assembly_before["stamp"], observed)
    else:
        require(observed.get("ok") and observed.get("actDispatched"), observed)
        no_tray(observed)
        checkpoint(observed, {"document": {key: assembly_before[key] for key in document_fields}})
        native = observed["result"]
        keys = ("name", "path", "configuration", "suppression", "virtual", "loaded", "fixed", "childPath", "childTitle")

        def same_frame(left, right):
            return left is right if left is None or right is None else len(left) == len(right) == 16 and delta(left, right) <= 1e-9

        def describes(component, state):
            return (component["identity"] and all(component[key] == state[key] for key in
                    ("name", "configuration", "suppression", "virtual", "fixed"))
                    and same_frame(component.get("transform"), state.get("transform"))
                    and (component.get("documentDirty") is not None) is state["loaded"]
                    and component["path"].casefold() ==
                    (state["path"] if is_virtual else staged["externalPath"]).casefold())

        require(all(native[key] == staged[key] for key in keys)
                and same_frame(native.get("transform"), staged.get("transform"))
                and observed["changed"]["components"] == [] and not observed.get("moved"), observed)
        if clean_virtual:
            require(native["childDirty"] is False and same_fixture_geometry(staged["geometry"], native["geometry"]), observed)
        descriptor, = [item for item in observed["occurrences"] if item["name"] == staged["name"]]
        require(describes(descriptor, native), descriptor)
        identities = [descriptor["identity"]]

        def transition(label, state, before, allowed_suppression, loaded):
            code = OCCURRENCE_SNIPPET + """
var before = ReadOccurrence();
int status = occurrence.SetSuppression2((int)swComponentSuppressionState_e.STATE);
if (status != (int)swSuppressionError_e.swSuppressionChangeOk)
    throw new InvalidOperationException($"The native suppression transition did not succeed ({status}).");
occurrence = Rebind(Convert.ToBase64String(original));
ctx.SetResult(new { before, after = ReadOccurrence(), status });
""".replace("STATE", state)
            document_before = tool("sw_describe_document", target=ready["target"])
            require(document_before.get("ok"), document_before)
            reply = write(label, code, **params)
            require(reply.get("ok") and reply.get("actDispatched"), reply)
            no_tray(reply)
            checkpoint(reply, {"document": {key: document_before[key] for key in document_fields}})
            native_state = reply["result"]
            require(native_state["status"] == 2 and all(native_state["before"][key] == before[key] for key in keys)
                    and same_frame(native_state["before"].get("transform"), before.get("transform"))
                    and native_state["after"]["suppression"] in allowed_suppression
                    and native_state["after"]["loaded"] is loaded
                    and native_state["after"]["virtual"] is is_virtual, reply)
            if clean_virtual:
                require(all(
                    sample["childDirty"] is (False if sample["loaded"] else None)
                    and same_fixture_geometry(sample["geometry"], staged["geometry"] if sample["loaded"] else None)
                    for sample in (native_state["before"], native_state["after"])
                ), reply)
            if not is_virtual and loaded:
                require(native_state["after"]["childPath"].casefold() == staged["externalPath"].casefold(), reply)
            changed, = reply["changed"]["components"]
            require(changed["before"]["name"] == changed["after"]["name"] == staged["name"]
                    and describes(changed["before"], native_state["before"])
                    and describes(changed["after"], native_state["after"])
                    and not reply["changed"]["mates"] and not reply["moved"]
                    and reply["created"] == reply["removed"] == {"components": [], "mates": []}, reply)
            identities.extend(item["identity"] for item in (changed["before"], changed["after"]))
            return native_state["after"]

        if clean_virtual:
            suppressed = transition("suppressTrackedVirtualOccurrence", "swComponentSuppressed", native, {0}, False)
            final_native = transition("reloadTrackedVirtualOccurrence", "swComponentFullyResolved", suppressed, {2, 3}, True)
        elif not is_virtual:
            final_native = transition("resolveTrackedOccurrence", "swComponentFullyResolved", native, {2, 3}, True)
        else:
            final_native = native
        prefix = f'assembly-object:{assembly_before["documentRef"]}:component:'
        require(all(token.startswith(prefix) and len(token) > len(prefix) for token in identities), identities)
        tokens = ";".join(dict.fromkeys(token[len(prefix):] for token in identities))
        binding = write("rebindReportedOccurrenceTokens", OCCURRENCE_SNIPPET + """
var tokens = ctx.Params.GetString("fixtureReportedTokens").Split(';');
foreach (var token in tokens) _ = Rebind(token);
ctx.SetResult(tokens.Length);
""", expectNoNetChange=True, fixtureReportedTokens=tokens, **params)
        require(binding.get("ok") and binding.get("actDispatched") and binding["result"] == len(tokens.split(";")), binding)
    report["finalNativeOccurrence"] = final_native
    after_bystanders = report["bystandersAfterOccurrence"] = bystanders()
    require(after_bystanders == before_bystanders, [before_bystanders, after_bystanders])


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

    if case in OCCURRENCE_CASES:
        run_occurrence_case(args, report, write, tool, require, no_tray, checkpoint)
        return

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
    if case == "receipt-after-validation":
        path = windows(args.assembly.resolve().parent / "Follower.SLDPRT")
        insert = INSERT.replace('ctx.Params.GetFiles("targets").Skip(1).Single()', json.dumps(path))
        insert = insert.replace("MATRIX_SECOND_MATE",
                                f'Mate("{INSERT_SECOND}", Plane({TOP}), OccurrencePlane(inserted.Name2, {TOP}))')
        reply = failed(write("insertUndeclaredLoadedPart", FIXTURE + insert))
        require("unauthorized saved, virtual or nested occurrence" in reply["error"]["message"], reply)
        created = evidence(reply, "assemblyDifference")["created"]
        require(len(created["components"]) == 1 and names(created["mates"]) == {INSERT_FRONT, INSERT_SECOND}, reply)
        inserted = created["components"][0]["name"]
        cleanup("cleanupAfterDeltaRejection", reply, [INSERT_FRONT, INSERT_SECOND, inserted])
        final = observe("afterCleanupFollowingDeltaRejection")
        same_rest(initial, final, names(initial["result"]["mates"]))
        same_survivors(initial, final)
        return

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
        code += 'throw new InvalidOperationException("X3MatrixScopeBodyFailure");\n'
    code += "}\n"
    if leave_mate or leave_motion:
        code += "} catch (System.IO.IOException) { }\n"
    reply = write("scopedDrive", code, **params)
    if leave_mate or leave_motion:
        failed(reply)
        error = reply["error"]["message"]
        require(("X3MatrixScopeBodyFailure" in error) is (case == "scope-throws")
                and "left changes in its native structural witness" in error, reply)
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
