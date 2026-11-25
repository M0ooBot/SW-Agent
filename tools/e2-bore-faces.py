#!/usr/bin/env python3
"""Check SPEC/08 H4 through an installed MCP shim on a prepared two-bore fixture.

Fixture JSON contains "part", "configuration", and "bores" with "round" and "d"
entries. Each bore has "center" (XYZ on the axis midway through the bore), "axis"
(XYZ direction), and "radiusMetres". The "d" bore also has "flatDistanceMetres".
For assembly cases, include "assembly" and the exact occurrence "name" from
SolidWorks. Use a pinned named Debug bridge with test jobs enabled for assembly
snapshots. Prepare the load state manually, then run once per state and revision.
"""

import argparse
from base64 import b64decode
from binascii import Error as Base64Error
from contextlib import ExitStack
import json
from math import dist, isfinite
import os
from pathlib import Path, PureWindowsPath
from runpy import run_path
from subprocess import check_output
from time import monotonic


TOLERANCE = 1e-6
ANGLE_TOLERANCE = 1e-4
ASSEMBLY_STATES = {"invisible-resolved", "invisible-resolved-mismatch", "lightweight"}
# swComponentSuppressionState_e values returned by GetSuppression2.
LIGHTWEIGHT = {1, 4}
RESOLVED = {2, 3}


def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def same_path(left, right):
    return bool(left and right and PureWindowsPath(left) == PureWindowsPath(right))


def numeric(value):
    return type(value) in (int, float) and isfinite(value)


def validate_fixture(fixture, state):
    for key, suffix in (("part", ".sldprt"), ("assembly", ".sldasm")):
        if key == "assembly" and key not in fixture and state not in ASSEMBLY_STATES:
            continue
        path = PureWindowsPath(fixture[key])
        require(path.is_absolute() and path.suffix.lower() == suffix, f"{key} requires an absolute Windows {suffix} path.")
    require(isinstance(fixture["configuration"], str) and fixture["configuration"], "Name the configuration expected in sw_query.")
    if state in ASSEMBLY_STATES:
        require(isinstance(fixture["name"], str) and fixture["name"], "Name the exact assembly occurrence.")
    require(set(fixture["bores"]) == {"round", "d"}, "Specify the round and D bores.")
    for shape, bore in fixture["bores"].items():
        for key in ("center", "axis"):
            vector = bore[key]
            require(isinstance(vector, list) and len(vector) == 3 and all(map(numeric, vector)),
                    f"{shape} {key} requires three finite components.")
        require(any(bore["axis"]), f"{shape} direction must be nonzero.")
        radius = bore["radiusMetres"]
        require(numeric(radius) and radius > 0, f"{shape} radius must be positive.")
        if shape == "d":
            flat = bore["flatDistanceMetres"]
            require(numeric(flat) and 0 <= flat < radius, "The D-flat distance must be within the bore radius.")


def query(part, bore):
    def vector(field):
        return ", ".join(repr(value) for value in bore[field])
    return (f'Faces({json.dumps(part)}, new FaceQuery(FaceSurfaceTypes.Cylindrical | FaceSurfaceTypes.Planar, '
            f'new FaceAxis(new PointMetres({vector("center")}), new Direction3({vector("axis")})), '
            f'MaxAxisAngleDegrees: {ANGLE_TOLERANCE}))')


def xyz(point):
    return tuple(point[key] for key in "XYZ")


def classify(result, bore, shape):
    require(not result["Truncated"], "Face enumeration exceeded its 500-face budget.")
    radius = bore["radiusMetres"]
    candidates = [(body, face) for body in result["Bodies"] for face in body["Cylinders"]
                  if face["Concave"] and 0 <= face["AxisOffsetMetres"] <= TOLERANCE
                  and 0 <= face["AxisAngleDegrees"] <= ANGLE_TOLERANCE
                  and abs(face["RadiusMetres"] - radius) <= TOLERANCE]
    require(len(candidates) == 1, f"Expected a unique coaxial concave cylinder for {shape}; found {len(candidates)}.")
    body, cylinder = candidates[0]
    diameter = 2 * cylinder["RadiusMetres"]
    require(abs(diameter - 2 * radius) <= TOLERANCE, f"{shape} diameter differs by more than 1 µm.")
    angle = cylinder["AngularExtentDegrees"]
    require(0 < angle <= 360, f"{shape} cylinder returned an invalid angular extent.")
    if abs(360 - angle) <= ANGLE_TOLERANCE:
        require(shape == "round", "The expected D-bore has a full cylindrical wall.")
        return {"shape": "round", "diameterMetres": diameter, "angularExtentDegrees": angle}

    flats = []
    center = bore["center"]
    for plane in body["Planes"]:
        normal = xyz(plane["Normal"])
        travel = plane["SignedDistanceMetres"] - sum(n * x for n, x in zip(normal, center))
        projected = [x + travel * n for x, n in zip(center, normal)]
        distance = plane["AxisDistanceMetres"]
        if (0 <= distance < cylinder["RadiusMetres"] and
                all(lo - TOLERANCE <= p <= hi + TOLERANCE for lo, p, hi in
                    zip(xyz(plane["MinMetres"]), projected, xyz(plane["MaxMetres"])))):
            flats.append(distance)
    require(shape == "d" and len(flats) == 1, f"Expected a D-bore with one matching flat; found {len(flats)} for {shape}.")
    require(abs(flats[0] - bore["flatDistanceMetres"]) <= TOLERANCE, "D-flat distance differs by more than 1 µm.")
    return {"shape": "d", "diameterMetres": diameter, "flatDistanceMetres": flats[0], "angularExtentDegrees": angle}


def read_full(reply):
    path = reply["fullResultPath"]
    if os.name != "nt":
        path = check_output(["wslpath", "-u", path], text=True, timeout=5).strip()
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def whole_reply(reply):
    return read_full(reply) if reply.get("truncated") else reply


def payload(reply):
    result = whole_reply(reply)
    return result.get("value", result) if isinstance(result, dict) else result


def valid_reference(reference):
    if not isinstance(reference, str) or not reference:
        return False
    try:
        return bool(b64decode(reference, validate=True))
    except (Base64Error, ValueError):
        return False


def assembly_state(probe, documents):
    # UiDocumentScope issues new GUIDs for each probe. Keep model presence and all
    # remaining occurrence fields, and compare the public active document separately.
    occurrences = probe["occurrences"]
    require(occurrences.get("rootAvailable") is True and isinstance(occurrences.get("rows"), list),
            "The assembly probe has no active component tree.")
    rows = []
    for row in occurrences["rows"]:
        require(isinstance(row.get("name"), str) and row["name"] and "parent" in row
                and (row["parent"] is None or isinstance(row["parent"], str))
                and isinstance(row.get("path"), str)
                and (not row["path"] or type(row.get("backingFileExists")) is bool)
                and isinstance(row.get("referencedConfiguration"), str) and row["referencedConfiguration"]
                and type(row.get("suppression")) is int and type(row.get("depth")) is int
                and type(row.get("suppressed")) is bool and type(row.get("virtual")) is bool
                and "modelIdentity" in row and not any(key.lower().endswith("error") for key in row),
                f"The assembly probe could not fully describe an occurrence: {row!r}")
        model_identity = row["modelIdentity"]
        if model_identity is not None:
            require(isinstance(model_identity, str) and model_identity
                    and isinstance(row.get("modelPath"), str) and isinstance(row.get("modelActiveConfiguration"), str)
                    and type(row.get("modelInGetDocuments")) is bool,
                    f"The assembly probe could not fully describe the loaded model for {row['name']}.")
        rows.append(dict(row, modelIdentity=model_identity is not None))
    return {"occurrences": sorted(rows, key=lambda row: json.dumps(row, sort_keys=True)),
            "selection": active_selection(probe, documents)}


def active_selection(probe, documents):
    selection = probe.get("activeSelection")
    require(isinstance(selection, dict) and isinstance(selection.get("picks"), list),
            "The probe did not capture the active document's selection. Use a build with the H3 baseline probe.")
    active = [row for row in documents if row["IsActive"]]
    require(len(active) == 1 and (same_path(selection.get("path"), active[0]["Path"]) or
            not selection.get("path") and not active[0]["Path"] and selection.get("title") == active[0]["Title"]),
            "The selection snapshot does not identify the active document.")
    require(all(type(pick.get("type")) is int and type(pick.get("mark")) is int and
                valid_reference(pick.get("persistentRef")) for pick in selection["picks"]),
            "At least one selected item lacks a stable identity. Prepare the fixture with supported selections or clear them before running.")
    return selection


def check_state(fixture, state, documents, probe):
    part_rows = [row for row in documents if same_path(row["Path"], fixture["part"])]
    visible = [row for row in part_rows if row["Visible"]]
    if state == "visible":
        require(len(visible) == 1 and visible[0]["ActiveConfiguration"] == fixture["configuration"],
                "The intended part must be visible in its expected configuration.")
    elif state == "closed":
        require(not part_rows and (probe is None or not any(
            same_path(row.get("path"), fixture["part"]) for row in probe["occurrences"]["rows"])),
            "The part must be closed and outside the supplied assembly.")
    else:
        require(not visible, "The component's part window must be invisible.")
        rows = [row for row in probe["occurrences"]["rows"]
                if row.get("name") == fixture["name"] and same_path(row.get("path"), fixture["part"])]
        require(len(rows) == 1, "The probe could not identify the exact fixture occurrence.")
        row = rows[0]
        if state == "lightweight":
            require(row["suppression"] in LIGHTWEIGHT and not row.get("modelIdentity") and not part_rows,
                    "The intended occurrence must be lightweight with no loaded part model.")
        else:
            require(row["suppression"] in RESOLVED and same_path(row.get("modelPath"), fixture["part"])
                    and row["modelActiveConfiguration"] == fixture["configuration"],
                    "The intended occurrence must have the expected invisible resolved model and active configuration.")
            referenced = row["referencedConfiguration"]
            require(isinstance(referenced, str) and bool(referenced), "The occurrence has no referenced configuration.")
            require((referenced != fixture["configuration"]) == (state == "invisible-resolved-mismatch"),
                    "The fixture's configuration relationship differs from the requested case.")


def exercise(tool, args, fixture, evidence):
    assembly = fixture.get("assembly")

    def snapshot(label):
        recorded = evidence[label] = {}
        status = recorded["status"] = tool("sw_status")
        sw = status.get("solidWorks") or {}
        require((status.get("state"), status.get("connection"), status.get("pinned"), sw.get("revision"), sw.get("pid")) ==
                ("ready", "attached", True, args.revision, args.pid), "The requested pinned SolidWorks generation is unavailable.")
        recorded["started"] = sw["started"]
        pages = recorded["inventoryReplies"] = []
        rows = recorded["documents"] = []
        while True:
            code = f"OpenDocuments().OrderBy(d => d.Title).ThenBy(d => d.Path?.WindowsPath).Skip({len(rows)}).Take(10).ToArray()"
            reply = tool("sw_query", code=code)
            pages.append(reply)
            batch = reply.get("value")
            require(reply.get("ok") and not reply.get("truncated") and isinstance(batch, list), "OpenDocuments was incomplete.")
            rows.extend(batch)
            if len(batch) < 10:
                break
        if assembly:
            assembly_rows = [row for row in rows if row["Visible"] and same_path(row["Path"], assembly)]
            require(len(assembly_rows) == 1, "The supplied fixture assembly must remain visible.")
            if args.state in ASSEMBLY_STATES:
                require(assembly_rows[0]["IsActive"], "The fixture assembly must be active for component-read cases.")
            reply = recorded["assemblyReply"] = tool("test_job", what="assemblyReadBaseline",
                args={"path": assembly, "pid": args.pid, "started": sw["started"]}, timeoutSeconds=90)
            require(reply.get("ok"), "Could not take the read-only assembly snapshot.")
            probe = recorded["assembly"] = payload(reply)
            recorded["assemblyState"] = assembly_state(probe, rows)
        else:
            require(not any(row["Visible"] and PureWindowsPath(row["Path"] or "").suffix.lower() == ".sldasm" for row in rows),
                    "Supply the fixture assembly path when an assembly is open.")
        return recorded

    before = snapshot("before")
    check_state(fixture, args.state, before["documents"], before.get("assembly"))
    queries = evidence["queries"] = {}
    try:
        for shape, bore in fixture["bores"].items():
            code = query(fixture["part"], bore)
            queries[shape] = {"code": code, "reply": tool("sw_query", code=code)}
    finally:
        after = snapshot("after")
    require(all(before.get(field) == after.get(field) for field in ("started", "documents", "assemblyState")),
            "The process generation, open documents, or assembly state changed.")
    outcomes = evidence["outcomes"] = {}
    for shape, record in queries.items():
        reply = record["reply"]
        if not reply.get("ok"):
            failure = reply.get("error") or {}
            require(args.state == "lightweight" and failure.get("code") == "sw_busy"
                    and "lightweight" in failure.get("message", "").lower()
                    and fixture["part"].casefold() in failure.get("message", "").casefold(),
                    f"{shape} bore query failed without a specific lightweight refusal.")
            outcomes[shape] = {"state": "lightweight-refused"}
            continue
        raw = payload(reply)
        if reply.get("truncated"):
            record["fullValue"] = raw
        require(same_path(raw["Path"], fixture["part"]) and raw["Configuration"] == fixture["configuration"],
                "The face query returned the wrong model path or active configuration.")
        outcomes[shape] = {"state": "measured", **classify(raw, fixture["bores"][shape], shape)}
    require(len({row["state"] for row in outcomes.values()}) == 1, "The same fixture gave inconsistent bore access results.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", required=True, type=Path, help="Installed folder containing SwAgent.Shim.exe")
    parser.add_argument("--instance", required=True, help="Existing isolated bridge pinned to the fixture process")
    parser.add_argument("--pid", required=True, type=int)
    parser.add_argument("--revision", required=True, choices=("32.5.0", "34.0.0"))
    parser.add_argument("--state", required=True, choices=("visible", "closed", *sorted(ASSEMBLY_STATES)))
    parser.add_argument("--fixture", required=True, type=Path, help="JSON fixture paths, expected configuration and bore measurements")
    parser.add_argument("--evidence", required=True, type=Path, help="New JSON evidence file")
    args = parser.parse_args()
    fixture = json.loads(args.fixture.read_text(encoding="utf-8-sig"))
    validate_fixture(fixture, args.state)
    evidence = {"fixture": fixture, "case": args.state, "revision": args.revision, "pid": args.pid}
    open_shim = run_path(str(Path(__file__).with_name("e2-holdoff-probe.py")))["open_shim"]
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            with ExitStack() as stack:
                _, tool = open_shim(args, stack, args.instance, monotonic() + 30)
                exercise(tool, args, fixture, evidence)
        except Exception as error:
            evidence["error"] = str(error)
            raise
        finally:
            json.dump(evidence, output, indent=2)
            output.write("\n")


if __name__ == "__main__":
    main()
