#!/usr/bin/env python3
"""Compare the disposable SolidWorks planar face sample against its confirmed STEP export."""

import argparse
from hashlib import sha256
import json
from math import isclose
from pathlib import Path

from OCP.BRepAdaptor import BRepAdaptor_Surface
from OCP.BRepAlgoAPI import BRepAlgoAPI_Splitter
from OCP.BRepBuilderAPI import BRepBuilderAPI_MakeFace
from OCP.BRepCheck import BRepCheck_Analyzer
from OCP.BRepGProp import BRepGProp
from OCP.GProp import GProp_GProps
from OCP.GeomAbs import GeomAbs_Plane
from OCP.IFSelect import IFSelect_RetDone
from OCP.STEPControl import STEPControl_Reader
from OCP.TopAbs import TopAbs_FACE
from OCP.TopExp import TopExp_Explorer
from OCP.TopoDS import TopoDS
from OCP.gp import gp_Dir, gp_Pln, gp_Pnt

try:
    from OCP.TopTools import TopTools_ListOfShape as ShapeList
except ImportError:
    from OCP.collections import List_TopoDS_Shape as ShapeList


def require(condition, message):
    if not condition:
        raise ValueError(message)


def plane(normal, point_mm, area_mm2):
    # Ignore face sense. The dominant coordinate fixes the sign for the datum offset.
    dominant = max(range(3), key=lambda index: abs(normal[index]))
    sign = 1 if normal[dominant] > 0 else -1
    normal = tuple(sign * coordinate for coordinate in normal)
    return {
        "normal": normal,
        "offsetMm": sum(n * p for n, p in zip(normal, point_mm, strict=True)),
        "areaMm2": area_mm2,
    }


def source_faces(sample):
    return [
        face | plane(face["normal"], [point * 1000 for point in face["pointMetres"]], face["areaSquareMetres"] * 1e6)
        for face in sample["faces"]
    ]


def read_step(path):
    reader = STEPControl_Reader()
    require(reader.ReadFile(str(path)) == IFSelect_RetDone, "OCP could not parse the STEP file.")
    reader.SetSystemLengthUnit(1.0)
    require(reader.TransferRoots() == 1, "Expected exactly one STEP root.")
    shape = reader.OneShape()
    require(not shape.IsNull() and BRepCheck_Analyzer(shape).IsValid(), "Invalid STEP shape.")
    return shape


def planar_faces(shape):
    as_face = TopoDS.Face_s if hasattr(TopoDS, "Face_s") else TopoDS.Face
    explorer = TopExp_Explorer(shape, TopAbs_FACE)
    faces = []
    index = 0
    while explorer.More():
        index += 1
        face = as_face(explorer.Current())
        surface = BRepAdaptor_Surface(face)
        if surface.GetType() == GeomAbs_Plane:
            planar = surface.Plane()
            normal = planar.Axis().Direction().Coord()
            point_mm = planar.Location().Coord()
            properties = GProp_GProps()
            BRepGProp.SurfaceProperties_s(face, properties)
            faces.append(({"ocpFaceIndex": index} | plane(normal, point_mm, properties.Mass()), face))
        explorer.Next()
    return faces


def same_normal(a, b):
    return all(isclose(x, y, rel_tol=0, abs_tol=1e-8) for x, y in zip(a["normal"], b["normal"], strict=True))


def same_plane_area(a, b, *, use_datum=True):
    return (
        same_normal(a, b)
        and (not use_datum or isclose(a["offsetMm"], b["offsetMm"], rel_tol=0, abs_tol=1e-4))
        and isclose(a["areaMm2"], b["areaMm2"], rel_tol=1e-5, abs_tol=0.001)
    )


def map_face(face, sources, exports, *, source_hash, expected_source_hash, use_datum=True):
    if source_hash != expected_source_hash:
        return {"state": "stale"}
    candidates = [item for item in exports if same_plane_area(face, item, use_datum=use_datum)]
    indices = [item["ocpFaceIndex"] for item in candidates]
    if not candidates:
        return {"state": "unsupported", "candidateOcpFaceIndices": []}
    if len(candidates) != 1 or sum(same_plane_area(s, candidates[0], use_datum=use_datum) for s in sources) != 1:
        return {"state": "ambiguous", "candidateOcpFaceIndices": indices}
    return {"state": "matched", "candidateOcpFaceIndices": indices}


def split_control(source, source_hash, exports, source_faces, imported_faces, matched_index):
    target = next(face for locator, face in imported_faces if locator["ocpFaceIndex"] == matched_index)
    # Bisect the imported X-normal rectangular side at model Y=0 without modifying the STEP.
    mid_plane = gp_Pln(gp_Pnt(0, 0, 0), gp_Dir(0, 1, 0))
    tool_face = BRepBuilderAPI_MakeFace(mid_plane, -100, 100, -100, 100).Face()
    arguments, tools = ShapeList(), ShapeList()
    arguments.Append(target)
    tools.Append(tool_face)
    splitter = BRepAlgoAPI_Splitter()
    splitter.SetNonDestructive(True)
    splitter.SetArguments(arguments)
    splitter.SetTools(tools)
    splitter.Build()
    require(splitter.IsDone() and BRepCheck_Analyzer(splitter.Shape()).IsValid(), "OCP could not split the imported side.")
    last_index = max(face["ocpFaceIndex"] for face in exports)
    pieces = [locator | {"ocpFaceIndex": last_index + index} for index, (locator, _) in
              enumerate(planar_faces(splitter.Shape()), start=1)]
    require(len(pieces) == 2 and all(same_normal(source, face) and
            isclose(source["offsetMm"], face["offsetMm"], rel_tol=0, abs_tol=1e-4) for face in pieces) and
            isclose(sum(face["areaMm2"] for face in pieces), source["areaMm2"], rel_tol=1e-5, abs_tol=0.001),
            "Split pieces must be coplanar and conserve the source area.")
    split_exports = [face for face in exports if face["ocpFaceIndex"] != matched_index] + pieces
    result = map_face(source, source_faces, split_exports,
                      source_hash=source_hash, expected_source_hash=source_hash)
    require(result["state"] == "unsupported", "A split face must not map to a single STEP face.")
    return result | {"originalOcpFaceIndex": matched_index, "pieceAreasMm2": [face["areaMm2"] for face in pieces]}


def verify(fixture, path):
    before, after, changed = (fixture[key] for key in ("planarBefore", "planarAfter", "planarChanged"))
    export = fixture["export"]
    report = export.get("outcome")
    if not isinstance(report, dict):
        report = export
    snapshot_hash = sha256(path.read_bytes()).hexdigest()
    source_hash = before["sourceNativeSha256"]
    require(report.get("outcome") == "ok" and report["verification"]["sessionPreserved"] is True,
            "The bridge did not verify the export and preserve the live source.")
    require(snapshot_hash.upper() == report["staged"]["sha256"].upper(), "STEP fingerprint mismatch.")
    require(before["savedSha256"] == after["savedSha256"] == changed["savedSha256"] == report["sourceState"]["sha256"],
            "Samples and export must refer to the same preserved disk baseline.")
    require(before["path"] == after["path"] == changed["path"] == report["source"],
            "Samples and export identify different source documents.")
    require(before["dirty"] and after["dirty"] and not changed["dirty"] and
            before["depthMetres"] == after["depthMetres"] == 0.022 and changed["depthMetres"] == 0.025 and
            before["updateStamp"] == after["updateStamp"] and source_hash == after["sourceNativeSha256"],
            "The live export must preserve the dirty 22 mm fixture before the 25 mm stale control.")
    require(all(sample["frame"] == "SolidWorks model coordinates" and sample["units"] == "m" and
                sample["datumMetres"] == [0, 0, 0] for sample in (before, after, changed)),
            "Unexpected source frame, units or datum.")

    sources = source_faces(before)
    after_faces = {face["faceReference"]: face for face in source_faces(after)}
    require(len({face["faceReference"] for face in sources}) == len(sources) == len(after_faces) == len(after["faces"]) and
            all((item := after_faces.get(face["faceReference"])) is not None and same_plane_area(face, item) and
                face["featureReference"] == item["featureReference"] and face["featureName"] == item["featureName"]
                for face in sources), "The before and after planar inventories differ.")
    imported_faces = planar_faces(read_step(path))
    exports = [locator for locator, _ in imported_faces]
    base = [face for face in sources if face["featureName"] == "Boss-Extrude1"]
    # The tracked extrusion runs along model Z. Later features trim its cap areas independently.
    caps = sorted((face for face in base if face["normal"] == (0, 0, 1)), key=lambda face: face["offsetMm"])
    require(len(caps) == 2 and isclose(caps[1]["offsetMm"] - caps[0]["offsetMm"], before["depthMetres"] * 1000,
                                      rel_tol=0, abs_tol=1e-4),
            "Could not identify two extrusion caps separated by the fixture's live depth.")
    sides = sorted((face for face in base if face["normal"] == (1, 0, 0)), key=lambda face: face["offsetMm"])
    require(len(sides) == 2 and same_plane_area(*sides, use_datum=False) and
            not same_plane_area(*sides), "Expected the two equal-area side planes at distinct X offsets.")
    mappings = [face | map_face(face, sources, exports, source_hash=source_hash, expected_source_hash=source_hash)
                for face in [*caps, *sides]]
    require(all(item["state"] == "matched" for item in mappings) and
            len({item["candidateOcpFaceIndices"][0] for item in mappings}) == len(mappings),
            f"The four source faces did not identify distinct STEP faces: {mappings}")
    ambiguous = map_face(sides[0], sources, exports, source_hash=source_hash, expected_source_hash=source_hash,
                         use_datum=False)
    require(ambiguous["state"] == "ambiguous" and len(ambiguous["candidateOcpFaceIndices"]) > 1,
            "Removing the datum from the real STEP must leave the symmetric sides ambiguous.")
    split = split_control(sides[0], source_hash, exports, sources, imported_faces,
                          mappings[2]["candidateOcpFaceIndices"][0])
    stale = map_face(caps[0], sources, exports, source_hash=changed["sourceNativeSha256"],
                     expected_source_hash=source_hash)
    require(stale["state"] == "stale", "The saved geometry must fail the live-content fingerprint check.")
    return {
        "revision": before["revision"],
        "bridgeJobId": export.get("id"),
        "client": export.get("client"),
        "initiatingSessionId": export.get("initiatingSessionId"),
        "changeId": report["changeId"],
        "studyId": export.get("studyId"),
        "stepSha256": snapshot_hash,
        "sourceNativeSha256": source_hash,
        "savedSha256": before["savedSha256"],
        "staleNativeSha256": changed["sourceNativeSha256"],
        "frame": "SolidWorks model coordinates with identical axes in the independently imported STEP",
        "datumMm": [0, 0, 0],
        "lengthUnit": "mm",
        "areaUnit": "mm^2",
        "solidWorksMetresToOcpMillimetres": 1000,
        "caps": mappings[:2],
        "symmetricSides": mappings[2:],
        "withoutDatum": ambiguous,
        "splitImportedSide": split,
        "changedSource": stale,
    }


def verify_study(evidence, step, capture_path):
    job = evidence["studyResult"]
    require(job["ok"], "The guarded study CAD job did not succeed.")
    variant = job["value"]
    sample = variant["variantPlanarFaces"]
    capture_bytes = capture_path.read_bytes()
    capture_sha = sha256(capture_bytes).hexdigest()
    capture = json.loads(capture_bytes)
    require(capture["capturePublished"] and capture["verified"] and
            capture_sha.upper() == variant["captureSha256"].upper(), "The verified capture fingerprint changed.")
    require(variant["sourcePid"] == capture["sourcePid"] and variant["sourceStartUtcTicks"] == capture["sourceStartUtcTicks"] and
            variant["pid"] != capture["sourcePid"] and variant["remainingDocuments"] == 0, "The study generation or cleanup changed.")
    source_hash = sample["sourceNativeSha256"]
    require(source_hash == variant["variantNativeSha256"] and source_hash != capture["liveChildFingerprint"] and
            sample["path"] == capture["capturedFiles"][1]["path"] and
            sample["savedSha256"] == capture["capturedFiles"][1]["state"]["Sha256"] and
            sample["dirty"] and sample["depthMetres"] == variant["variantDepthMetres"] == 0.034 and
            variant["capturedDepthMetres"] == capture["capturedChildDepthMetres"] == 0.030 and
            sample["frame"] == "SolidWorks model coordinates" and sample["units"] == "m" and sample["datumMetres"] == [0, 0, 0],
            "The measured variant does not bind to the observed capture, dirty geometry and frame.")
    step_sha = sha256(step.read_bytes()).hexdigest()
    require(step_sha.upper() == variant["stepSha256"].upper(), "Study STEP bytes differ from the published result.")
    source = source_faces(sample)
    require(len(source) == 6 and all(face["featureName"] == "Boss-Extrude1" for face in source),
            "Expected the planar-only captured child extrusion.")
    imported = [locator for locator, _ in planar_faces(read_step(step))]
    matches = {}
    for label, normal, offsets in (("caps", (0, 0, 1), [0, 34]), ("symmetricSides", (1, 0, 0), [0, 40])):
        faces = sorted((face for face in source if face["normal"] == normal), key=lambda face: face["offsetMm"])
        require(len(faces) == 2 and all(isclose(face["offsetMm"], offset, rel_tol=0, abs_tol=1e-4)
                                      for face, offset in zip(faces, offsets, strict=True)),
                f"Could not establish the fixture's measured {label}.")
        matches[label] = [face | map_face(face, source, imported, source_hash=source_hash, expected_source_hash=source_hash)
                          for face in faces]
    require(all(face["state"] == "matched" for pair in matches.values() for face in pair),
            "A required native study face does not identify a unique STEP face.")
    return matches | {
        "revision": sample["revision"],
        "bridgeJobId": variant["bridgeJobId"],
        "studyId": evidence["studyId"],
        "captureSha256": capture_sha,
        "stepSha256": step_sha,
        "sourceNativeSha256": source_hash,
        "frame": "captured child model coordinates",
        "datumMm": [0, 0, 0],
        "lengthUnit": "mm",
        "areaUnit": "mm^2",
        "solidWorksMetresToOcpMillimetres": 1000,
    }


def write_experimental_handoff(evidence, step, manifest_path, run_path):
    require(evidence.get("bridgeJobId") and evidence.get("studyId") and
            (evidence.get("changeId") or evidence.get("captureSha256")),
            "The experimental companion requires a job, study and either a change ID or capture digest.")
    require(sha256(step.read_bytes()).hexdigest() == evidence["stepSha256"], "STEP changed while writing the companion.")
    regions = []
    region_prefix = "captured-child-" if evidence.get("captureSha256") else ""
    for name, match in zip(("base-cap-near", "base-cap-far", "base-side-left", "base-side-right"),
                           [*evidence["caps"], *evidence["symmetricSides"]], strict=True):
        regions.append({
            "id": region_prefix + name,
            "locator": {key: match[key] for key in ("normal", "offsetMm", "areaMm2")},
            "source": {key: match[key] for key in ("faceReference", "featureReference", "featureName", "featureType")},
        })
    attribution = {key: evidence[key] for key in ("bridgeJobId", "changeId", "studyId", "client", "initiatingSessionId",
                                                 "captureSha256") if key in evidence}
    manifest = {
        "schema": "sw-agent-experimental-planar-handoff-v1",
        "attribution": attribution,
        "sourceNativeSha256": evidence["sourceNativeSha256"],
        "step": {"sha256": evidence["stepSha256"], "lengthUnit": "mm"},
        "frame": {
            "name": "fixture-model",
            "datum": "model-origin",
            "originMm": [0, 0, 0],
            "stepToFixture": {"rotation": [[1, 0, 0], [0, 1, 0], [0, 0, 1]], "translationMm": [0, 0, 0]},
        },
        "regions": regions,
    }
    manifest_bytes = (json.dumps(manifest, indent=2) + "\n").encode()
    run = {
        "attribution": attribution,
        "sourceNativeSha256": evidence["sourceNativeSha256"],
        "stepSha256": evidence["stepSha256"],
        "manifestSha256": sha256(manifest_bytes).hexdigest(),
        "requiredRegions": [region["id"] for region in regions],
    }
    with manifest_path.open("xb") as output:
        output.write(manifest_bytes)
    with run_path.open("x", encoding="utf-8") as output:
        output.write(json.dumps(run, indent=2) + "\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("evidence", type=Path, help="Live probe JSON with the three planar samples and export receipt")
    parser.add_argument("step", type=Path, help="The exact STEP bytes published by the verified export")
    parser.add_argument("--study-capture", type=Path, help="Use an actual study job report and the exact native capture manifest")
    parser.add_argument("--manifest", type=Path, help="Write the experimental fixture companion")
    parser.add_argument("--run-record", type=Path, help="Write the independent study/run references and hashes")
    args = parser.parse_args()
    if (args.manifest is None) != (args.run_record is None):
        parser.error("--manifest and --run-record must be supplied together")
    raw = json.loads(args.evidence.read_text(encoding="utf-8-sig"))
    evidence = verify_study(raw, args.step, args.study_capture) if args.study_capture else verify(raw, args.step)
    if args.manifest:
        write_experimental_handoff(evidence, args.step, args.manifest, args.run_record)
    print(json.dumps(evidence, indent=2))


if __name__ == "__main__":
    main()
