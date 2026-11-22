#!/usr/bin/env python3
"""Verify the experimental Sim fixture STEP and region companion before meshing."""

import argparse
from base64 import b64decode
from binascii import Error as Base64Error
from copy import deepcopy
from hashlib import sha256
import json
from math import isclose, isfinite
from pathlib import Path
from runpy import run_path
from tempfile import TemporaryDirectory

from OCP.BRepAlgoAPI import BRepAlgoAPI_Fuse, BRepAlgoAPI_Splitter
from OCP.BRepBndLib import BRepBndLib
from OCP.BRepBuilderAPI import BRepBuilderAPI_MakeFace
from OCP.Bnd import Bnd_Box
from OCP.BRepGProp import BRepGProp
from OCP.GProp import GProp_GProps
from OCP.IFSelect import IFSelect_RetDone
from OCP.Message import Message, Message_Gravity
from OCP.STEPControl import STEPControl_AsIs, STEPControl_Writer
from OCP.TopAbs import TopAbs_SOLID
from OCP.TopExp import TopExp_Explorer
from OCP.gp import gp_Dir, gp_Pln, gp_Pnt


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(data):
    return sha256(data).hexdigest()


def object_fields(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "Duplicate JSON object field.")
    return result


def numeric_tuple(value):
    return (isinstance(value, list) and len(value) == 3 and
            all(type(item) in (int, float) and isfinite(item) for item in value))


def dot(a, b):
    return sum(x * y for x, y in zip(a, b, strict=True))


def rigid_frame(frame):
    require(frame["name"] == "fixture-model" and frame["datum"] == "model-origin" and
            numeric_tuple(frame["originMm"]) and frame["originMm"] == [0, 0, 0],
            "Missing or unsupported fixed fixture datum.")
    transform = frame["stepToFixture"]
    rotation, translation = transform["rotation"], transform["translationMm"]
    require(isinstance(rotation, list) and len(rotation) == 3 and
            all(numeric_tuple(row) for row in rotation) and numeric_tuple(translation),
            "Nonfinite or incomplete STEP frame transform.")
    a, b, c = rotation
    determinant = a[0] * (b[1]*c[2] - b[2]*c[1]) - a[1] * (b[0]*c[2] - b[2]*c[0]) + a[2] * (b[0]*c[1] - b[1]*c[0])
    require(isclose(determinant, 1, rel_tol=0, abs_tol=1e-10) and all(
        isclose(dot(row, other), float(i == j), rel_tol=0, abs_tol=1e-10)
        for i, row in enumerate(rotation) for j, other in enumerate(rotation)),
        "STEP frame transform must be a proper rigid rotation.")
    return rotation, translation


def source_reference(source):
    try:
        require(all(b64decode(source[key], validate=True) for key in ("faceReference", "featureReference")),
                "Empty source persistent reference.")
    except (Base64Error, TypeError) as error:
        raise ValueError("Invalid source persistent reference.") from error
    require(source["featureName"] == "Boss-Extrude1" and source["featureType"] == "Extrusion",
            "The required region has no expected source feature.")


def resolve(step_path, regions, frame, measurement):
    shape = measurement["read_step"](step_path)
    solids = TopExp_Explorer(shape, TopAbs_SOLID)
    require(solids.More(), "The STEP contains no solid.")
    solids.Next()
    require(not solids.More(), "The fixture STEP must contain one solid.")
    rotation, translation = frame
    transformed = []
    for candidate, _ in measurement["planar_faces"](shape):
        normal = [dot(row, candidate["normal"]) for row in rotation]
        point = [shift + axis * candidate["offsetMm"] for shift, axis in zip(translation, normal, strict=True)]
        dominant = max(range(3), key=lambda index: abs(normal[index]))
        sign = 1 if normal[dominant] > 0 else -1
        transformed.append((candidate["ocpFaceIndex"], [sign * value for value in normal],
                            sign * dot(normal, point), candidate["areaMm2"]))

    observed = {}
    for name, region in regions.items():
        source_reference(region["source"])
        locator = region["locator"]
        normal, offset, area = locator["normal"], locator["offsetMm"], locator["areaMm2"]
        require(numeric_tuple(normal) and isclose(dot(normal, normal), 1, rel_tol=0, abs_tol=1e-10) and
                type(offset) in (int, float) and isfinite(offset) and type(area) in (int, float) and
                isfinite(area) and area > 0, f"Invalid planar locator for region {name}.")
        indices = [
            index for index, n, d, a in transformed
            if all(isclose(x, y, rel_tol=0, abs_tol=1e-8) for x, y in zip(normal, n, strict=True))
            and isclose(offset, d, rel_tol=0, abs_tol=1e-4) and isclose(area, a, rel_tol=1e-5, abs_tol=0.001)
        ]
        require(indices, f"Required region {name} could not be located on the STEP.")
        require(len(indices) == 1, f"Required region {name} has ambiguous STEP candidates.")
        require(indices[0] not in observed.values(), f"Required region {name} aliases another region's STEP face.")
        observed[name] = indices[0]
    return observed


def verify(step_path, manifest_path, run, measurement):
    require(manifest_path.is_file(), "Required manifest is missing.")
    require(step_path.is_file(), "Required STEP is missing.")
    manifest_bytes = manifest_path.read_bytes()
    require(digest(manifest_bytes) == run["manifestSha256"], "Manifest fingerprint mismatch.")
    step_bytes = step_path.read_bytes()
    step_sha = digest(step_bytes)
    require(step_sha == run["stepSha256"], "STEP fingerprint mismatch.")
    manifest = json.loads(manifest_bytes, object_pairs_hook=object_fields)
    require(manifest["schema"] == "sw-agent-experimental-planar-handoff-v1", "Unsupported manifest schema.")
    require(manifest["step"]["lengthUnit"] == "mm" and manifest["step"]["sha256"] == step_sha,
            "Manifest STEP units or fingerprint do not match the verified STEP.")
    attribution = manifest["attribution"]
    require(attribution == run["attribution"] and all(attribution.get(key) for key in ("bridgeJobId", "studyId")) and
            bool(attribution.get("changeId")) != bool(attribution.get("captureSha256")),
            "Manifest attribution or required ID mismatch.")
    require(manifest["sourceNativeSha256"] == run["sourceNativeSha256"], "Source design fingerprint mismatch.")
    frame = rigid_frame(manifest["frame"])
    listed = manifest["regions"]
    ids = {region["id"]: region for region in listed}
    required = run["requiredRegions"]
    require(isinstance(required, list) and bool(required) and all(isinstance(name, str) and name for name in required) and
            len(set(required)) == len(required), "The run must identify distinct required regions.")
    require(isinstance(listed, list) and all(isinstance(name, str) and name for name in ids) and
            len(ids) == len(listed), "Manifest has malformed or duplicate region IDs.")
    require(set(required).issubset(ids), "Manifest is missing a required region.")
    with TemporaryDirectory() as directory:
        verified_snapshot = Path(directory) / "verified.step"
        verified_snapshot.write_bytes(step_bytes)
        faces = resolve(verified_snapshot, {name: ids[name] for name in required}, frame, measurement)
    require(digest(step_path.read_bytes()) == step_sha, "STEP changed while verifying its regions.")
    require(digest(manifest_path.read_bytes()) == run["manifestSha256"], "Manifest changed while verifying its regions.")
    return {"attribution": attribution, "stepSha256": step_sha, "manifestSha256": run["manifestSha256"],
            "sourceNativeSha256": run["sourceNativeSha256"], "regions": faces}


def write_split_control(step_path, destination, measurement):
    original = measurement["read_step"](step_path)
    # Rejoin both solid halves without coalescing the coplanar faces they share on the exterior.
    bounds = Bnd_Box()
    BRepBndLib.AddOptimal_s(original, bounds)
    y_min, y_max = bounds.CornerMin().Y(), bounds.CornerMax().Y()
    datum_plane = gp_Pln(gp_Pnt(0, (y_min + y_max) / 2, 0), gp_Dir(0, 1, 0))
    tool = BRepBuilderAPI_MakeFace(datum_plane, -100, 100, -100, 100).Face()
    arguments, tools = (measurement["ShapeList"]() for _ in range(2))
    arguments.Append(original)
    tools.Append(tool)
    splitter = BRepAlgoAPI_Splitter()
    splitter.SetNonDestructive(True)
    splitter.SetArguments(arguments)
    splitter.SetTools(tools)
    splitter.Build()
    require(splitter.IsDone(), "Could not generate the ambiguous region control.")
    explorer = TopExp_Explorer(splitter.Shape(), TopAbs_SOLID)
    halves = []
    while explorer.More():
        halves.append(explorer.Current())
        explorer.Next()
    require(len(halves) == 2, "The split control must partition the original solid into two halves.")
    fuse = BRepAlgoAPI_Fuse(*halves)
    require(fuse.IsDone(), "Could not rejoin the two halves.")
    result = fuse.Shape()
    initial_mass, final_mass = GProp_GProps(), GProp_GProps()
    BRepGProp.VolumeProperties_s(original, initial_mass)
    BRepGProp.VolumeProperties_s(result, final_mass)
    require(isclose(initial_mass.Mass(), final_mass.Mass(), rel_tol=1e-9, abs_tol=1e-6),
            "The ambiguity control changed the solid volume.")
    writer = STEPControl_Writer()
    printers = [(printer, printer.GetTraceLevel()) for printer in Message.DefaultMessenger_s().Printers()]
    try:
        for printer, _ in printers:
            printer.SetTraceLevel(Message_Gravity.Message_Warning)
        require(writer.Transfer(result, STEPControl_AsIs) == IFSelect_RetDone and
                writer.Write(str(destination)) == IFSelect_RetDone, "Could not persist the derived STEP control.")
    finally:
        for printer, level in printers:
            printer.SetTraceLevel(level)


def exercise_rejections(step_path, manifest_path, run, measurement):
    manifest = json.loads(manifest_path.read_bytes(), object_pairs_hook=object_fields)
    observed = {}

    def rejects(name, error_message, step, companion, record=run):
        try:
            verify(step, companion, record, measurement)
        except ValueError as error:
            require(error_message in str(error), f"{name}: produced unexpected error {error}.")
            observed[name] = str(error)
            return
        raise AssertionError(f"{name} was accepted.")

    with TemporaryDirectory() as directory:
        scratch = Path(directory)
        rejects("missingManifest", "Required manifest is missing", step_path, scratch / "absent.json")
        rejects("missingStep", "Required STEP is missing", scratch / "absent.step", manifest_path)
        stale_step = scratch / "stale.step"
        stale_step.write_bytes(step_path.read_bytes() + b"\n")
        rejects("staleStep", "STEP fingerprint mismatch", stale_step, manifest_path)
        altered = scratch / "altered.json"
        altered.write_bytes(manifest_path.read_bytes() + b"\n")
        rejects("staleManifest", "Manifest fingerprint mismatch", step_path, altered)

        def changed(name, error_message, mutate):
            variant = deepcopy(manifest)
            mutate(variant)
            data = json.dumps(variant).encode()
            altered.write_bytes(data)
            rejects(name, error_message, step_path, altered, run | {"manifestSha256": digest(data)})

        changed("missingRegion", "missing a required region", lambda value: value["regions"].pop())
        changed("aliasedRegion", "aliases another region", lambda value:
                value["regions"][1].update(locator=value["regions"][0]["locator"]))
        changed("wrongFrame", "proper rigid rotation", lambda value:
                value["frame"]["stepToFixture"].update(rotation=[[-1, 0, 0], [0, 1, 0], [0, 0, 1]]))
        changed("staleSource", "Source design fingerprint mismatch",
                lambda value: value.update(sourceNativeSha256="0" * 64))

        split_step = scratch / "split.step"
        write_split_control(step_path, split_step, measurement)
        split_hash = digest(split_step.read_bytes())
        variant = deepcopy(manifest)
        variant["step"]["sha256"] = split_hash
        side = next(region for region in variant["regions"] if region["id"].endswith("base-side-left"))
        side["locator"]["areaMm2"] /= 2
        data = json.dumps(variant).encode()
        altered.write_bytes(data)
        rejects("indistinguishableSplitFaces", "has ambiguous STEP candidates", split_step, altered,
                run | {"stepSha256": split_hash, "manifestSha256": digest(data), "requiredRegions": [side["id"]]})
    return observed


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("step", type=Path)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("run_record", type=Path)
    parser.add_argument("--exercise-negative-cases", action="store_true")
    args = parser.parse_args()
    measurement = run_path(str(Path(__file__).with_name("e3-planar-step-mapping.py")))
    try:
        run = json.loads(args.run_record.read_bytes(), object_pairs_hook=object_fields)
        result = verify(args.step, args.manifest, run, measurement)
        if args.exercise_negative_cases:
            result["negativeCases"] = exercise_rejections(args.step, args.manifest, run, measurement)
    except (KeyError, OSError, OverflowError, TypeError, ValueError) as error:
        parser.exit(1, f"Handoff rejected: {error}\n")
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
