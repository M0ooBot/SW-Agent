#!/usr/bin/env python3
"""Verify a public SW-Agent study variant from its durable receipt and an independent OCP import."""

import argparse
from copy import deepcopy
from datetime import datetime, timezone
from hashlib import sha256
import json
from math import isclose, isfinite
from pathlib import Path, PureWindowsPath
import re
from runpy import run_path
from tempfile import TemporaryDirectory

from OCP.BRepBndLib import BRepBndLib
from OCP.BRepGProp import BRepGProp
from OCP.Bnd import Bnd_Box
from OCP.GProp import GProp_GProps

here = Path(__file__).resolve().parent
measurement = run_path(str(here / "e3-planar-step-mapping.py"))
handoff = run_path(str(here / "e3-verify-step-handoff.py"))
require = handoff["require"]
object_fields = handoff["object_fields"]
numeric_tuple = handoff["numeric_tuple"]


def digest(data):
    return sha256(data).hexdigest().upper()


def parse(data):
    return json.loads(data, object_pairs_hook=object_fields)


def hex_digest(value):
    require(isinstance(value, str) and re.fullmatch(r"[0-9a-fA-F]{64}", value), "Malformed SHA-256 fingerprint.")
    return value.upper()


def windows_identity(value):
    names = {name.lower(): number for name, number in value.items()}
    require(set(names) == {"volume", "low", "high"} and
            all(type(number) is int and 0 <= number < 2**64 for number in names.values()) and
            (names["low"] or names["high"]), "Missing or invalid file identity.")
    return names


def utc_ticks(value):
    match = re.fullmatch(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?(Z|[+-]\d\d:\d\d)", value)
    require(match is not None, "Invalid SolidWorks start timestamp.")
    stamp, fraction, zone = match.groups()
    time = datetime.fromisoformat(stamp + zone.replace("Z", "+00:00")).astimezone(timezone.utc)
    epoch = datetime(1, 1, 1, tzinfo=timezone.utc)
    delta = time - epoch
    return (delta.days * 86400 + delta.seconds) * 10**7 + int((fraction or "").ljust(7, "0"))


def near(left, right, limit=0.0001):
    return isclose(left, right, rel_tol=0, abs_tol=limit)


def vector_near(left, right):
    return numeric_tuple(left) and all(near(a, b) for a, b in zip(left, right, strict=True))


def verify(step_path, geometry_path, capture_path, receipt, request, *, expected_dimensions=None, expected_volume=None):
    require(step_path.is_file(), "Required STEP is missing.")
    require(geometry_path.is_file(), "Required geometry manifest is missing.")
    require(capture_path.is_file(), "Required source capture manifest is missing.")
    step_bytes = step_path.read_bytes()
    geometry_bytes = geometry_path.read_bytes()
    capture_bytes = capture_path.read_bytes()
    step_hash, geometry_hash, capture_hash = map(digest, (step_bytes, geometry_bytes, capture_bytes))
    require(step_hash == hex_digest(receipt["stepSha256"]), "STEP fingerprint mismatch.")
    require(geometry_hash == hex_digest(receipt["manifestSha256"]), "Geometry manifest fingerprint mismatch.")
    require(capture_hash == hex_digest(receipt["captureSha256"]) == hex_digest(request["captureSha256"]),
            "Capture fingerprint mismatch.")
    geometry, capture = parse(geometry_bytes), parse(capture_bytes)
    require(receipt["status"] == "ok" and geometry["schemaVersion"] == capture["schemaVersion"] == 1 and
            capture["verified"] and capture["capturePublished"] and capture["originalsPreserved"] and capture["authorizeVariants"],
            "The public outcome or underlying capture was not verified and authorized.")
    require(geometry["units"] == "mm" and hex_digest(geometry["stepSha256"]) == step_hash and
            hex_digest(geometry["captureSha256"]) == capture_hash, "The companion artifact units or bound fingerprint mismatches.")
    jobs = ("serviceJobId", "changeId", "captureJobId", "captureChangeId")
    require(all(geometry[key] == receipt[key] and geometry[key] for key in
                (*jobs, "clientId", "studyId", "initiatingSessionId") if key != "initiatingSessionId") and
            geometry.get("initiatingSessionId") == receipt.get("initiatingSessionId") and
            geometry["captureJobId"] == request["captureJobId"] == capture["serviceJobId"] and
            geometry["captureChangeId"] == capture["changeId"] and
            all(geometry[key] == capture[key] for key in ("clientId", "studyId")) and
            geometry["changeId"] == "c_" + geometry["serviceJobId"][2:] and
            geometry["captureChangeId"] == "c_" + geometry["captureJobId"][2:] and
            geometry["serviceJobId"] != geometry["captureJobId"], "Public service or capture attribution mismatch.")
    capture_root = PureWindowsPath(capture["runFolder"])
    run = capture_root / ("variant-" + geometry["serviceJobId"])
    require(PureWindowsPath(capture["manifest"]) == PureWindowsPath(receipt["captureManifest"]) == capture_root / "capture.json" and
            PureWindowsPath(receipt["stepPath"]) == run / "variant.step" and
            PureWindowsPath(receipt["manifest"]) == run / "geometry.json",
            "The durable artifact paths do not belong to one immutable run.")
    require(windows_identity(capture["runFolderIdentity"]) == windows_identity(receipt["runFolderIdentity"]) ==
            windows_identity(geometry["runFolderIdentity"]) and
            windows_identity(receipt["captureManifestIdentity"]) == windows_identity(geometry["captureManifestIdentity"]),
            "The source capture or run directory identity mismatches.")
    geometry_instance = geometry["instance"]["pid"], utc_ticks(geometry["instance"]["start"])
    require(geometry_instance == (receipt["pid"], int(receipt["startUtcTicks"])) and
            geometry_instance != (capture["sourcePid"], int(capture["sourceStartUtcTicks"])) and
            geometry["solidWorksRevision"] == receipt["solidWorksRevision"],
            "The geometry does not identify the dedicated SolidWorks generation.")

    target = request["partLeaf"].casefold()
    require(target == geometry["partLeaf"].casefold() == receipt["partLeaf"].casefold(), "Native part selection mismatch.")
    parts = [part for part in capture["nativeParts"] if PureWindowsPath(part["capturedPath"]).name.casefold() == target]
    require(len(parts) == 1, "The capture did not uniquely identify the native part.")
    part = parts[0]
    original = [item for item in capture["originalInputs"] if PureWindowsPath(item["path"]) == PureWindowsPath(part["source"])]
    require(len(original) == 1 and hex_digest(original[0]["liveSha256"]) == hex_digest(geometry["capturedNativeSha256"]) ==
            hex_digest(receipt["capturedNativeSha256"]) and hex_digest(geometry["variantNativeSha256"]) ==
            hex_digest(receipt["variantNativeSha256"]) and geometry["variantNativeSha256"] != geometry["capturedNativeSha256"],
            "Captured or rebuilt design fingerprint mismatch.")
    dimension = request["dimensionMetres"]
    require(part["drivingDimension"] == geometry["drivingDimension"] == "D1@Boss-Extrude1" and
            part["liveDimensionMetres"] == geometry["capturedDimensionMetres"] == receipt["capturedDimensionMetres"] and
            dimension == geometry["variantDimensionMetres"] == receipt["variantDimensionMetres"] and
            .010 <= dimension <= .060, "The measured native dimension is missing or mismatched.")

    datum = geometry["datum"]
    require(datum == request["datum"] and datum["profile"] == "offset-firewall-box-v1" and
            datum["planeId"] and datum["datumId"] and numeric_tuple(datum["originMm"]) and
            geometry["axisConvention"] == "+Z forward, +Y up, -X starboard", "The fixed datum declaration or aircraft axes mismatch.")
    origin = datum["originMm"]
    transform = geometry["stepToAircraft"]
    rotation = [[1, 0, 0], [0, 1, 0], [0, 0, 1]]
    translation = transform["translationMm"]
    require(transform["rotation"] == [coordinate for row in rotation for coordinate in row] and
            vector_near(translation, [-coordinate for coordinate in origin]),
            "STEP frame transform does not register the fixed aircraft datum and axes.")

    regions = {region["regionId"]: region for region in geometry["regions"]}
    requested = request["requiredRegions"]
    require(len(requested) > 0 and len(requested) == len(set(requested)) and
            len(regions) == len(geometry["regions"]) and set(requested) == set(regions),
            "The companion is missing a required region or contains duplicate or unexpected regions.")
    require(len({region["faceReference"] for region in regions.values()}) == len(regions),
            "The companion uses an aliased native face reference.")

    with TemporaryDirectory() as directory:
        verified_snapshot = Path(directory) / "pinned.step"
        verified_snapshot.write_bytes(step_bytes)
        located = handoff["resolve"](verified_snapshot, {key: {"source": region, "locator": region["locator"]}
                                     for key, region in regions.items()}, (rotation, translation), measurement)
        shape = measurement["read_step"](verified_snapshot)
        bounds = Bnd_Box()
        BRepBndLib.AddOptimal_s(shape, bounds)
        x_min, y_min, z_min = bounds.CornerMin().Coord()
        x_max, y_max, z_max = bounds.CornerMax().Coord()
        width, height, depth = x_max - x_min, y_max - y_min, z_max - z_min
        require(near(depth, dimension * 1000), "Independent STEP depth disagrees with the requested dimension.")
        require(vector_near(origin, [(x_max + x_min) / 2, (y_max + y_min) / 2, z_min]),
                "Independent STEP geometry disagrees with the fixed firewall datum.")
        mass = GProp_GProps()
        BRepGProp.VolumeProperties_s(shape, mass)
        volume = mass.Mass()
        require(near(volume, width * height * depth, limit=0.01), "Independent STEP volume does not match the rectangular profile.")
        if expected_dimensions is not None:
            require(vector_near([width, height, depth], expected_dimensions),
                    "Independent STEP dimensions disagree with the externally recorded fixture dimensions.")
        if expected_volume is not None:
            require(near(volume, expected_volume, limit=0.01),
                    "Independent STEP volume disagrees with the externally recorded fixture volume.")
        expect = {
            "base-cap-near": ([0, 0, 1], 0, width * height),
            "base-cap-far": ([0, 0, 1], depth, width * height),
            "base-side-left": ([1, 0, 0], width / 2, height * depth),
            "base-side-right": ([1, 0, 0], -width / 2, height * depth),
        }
        for name, region in regions.items():
            normal, offset, area = expect[name]
            locator = region["locator"]
            require(vector_near(locator["normal"], normal) and near(locator["offsetMm"], offset) and
                    isclose(locator["areaMm2"], area, abs_tol=.001, rel_tol=1e-5),
                    f"Region {name} does not identify its expected aircraft-frame surface.")
    for path, expected in ((step_path, step_hash), (geometry_path, geometry_hash), (capture_path, capture_hash)):
        require(digest(path.read_bytes()) == expected, f"{path.name} changed during independent verification.")
    return {key: geometry[key] for key in (*jobs, "clientId", "studyId", "initiatingSessionId")} | {
        "stepSha256": step_hash, "geometrySha256": geometry_hash, "captureSha256": capture_hash,
        "dimensionsMm": [width, height, depth], "volumeMm3": volume, "fixedDatum": datum,
        "stepToAircraft": transform, "resolvedOcpFaces": located,
    }


def exercise(step_path, geometry_path, capture_path, receipt, request, measured, *, expected_dimensions=None, expected_volume=None):
    geometry = parse(geometry_path.read_bytes())
    regions = geometry["regions"]
    require(len(regions) >= 2 and "base-side-left" in request["requiredRegions"],
            "Negative fixture checks require two or more regions including the left side.")
    refused = {}

    def reject(name, contains, step=step_path, companion=geometry_path, capture=capture_path,
               outcome=receipt, original_request=request, dimensions=expected_dimensions, volume=expected_volume):
        try:
            verify(step, companion, capture, outcome, original_request,
                   expected_dimensions=dimensions, expected_volume=volume)
        except ValueError as error:
            require(contains in str(error), f"{name} returned unexpected error {error}.")
            refused[name] = str(error)
            return
        raise AssertionError(f"{name} was accepted.")

    measured_width, measured_height, measured_depth = measured["dimensionsMm"]
    reject("wrongExpectedCrossSection", "externally recorded fixture dimensions",
           dimensions=[measured_width + 1, measured_height, measured_depth])
    reject("wrongExpectedVolume", "externally recorded fixture volume", volume=measured["volumeMm3"] + 1)

    with TemporaryDirectory() as directory:
        scratch = Path(directory)
        absent = scratch / "absent"
        reject("missingStep", "Required STEP is missing", step=absent)
        reject("missingGeometry", "Required geometry manifest is missing", companion=absent)
        reject("missingCapture", "Required source capture manifest is missing", capture=absent)
        for name, path, key, error in (
            ("staleStep", step_path, "step", "STEP fingerprint mismatch"),
            ("staleGeometry", geometry_path, "companion", "Geometry manifest fingerprint mismatch"),
            ("staleCapture", capture_path, "capture", "Capture fingerprint mismatch"),
        ):
            stale = scratch / path.name
            stale.write_bytes(path.read_bytes() + b"\n")
            reject(name, error, **{key: stale})

        edited = scratch / "edited.json"

        def changed(name, error, mutate, step=step_path, outcome=receipt, original_request=request):
            modified = deepcopy(geometry)
            mutate(modified)
            data = json.dumps(modified).encode()
            edited.write_bytes(data)
            reject(name, error, step, edited, outcome=outcome | {"manifestSha256": digest(data)},
                   original_request=original_request)

        changed("missingRegion", "missing a required region", lambda value: value["regions"].pop())
        changed("aliasRegion", "aliases another region", lambda value:
                value["regions"][1].update(locator=value["regions"][0]["locator"]))
        changed("unsupportedFrame", "frame transform", lambda value:
                value["stepToAircraft"].update(rotation=[-1, 0, 0, 0, 1, 0, 0, 0, 1]))
        changed("wrongSourceDesign", "design fingerprint mismatch",
                lambda value: value.update(capturedNativeSha256="0" * 64))
        changed("wrongAttribution", "attribution mismatch", lambda value: value.update(studyId="different-study"))
        changed("wrongDatum", "datum declaration", lambda value: value["datum"].update(originMm=[0, 0, 0]))

        split_step = scratch / "split.step"
        handoff["write_split_control"](step_path, split_step, measurement)
        split_hash = digest(split_step.read_bytes())
        side = "base-side-left"

        def split_face(value):
            region = next(region for region in value["regions"] if region["regionId"] == side)
            region["locator"]["areaMm2"] /= 2
            value.update(stepSha256=split_hash, regions=[region])

        changed("ambiguousSplitRegion", "has ambiguous STEP candidates", split_face, step=split_step,
                outcome=receipt | {"stepSha256": split_hash}, original_request=request | {"requiredRegions": [side]})
    return refused


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("step", type=Path)
    parser.add_argument("geometry", type=Path)
    parser.add_argument("capture", type=Path)
    parser.add_argument("receipt", type=Path)
    parser.add_argument("request", type=Path)
    parser.add_argument("--expected-dimensions-mm", type=float, nargs=3, metavar=("X", "Y", "Z"),
                        help="Independent fixture extents, ordered X Y Z in the aircraft frame.")
    parser.add_argument("--expected-volume-mm3", type=float, help="Independent fixture solid volume.")
    parser.add_argument("--exercise-negative-cases", action="store_true")
    args = parser.parse_args()
    try:
        receipt = parse(args.receipt.read_bytes())
        request = parse(args.request.read_bytes())
        expectations = {"expected_dimensions": args.expected_dimensions_mm, "expected_volume": args.expected_volume_mm3}
        if args.expected_dimensions_mm is not None:
            require(all(isfinite(value) and value > 0 for value in args.expected_dimensions_mm),
                    "Expected fixture dimensions must be finite and positive.")
        if args.expected_volume_mm3 is not None:
            require(isfinite(args.expected_volume_mm3) and args.expected_volume_mm3 > 0,
                    "Expected fixture volume must be finite and positive.")
        result = verify(args.step, args.geometry, args.capture, receipt, request, **expectations)
        if args.exercise_negative_cases:
            result["negativeCases"] = exercise(args.step, args.geometry, args.capture, receipt, request, result, **expectations)
    except (AssertionError, KeyError, OSError, OverflowError, TypeError, ValueError) as error:
        parser.exit(1, f"Handoff rejected: {error}\n")
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
