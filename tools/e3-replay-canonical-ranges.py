#!/usr/bin/env python3
"""Replay SPEC/10 R1 from the archived turn journals, without starting SolidWorks.

The journals contain complete Exact content and raw native intervals. The absolute
read supplies the candidate support endpoints. Runtime tests and the native rerun
cover the clamped knot vector and evaluated endpoints, which are unavailable here.
"""
import argparse
import hashlib
import json
import re
import struct
from pathlib import Path, PureWindowsPath


JOURNALS = (
    ("efbed6feb00e4c", "90ac08ed0e10632e16869381ca7b6241f5b2927dba6238217782c2edd39a1d9f", "fullDepthRebuild"),
    ("8acc32db054640", "22cc612b9b30d5ca3f361c063db43e7e8ff96367cb18e8d009c43ad70d8543df", "fullDepthRebuildOnly"),
    ("70c71b05368542", "047ef804921f122c739ab92af069237d5968f56fdc9eb2408df1e1fb3383024d", "fullDepthRebuildOnly"),
    ("4b7a9672385640", "7e6f5e63298cdb4008df366a3105d999449d04a30c38d357b1d9c5aaa672639c", "fullDepthRebuild"),
)
MODEL_SPACE = "plane|1|0|0|0|1|0|0|0|1|0|0|0|1|0|0|0"
SKETCH = "Tooth Space Sketch"
NATIVE_RANGE = re.compile(r"(?P<prefix>\|bspline\|\d+\|)(?P<start>[^|]+)\|(?P<end>[^|]+)")


def observed_ranges(snapshot):
    result = {}
    for row in snapshot["rawRanges"]:
        ids = row["segmentId0"], row["segmentId1"]
        if row["sketch"] == SKETCH and row["range"] == "native" and ids in ((1, 2), (3, 4)):
            assert ids not in result
            result[ids] = tuple(struct.unpack(">d", bytes.fromhex(row[key]))[0] for key in ("startBits", "endBits"))
    assert set(result) == {(1, 2), (3, 4)}
    return result


def read_content(snapshot, has_gear_sketch):
    serialized = snapshot["exactContent"]
    assert hashlib.sha256(serialized.encode()).hexdigest() == snapshot["exactContentSha256"]
    content = json.loads(serialized)
    if has_gear_sketch:
        rows = content["Structure"]["Sketches"]
        assert rows[rows.index(f"sketch|{SKETCH}") + 1] == MODEL_SPACE
    return content


def project_ranges(rows, zero_origin, support):
    zero_fields = tuple(round(value, 12) for value in zero_origin)
    support_fields = "|".join(str(round(value, 12)) for value in support)

    def canonicalize(match):
        if (float(match["start"]), float(match["end"])) != zero_fields:
            return match[0]
        return match["prefix"] + support_fields

    return [NATIVE_RANGE.sub(canonicalize, row) for row in rows]


def replay(root, run, checksum, rebuilt):
    journal = root / f"e3seededturn{run}-output" / "seeded-turn.ndjson"
    raw = journal.read_bytes()
    assert hashlib.sha256(raw).hexdigest() == checksum
    records = (json.loads(line) for line in raw.decode("utf-8-sig").splitlines())
    parts = {}
    for record in records:
        if record["kind"] != "part":
            continue
        data = record["data"]
        if data["boundary"] in ("baseline", rebuilt):
            key = (data["boundary"], PureWindowsPath(data["path"]).name)
            assert key not in parts
            parts[key] = data["part"]

    for part_name in ("Layout.sldprt", "P.sldprt"):
        assert read_content(parts["baseline", part_name], part_name == "P.sldprt") == read_content(
            parts[rebuilt, part_name], part_name == "P.sldprt")

    before = parts["baseline", "W.sldprt"]
    after = parts[rebuilt, "W.sldprt"]
    initial, rebuilt_content = read_content(before, True), read_content(after, True)
    assert initial != rebuilt_content
    before_ranges, after_ranges = observed_ranges(before), observed_ranges(after)
    support = after_ranges[1, 2]
    zero_origin = (0, support[1] - support[0])
    assert all(value == zero_origin for value in before_ranges.values())
    assert all(value == support for value in after_ranges.values())

    rows = initial["Structure"]["Sketches"]
    canonical = project_ranges(rows, zero_origin, support)
    changed = sum(old != new for old, new in zip(rows, canonical, strict=True))
    initial["Structure"]["Sketches"] = canonical
    assert changed == 12 and initial == rebuilt_content

    # Change one end of an archived flank. A range with that trim must remain raw.
    trimmed_rows = rows.copy()
    flank = next(index for index, row in enumerate(rows) if row.startswith("spline|"))
    trimmed_rows[flank] = NATIVE_RANGE.sub(
        lambda match: f"{match['prefix']}{match['start']}|{float(match['end']) - 0.01:.12g}", rows[flank])
    projected = project_ranges(trimmed_rows, zero_origin, support)
    assert projected[flank] == trimmed_rows[flank]
    initial["Structure"]["Sketches"] = projected
    assert initial != rebuilt_content
    print(f"{run} {checksum}: pre-fix wheel unequal; canonical content equal ({changed} rows); moved trim unequal")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path, help="the archived SwAgentSpikes directory")
    args = parser.parse_args()
    for journal in JOURNALS:
        replay(args.root, *journal)


if __name__ == "__main__":
    main()

