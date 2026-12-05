"""Qualify a single approved close of four real heavy gears from one Debug fixture creation."""

from concurrent.futures import ThreadPoolExecutor
from dataclasses import replace
import json
import os
from pathlib import Path
import re
from runpy import run_path
from subprocess import run
from time import monotonic
from uuid import uuid4


TOOLS = Path(__file__).resolve().parent
GROUP = ("Bevel20", "Bevel35", "Crown40", "Crown55")


def require(ok, error):
    if not ok:
        raise RuntimeError(str(error))


def write(path, value):
    with path.open("x", encoding="utf-8") as stream:
        json.dump(value, stream, indent=2, allow_nan=False)
        stream.write("\n")


def confirm_group(plan, origin, artifacts):
    ordered = [plan["artifact"], *plan.get("additionalArtifacts", [])]
    require(plan.get("route") == "owned-untitled-document-close" and plan["requiresApproval"] is True and
            not plan.get("retainedArtifacts") and
            plan["request"]["priorChangeId"] == origin and
            plan["request"]["artifactRefs"] == [item["artifactRef"] for item in artifacts] and ordered == artifacts,
            "The tray confirmation did not bind all four exact heavy artifacts under one origin.")


def verify_closed_group(direct, replay, ledger, artifacts):
    ids = [item["artifactRef"] for item in artifacts]
    require(direct == replay and direct.get("ok") is True and direct["stage"] == "verified" and
            direct["outcome"] == "success" and direct["actDispatched"] is True and
            direct["route"] == "owned-untitled-document-close" and not direct.get("retainedArtifacts") and
            direct["changeId"] == ledger["id"] and direct["planHash"] == ledger["approval"]["planHash"] and
            ledger["stages"][-1]["stage"] == "done" and ledger["outcome"] == "success",
            "The public cleanup and its durable review did not verify the exact normal route.")
    require([row["artifactRef"] for row in direct["artifacts"]] == ids and
            all(row["disposition"] == "closed" for row in direct["artifacts"]) and
            [row["document"] for row in direct["artifacts"]] == [item["document"] for item in artifacts],
            "Cleanup did not verify closure of the complete ordered originating scope.")
    checkpoints = direct["checkpoints"]
    require(len(checkpoints) == len(ids) and
            len({checkpoint["copyPath"].casefold() for checkpoint in checkpoints}) == len(ids) and
            [checkpoint["document"] for checkpoint in checkpoints] == [item["document"] for item in artifacts] and
            all(re.fullmatch(r"[a-fA-F0-9]{64}", checkpoint["sha256"]) for checkpoint in checkpoints),
            "Cleanup did not retain four separate verified native backups.")


def heavy_designs(load_fixture, crown_shaft_angle):
    bevel = load_fixture("bevel").spec
    crown = load_fixture("crown").spec
    crown_mate = int(crown.mate_teeth)
    crowns = []
    for teeth in (40, 55):
        angle = crown_shaft_angle(teeth, crown_mate)
        require(angle is not None, f"A {teeth}:{crown_mate} tooth pair cannot make the required crown gear.")
        crowns.append(replace(crown, teeth=str(teeth), shaft_angle=format(angle, ".15g")))
    return (replace(bevel, teeth="20", mate_teeth="35"),
            replace(bevel, teeth="35", mate_teeth="20"), *crowns)


def qualify_heavy_cleanup(args, driver, client, app, pq, live_state, fixture_folder, status):
    from gear_generator.gears.bevel import crown_shaft_angle

    expected_pin = f"{args.pid}@{args.ticks}"
    require(os.environ.get("SW_AGENT_TEST_R3_HEAVY") == expected_pin and re.fullmatch(r"e3saveset[a-f0-9]{14}", args.instance),
            "The isolated launcher did not pin this heavy-template generation.")
    measured = args.mode == "calibrate_cleanup_many_heavy"
    require((os.environ.get("SWAGENT_MEASURE_GEAR_CLEANUP") == "1") is measured,
            "The launcher measurement setting did not match the requested cleanup mode.")
    helper = run_path(str(TOOLS / "e3-gear-spline-save-set.py"))
    normalize = helper["normalize_result"]
    timing = run_path(str(TOOLS / "e3-verify-owned-stages.py"))
    approval = run_path(str(TOOLS / "e2-dev-write-approval.py"))
    variants = heavy_designs(pq["load_fixture"], crown_shaft_angle)
    sources = []
    for label, design in zip(GROUP, variants, strict=True):
        job = app["parts"].part_build_job(design, app["new_request_key"]())
        ref = driver.part(live_state, label, job)
        actual = live_state.gears[label]
        sources.append(dict(documentRef=ref, label=label, artifactRef=actual.artifact_ref, changeId=actual.change_id))
    write(args.evidence / "heavy-source-references.json", sources)
    template_path = fixture_folder / "r3-heavy-templates"
    # This Debug query prepares and verifies all four templates under one continuous input hold.
    # Public cleanup has its own per-stage timing and deadline checks below.
    preparation_timeout = 900
    setup = normalize(client("test_job", what="phaseEFixture", timeoutSeconds=preparation_timeout,
                             deadline=monotonic() + preparation_timeout + 60,
                             args=dict(action="prepareR3HeavyTemplates", pid=args.pid,
                                       started=status["solidWorks"]["started"], path=str(template_path),
                                       feature=json.dumps(sources, separators=(",", ":")))))
    write(args.evidence / "heavy-template-preparation.json", setup)
    prepared = setup.get("value") or {}
    require(setup.get("ok") is True and prepared.get("instance") == args.instance and
            re.fullmatch(r"[a-f0-9]{32}", prepared.get("lease", "")) and
            [row["label"] for row in prepared["templates"]] == list(GROUP) and
            all(Path(row["path"]).parent == template_path and re.fullmatch(r"[a-f0-9]{64}", row["contentSha256"])
                for row in prepared["templates"]), setup)
    templates = prepared["templates"]
    native_manifest = Path(prepared["manifest"])
    require(native_manifest.parent == template_path and native_manifest.name == "verified-templates.json" and
            native_manifest.resolve(strict=True) == native_manifest and
            [row["teeth"] for row in templates] == [20, 35, 40, 55] and
            [row["equationDrivenCurves"] for row in templates] == [4, 4, 0, 0] and
            all(row["arcs"] >= 4 for row in templates[2:]),
            "The durable native template proof did not identify the four expected gear geometries.")
    with (args.evidence / "heavy-native-template-manifest.json").open("xb") as archive:
        archive.write(native_manifest.read_bytes())
    require(client("sw_query", code="OpenDocuments().ToArray()").get("value") == [],
            "The four backing sources did not close after verifying their saved templates.")

    created = normalize(client("sw_run_snippet", code='throw new System.IO.IOException("Private R3 template fixture missing.");',
                               purpose="R3 private heavy cleanup fixture", effects="edits-open-document", newDocument="part",
                               targets=[], params={"r3HeavyLease": prepared["lease"]}, timeoutMinutes=6,
                               writeContract="agent-v1", recoveryPolicy="agent-managed", requestKey=uuid4().hex,
                               deadline=monotonic() + 420))
    write(args.evidence / "heavy-group-creation.json", created)
    origin = created.get("changeId", "")
    result = created.get("result") or {}
    artifacts = created.get("artifacts", [])
    require(created.get("ok") is True and created["stage"] == "verified" and re.fullmatch(r"c_[A-Z0-9]{26}", origin) and
            result["nativeTemplateGeometryVerified"] is True and result["labels"] == list(GROUP) and
            all(result[key] == [row[field] for row in templates] for key, field in
                (("templateContentSha256", "contentSha256"), ("teeth", "teeth"),
                 ("equationDrivenCurves", "equationDrivenCurves"), ("arcs", "arcs"))) and
            len(artifacts) == 4 and len({row["artifactRef"] for row in artifacts}) == 4 and
            all(row["changeId"] == origin and not row["document"]["path"] and row["document"]["type"] == 1 and
                row["document"]["visible"] for row in artifacts), created)
    originating = created["artifactCaptureTimings"]["act"]
    require(originating.get("complete") is True, "The real originating ownership journal was incomplete.")
    captures = originating["ownedCaptures"]
    refs = [row["artifactRef"] for row in artifacts]
    require(set(captures) == set(refs) and all(captures[row["artifactRef"]]["artifact"] == row for row in artifacts),
            "The actual originating ownership capture did not retain the exact four fixture artifacts.")
    costs = {ref: captures[ref]["milliseconds"] for ref in refs}
    root = args.data_root
    until = monotonic() + 3_600
    with ThreadPoolExecutor(max_workers=1) as pool:
        request = pool.submit(client, "sw_cleanup_change", changeId=origin, artifactRefs=refs, deadline=until)
        change = approval["read_pending"](root / "changes", request, "sw_cleanup_change", args.pid, timeout=1_800)
        pending = helper["read"](root / "changes" / f"{change}.json")
        confirm_group(pending["approval"]["plan"], origin, artifacts)
        write(args.evidence / "heavy-cleanup-pending.json", pending)
        words = ["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(TOOLS / "approve-dev-write.ps1"),
                 "-Instance", args.instance, "-SolidWorksProcessId", str(args.pid), "-SolidWorksStartTicks", str(args.ticks),
                 "-ChangeId", change, "-Action", "Close", "-Destination", artifacts[0]["document"]["title"],
                 "-DocumentKind", "part", "-PriorChangeId", origin, "-PriorProof", refs[0],
                 "-AdditionalArtifactRefs", ",".join(refs[1:]), "-AsJson", "-AllowUnavailableInputDesktop"]
        approved = json.loads(run(words, capture_output=True, encoding="utf-8", timeout=40, check=True).stdout)
        write(args.evidence / "heavy-cleanup-approval.json", approved)
        require(approved["changeId"] == change and approved["planHash"] == pending["approval"]["planHash"],
                "Approval did not bind this exact reviewed close plan.")
        direct = normalize(request.result(timeout=max(1, until - monotonic())))
    replay = normalize(client("sw_change", id=change, waitSeconds=0))
    ledger = helper["read"](root / "changes" / f"{change}.json")
    for name, value in (("direct", direct), ("replay", replay), ("ledger", ledger)):
        write(args.evidence / f"heavy-cleanup-{name}.json", value)
    verify_closed_group(direct, replay, ledger, artifacts)
    archived = timing["archive_checkpoint_receipts"](
        root, args.evidence, change, [row["copyPath"] for row in direct["checkpoints"]],
        [row["document"]["documentRef"] for row in artifacts], artifact_refs=refs)
    require(archived == direct["checkpoints"],
            "The worker's pinned checkpoint manifests do not match the accepted cleanup receipts.")
    post = client("sw_query", code="OpenDocuments().ToArray()")
    write(args.evidence / "heavy-cleanup-final-inventory.json", post)
    require(post.get("ok") is True and post.get("value") == [], "The approved four-heavy cleanup left live documents.")
    phases = direct["cleanupTimings"]
    journals = timing["archive_stage_journals"](root, args.evidence, ledger["queueJobs"], phases)
    member_costs = {"preflight": costs, "act": costs}
    require(set(journals["act"]["closedArtifacts"]) == set(refs) and
            len(journals["act"]["closedArtifacts"]) == len(refs),
            "The durable act proof did not verify each of the four native closes exactly once.")
    rows = timing["verify_owned_stages"](phases, member_costs, route="cleanup", multiple=16, measurement=measured)
    write(args.evidence / "owned-stage-proof.json",
          dict(mode=args.mode, route="cleanup", revision=args.revision, changeId=change, originChangeId=origin,
               captureCosts=member_costs, timings=phases, stageRows=rows, journals=journals))
    write(args.evidence / "owned-stage-headroom.json",
          timing["stage_headroom"](rows, measurement=measured, multiple=16))
