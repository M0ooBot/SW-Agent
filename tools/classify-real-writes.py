#!/usr/bin/env python3
"""SPEC/12: classifies the real writes in a data root's change records, and derives the benchmark's weights from them.

Reads only. Prints the baseline figures per class, the everyday writes by kind and open-document count, and the WEIGHTS table that
tools/write-speed-bench.py carries. Prints no names, paths or code from the records.

  python3 tools/classify-real-writes.py /mnt/c/Users/<user>/AppData/Local/SwAgentData
"""

import argparse
import collections
import glob
import json
import re
from datetime import datetime
from pathlib import Path

HEAVY = (r"\.(InsertNetBlend2?|InsertProtrusionBlend\d?|InsertCutBlend\d?|InsertLoftRefSurface\d?|InsertBoundary\w*|"
         r"InsertProtrusionSwept\d?|InsertCurveFile\w*|LoadFile4|GetPackAndGo)\s*\(")
MANY_FILES = 5
KINDS = ("drawing", "export", "create", "assembly edit", "feature edit", "small edit", "save", "open/close/view", "inspect")
# Which benchmark writes stand for a kind of real everyday write on a route, and in what proportion.
MAPPING = {
    ("unrestricted", "drawing"): {"u-drawing-edit-pdf": 1},
    ("unrestricted", "export"): {"u-drawing-edit-pdf": 1},
    ("unrestricted", "open/close/view"): {"u-open-read-close": 1},
    ("unrestricted", "save"): {"u-part-edit-save": 1},
    ("unrestricted", "feature edit"): {"u-part-edit-save": 1},
    ("unrestricted", "create"): {"u-part-edit-save": 1},
    ("unrestricted", "inspect"): {"u-assembly-inspect": 1},
    ("unrestricted", "assembly edit"): {"u-assembly-edit-save": 1},
    ("unrestricted", "small edit"): {"u-assembly-edit-save": 1},
    ("checked", "save"): {"c-first-save": 1},
    ("checked", "export"): {"c-export-step": 1},
    ("checked", "drawing"): {"c-export-step": 1},
    ("checked", "create"): {"c-create-part": 1},
    ("checked", "small edit"): {"c-part-dimension": 1, "c-loaded-part-dimension": 1},
    ("checked", "feature edit"): {"c-part-dimension": 1},
    ("checked", "assembly edit"): {"c-assembly-suppress": 1},
    ("checked", "inspect"): {"c-assembly-suppress": 1},
    ("checked", "open/close/view"): {"c-part-dimension": 1},
}


def level(documents):
    """The benchmark's open-document level for a count: 0-7 as 1, 8-29 as 15, 30 or more as 50."""
    return 1 if documents < 8 else 15 if documents < 30 else 50


def parse(stamp):
    return datetime.fromisoformat(re.sub(r"(\.\d{6})\d+", r"\1", stamp.replace("Z", "+00:00")))


def files(record):
    found = {str(path).lower() for path in record["original"].get("targets") or []}
    documents = record["report"].get("documents")
    if isinstance(documents, dict):
        for key in ("saved", "opened", "closed", "wroteCopies", "savedOrDiscarded", "dirtied", "changed"):
            for item in documents.get(key) or []:
                path = item.get("path") if isinstance(item, dict) else item
                if path:
                    found.add(str(path).lower())
    return found


def group(record):
    if re.search(HEAVY, record["code"]):
        return "heavy"
    return "many files" if len(files(record)) >= MANY_FILES else "everyday"


def hidden_batch(record):
    """An extension job, or a batch the report does not show: five or more files named by a script that opens files (those opened
    and closed inside the script are not in the report). docs/spikes/write-real-gap.md picked these by hand: 18 and 18."""
    if record["extension"]:
        return "extension job"
    named = {name.lower() for name in re.findall(r'[^\\"]+\.sld(?:prt|asm|drw)', record["code"], re.I)}
    return "batch by text" if len(named) >= MANY_FILES and re.search(r"OpenDoc\d", record["code"]) else None


def drawing(code):
    return bool(re.search(r"DrawingDoc|GetFirstView|GetNextView|\.slddrw|EditSheet", code, re.I))


def kind(record):
    """The first matching kind, by the text of the snippet."""
    code = record["code"]
    if re.search(r'Kit\.Docs\.Export|GetExportFileData|\.(step|stp|stl|pdf|dxf|3mf)"', code, re.I) and \
            re.search(r"Export|SaveAs|SaveAs3|SaveToFile", code):
        return "drawing" if drawing(code) else "export"
    if drawing(code) and re.search(r"SetPosition|Insert|Create|Delete|SetText|Save|Scale|Layer|Note", code):
        return "drawing"
    if record["original"].get("newDocument") or re.search(r"\.NewDocument|NewPart\(", code):
        return "create"
    if re.search(r"AddMate|AddComponent|CreateMate|SetTransformAndSolve|\.Transform2\s*=|SetSuppression2|AlignMate|CreateMateData|"
                 r"FixComponent|UnfixComponent|SetComponent", code):
        return "assembly edit"
    if re.search(r"Feature(Extrusion|Cut|Revolve|Fillet)|HoleWizard|InsertMirrorFeature|InsertRefPlane|InsertMoveCopyBody|InsertFeature|"
                 r"InsertCombine|InsertSplit|InsertPart|InsertMirror|InsertSketch|Insert3DSketch|CreateLine|CreateCircle|CreateSpline|"
                 r"InsertDelete|InsertCompositeCurve|FeatureLinear|FeatureCircular", code):
        return "feature edit"
    if re.search(r"SetSystemValue|SetValue3|\.SystemValue\s*=|SetMaterialPropertyName|CustomPropertyManager.*(Add|Set)|\.Add3\(|"
                 r"\.Set2\(|Equation|MaterialPropertyValues|SetUserPreference|SetVisibility|BlankSketch|HideBodies|HideComponent|"
                 r"SetSuppression|EditSuppress|EditDelete|DeleteSelection|\.Name\s*=", code):
        return "small edit"
    if re.search(r"Kit\.Docs\.(FirstSave|SaveOpen)|\.Save3\(|\.SaveAs\d?\(", code):
        return "save"
    if re.search(r"CloseDoc|QuitDoc|OpenDoc\d|ActivateDoc|ShowNamedView|ViewZoom", code):
        return "open/close/view"
    return "inspect"


def read(root, since, until):
    """Snippet writes in the window that reached Acting and finished."""
    records = []
    for path in glob.glob(str(Path(root) / "changes" / "*.json")):
        try:
            data = json.loads(Path(path).read_text(encoding="utf-8-sig"))
        except (OSError, ValueError):
            continue
        stages = {}
        for stage in data.get("stages") or []:
            stages.setdefault(stage["stage"], parse(stage["at"]))
        if data.get("tool") != "sw_run_snippet" or not since <= data["started"] < until or not {"acting", "done"} <= set(stages):
            continue
        original = (data.get("request") or {}).get("original") or {}
        documents = ((data.get("approval") or {}).get("plan") or {}).get("documents")
        route = "checked" if original.get("writeContract") == "agent-v1" else \
            "unrestricted" if original.get("effects") == "unrestricted" else "other"
        records.append(dict(original=original, code=original.get("code") or "", report=data.get("report") or {}, stages=stages,
                            route=route, documents=len(documents) if isinstance(documents, list) else None,
                            extension=(data.get("request") or {}).get("extension")))
    return records


def weights(records):
    """Real everyday writes per (level, benchmark write). Checked records do not say how many documents were open: they are
    spread over the levels as all unrestricted everyday writes are."""
    everyday = [r for r in records if group(r) == "everyday"]
    known = [level(r["documents"]) for r in everyday if r["route"] == "unrestricted" and r["documents"] is not None]
    shares = {at: count / len(known) for at, count in collections.Counter(known).items()} if known else {}
    total = collections.defaultdict(float)
    for record in everyday:
        writes = MAPPING.get((record["route"], kind(record)))
        if not writes:
            continue
        at = {level(record["documents"]): 1.0} if record["route"] == "unrestricted" and record["documents"] is not None else shares
        for name, part in writes.items():
            for where, share in at.items():
                total[where, name] += share * part / sum(writes.values())
    return dict(total)


def quantile(values, p):
    ordered = sorted(values)
    if not ordered:
        return float("nan")
    position = (len(ordered) - 1) * p
    low = int(position)
    return ordered[low] + (ordered[min(low + 1, len(ordered) - 1)] - ordered[low]) * (position - low)


# SW-Agent's own work inside the stretch the script runs in, checked writes only, measured on a build with a phase log.
IN_STAGE = {"export": 1.2, "create": 1.7, "save": 0.6}
IN_STAGE_OTHER = 0.8
# New (c50e1e3d) over old (7303395) SW-Agent time by kind, from the run in docs/spikes/write-speed-final.md.
RATIO = dict(drawing=0.46, unrestricted=0.64, export=0.21, save=0.15, create=0.28, dim=0.61, assembly=0.08)
# The script stage new over old for checked writes, same run, by the same kinds: used only for that variant.
CHECKED_SCRIPT = dict(export=3.5 / 10.8, save=1.3 / 5.3, create=2.7 / 3.2, dim=0.6 / 0.65, assembly=0.6 / 2.4)


def times(record):
    """(total, script stage, the rest) in seconds: the script stage runs from acting to the next stage."""
    stages = record["stages"]
    total = (stages["done"] - stages.get("queued", min(stages.values()))).total_seconds()
    after = [stages[n] for n in ("verifying", "needs_recovery", "restore_pending", "done") if n in stages]
    script = (min(at for at in after if at >= stages["acting"]) - stages["acting"]).total_seconds()
    return total, script, total - script


def net_script(record):
    inside = 0 if record["route"] == "unrestricted" else IN_STAGE.get(kind(record), IN_STAGE_OTHER)
    return max(0, times(record)[1] - inside)


def checked_kind(record):
    return {"export": "export", "drawing": "export", "save": "save", "create": "create", "assembly edit": "assembly",
            "inspect": "assembly"}.get(kind(record), "dim")


def projected(record, drawings=None, unsaved=None, checked_scripts=False):
    """The record's total with the new build's SW-Agent time. drawings: (alone, with more open) in place of one ratio;
    unsaved: the ratio for unrestricted writes that had unsaved copies; checked_scripts: scale those scripts too."""
    total, script, rest = times(record)
    if record["route"] != "unrestricted":
        ratio = RATIO[checked_kind(record)]
        if checked_scripts:
            script *= CHECKED_SCRIPT[checked_kind(record)]
    elif kind(record) == "drawing":
        ratio = RATIO["drawing"] if drawings is None else drawings[0 if record["documents"] in (None, 0, 1) else 1]
    else:
        ratio = RATIO["unrestricted"]
    if unsaved is not None and record["route"] == "unrestricted" and (record["report"].get("copies") or {}).get("live"):
        ratio = unsaved
    return script + ratio * rest


def figures(label, values):
    share = lambda limit: 100 * sum(v <= limit for v in values) / len(values)
    print(f"{label:52s} n={len(values):4d} median {quantile(values, 0.5):5.1f} p90 {quantile(values, 0.9):5.1f}"
          f"  <=3s {share(3):3.0f}%  <=10s {share(10):3.0f}%")


def floor(records):
    """docs/spikes/write-real-gap.md section 8: the split of the everyday writes' time, the scripts by what they do, and the
    projection with its variants. Prints figures only."""
    chosen = [r for r in records if group(r) == "everyday" and not hidden_batch(r)]
    figures("total", [times(r)[0] for r in chosen])
    figures("script stage", [times(r)[1] for r in chosen])
    figures("script stage less SW-Agent in it (estimate)", [net_script(r) for r in chosen])
    figures("SW-Agent (total less script stage)", [times(r)[2] for r in chosen])
    for route in ("checked", "unrestricted"):
        figures(f"script, {route}", [net_script(r) for r in chosen if r["route"] == route])
    opens = lambda r: bool(re.search(r"OpenDoc\d|Kit\.Docs\.Open", r["code"]))
    rebuilds = lambda r: "ForceRebuild3" in r["code"]
    walks = lambda r: bool(re.search(r"GetNextFeature|GetBodies|GetMassProperties|GetNextSubFeature|GetComponents", r["code"]))
    for label, test in (("opens files", opens), ("forces a rebuild", rebuilds), ("both", lambda r: opens(r) and rebuilds(r)),
                        ("neither", lambda r: not opens(r) and not rebuilds(r)), ("walks", walks),
                        ("none of the three", lambda r: not (opens(r) or rebuilds(r) or walks(r)))):
        figures(f"script, {label}", [net_script(r) for r in chosen if test(r)])
    print("projection, not a measurement:")
    for label, options in (("as recorded", None), ("one ratio per kind", {}),
                           ("drawings 1.30 alone, 0.22 with more open", dict(drawings=(1.30, 0.22))),
                           ("no gain for writes with unsaved copies", dict(unsaved=1.0)),
                           ("checked scripts faster too", dict(checked_scripts=True))):
        figures(label, [times(r)[0] if options is None else projected(r, **options) for r in chosen])


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("root", help="the data root that holds changes/")
    parser.add_argument("--since", default="2026-12-07")
    parser.add_argument("--until", default="2026-12-24")
    parser.add_argument("--floor", action="store_true", help="the script's floor and the projection (write-real-gap.md section 8)")
    args = parser.parse_args(argv)
    records = read(args.root, args.since, args.until)
    if args.floor:
        floor(records)
        return

    def row(label, chosen):
        total = [(r["stages"]["done"] - r["stages"]["queued"]).total_seconds() for r in chosen]
        print(f"{label:34s} n={len(chosen):4d} total {quantile(total, 0.5):6.1f} / {quantile(total, 0.9):6.1f}")

    print(f"{len(records)} writes reached Acting and finished, {args.since} to {args.until} (seconds, median / p90)")
    for name in ("everyday", "heavy", "many files"):
        for route in ("checked", "unrestricted", "other"):
            chosen = [r for r in records if group(r) == name and r["route"] == route]
            if chosen:
                row(f"{name}, {route}", chosen)
        row(f"{name}, all routes", [r for r in records if group(r) == name])
    everyday = [r for r in records if group(r) == "everyday"]
    print("\nTaken out of the everyday writes for the corrected baseline (the weights above are not changed by this):")
    for name in ("extension job", "batch by text"):
        row(name, [r for r in everyday if hidden_batch(r) == name])
    row("everyday, corrected", [r for r in everyday if not hidden_batch(r)])
    print("\nEveryday writes by kind: count, and for unrestricted by level of open documents (1 / 15 / 50)")
    for route in ("checked", "unrestricted"):
        for name in KINDS:
            chosen = [r for r in everyday if r["route"] == route and kind(r) == name]
            if not chosen:
                continue
            at = collections.Counter(level(r["documents"]) for r in chosen if r["documents"] is not None)
            print(f"{route:13s} {name:16s} {len(chosen):4d}" + (f"   {at[1]} / {at[15]} / {at[50]}" if route == "unrestricted" else ""))
    print("\nWEIGHTS = {")
    for (where, name), weight in sorted(weights(records).items()):
        print(f'    ({where}, "{name}"): {weight:.1f},')
    print("}")


if __name__ == "__main__":
    main()
