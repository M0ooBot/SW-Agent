#!/usr/bin/env python3
"""Collect the public MCP reproduction for SPEC/08 H3 on an already-open disposable fixture.

Use a generation-pinned Debug bridge and its installed shim. Supply Windows paths for
the models. Run once per revision. The fixture layout and the additional worker-side
external-reference, occurrence and selection evidence are specified in SPEC/08 H3.
"""

import argparse
from contextlib import ExitStack
import json
from pathlib import Path, PureWindowsPath
from runpy import run_path
from time import monotonic


ROLES = ("gear", "context", "derived", "assembly", "lightweight")
# Established verified-read scope diagnostics in the original worker. A bare
# preflight_failed can also come from a broken path or request.
SCOPE_REFUSALS = (
    "has unavailable ownership evidence",
    "has incomplete reference evidence",
    "the loaded model of occurrence",
    "does not match its loaded model path",
    "its live fingerprint is only available for",
    "the embedded dependency",
    "has no proven occurrence configuration",
    "has an unresolved dependency",
    "could not validate the dependency inventory",
    "multiple loaded documents identify",
    "the active component tree of",
    "has no matching live document baseline",
    "solidworks returned an incomplete dependency inventory",
    "solidworks did not identify a dependency",
    "is not on a supported local model volume",
    "continuous observation across a solidworks hidden open is unavailable",
)


def snippet_disposition(reply):
    if reply.get("ok") is True and type(reply.get("value")) is int and reply["value"] >= 0:
        return "verified"
    error = reply.get("error") or {}
    message = error.get("message", "")
    if (reply.get("ok") is False and error.get("code") == "preflight_failed"
            and any(finding.get("kind") == "preflight" and finding.get("detail") == message
                    for finding in reply.get("findings", []))
            and any(reason in message.lower() for reason in SCOPE_REFUSALS)):
        return "scope-refusal"
    raise RuntimeError(f"Expected a feature count or a recognized verified-read scope refusal: {reply!r}")


def observed_tree(probe):
    tree = probe.get("occurrences") or {}
    if tree.get("rootAvailable") is not True or not isinstance(tree.get("rows"), list):
        raise RuntimeError("The assembly probe has no active component tree.")
    rows = []
    for row in tree["rows"]:
        fields = {"name", "parent", "depth", "path", "referencedConfiguration", "suppression",
                  "suppressed", "virtual", "modelIdentity"}
        if row.get("modelIdentity") is not None:
            fields.update(("modelPath", "modelActiveConfiguration", "modelInGetDocuments"))
        if row.get("path"):
            fields.add("backingFileExists")
        if not fields <= row.keys() or any(isinstance(value, dict) for value in row.values()):
            raise RuntimeError(f"The assembly probe could not compare occurrence evidence: {row!r}")
        # An empty field can be the original refusal's evidence. Compare it as
        # observed. The model GUID is issued independently in each snapshot.
        rows.append(dict(row, modelIdentity=row["modelIdentity"] is not None))
    return sorted(rows, key=lambda row: json.dumps(row, sort_keys=True))


def collection(tool, args, evidence, whole_reply, active_selection):
    def attachment(label):
        status = evidence[label] = tool("sw_status")
        sw = status.get("solidWorks") or {}
        if (status.get("state"), status.get("connection"), status.get("pinned"), sw.get("revision"), sw.get("pid")) != (
                "ready", "attached", True, args.revision, args.pid):
            raise RuntimeError("The bridge is not attached to the requested SolidWorks process and revision.")
        return sw["started"]

    def inventory(label):
        rows = evidence[label] = []
        while True:
            code = f"OpenDocuments().OrderBy(d => d.Title).ThenBy(d => d.Path?.WindowsPath).Skip({len(rows)}).Take(10).ToArray()"
            reply = tool("sw_query", code=code)
            batch = reply.get("value")
            if not reply.get("ok") or reply.get("truncated") or not isinstance(batch, list):
                raise RuntimeError("Could not record the full open-document inventory.")
            rows.extend(batch)
            if len(batch) < 10:
                break
        return sorted(rows, key=lambda row: (row["Path"] or "", row["Title"]))

    def probe(path, started, destination):
        reply = destination["workerProbe"] = tool("test_job", what="assemblyReadBaseline",
            args={"path": path, "pid": args.pid, "started": started}, timeoutSeconds=90)
        if reply.get("ok") is not True:
            raise RuntimeError(f"The worker probe for {path} failed. Check its result and the Debug test instance.")
        full = whole_reply(reply)
        value = destination["workerEvidence"] = full.get("value", full)
        return value

    started = attachment("beforeStatus")
    before = inventory("beforeDocuments")
    active = [row for row in before if row["IsActive"] and row["Visible"]]
    if len(active) != 1 or PureWindowsPath(active[0]["Path"] or "") != PureWindowsPath(args.assembly):
        raise RuntimeError("The fixture's top assembly must be visible and active.")
    if args.worker_probe:
        first = probe(args.assembly, started, evidence.setdefault("beforeAssembly", {}))

    targets = evidence["targets"] = {}
    try:
        for role in ROLES:
            path = getattr(args, role)
            result = targets[role] = {"path": path}
            direct = result["directReferences"] = tool("sw_references", file=path, traverse="direct")
            snippet = result["snippet"] = tool(
                "sw_run_snippet", effects="read-only", targets=[path],
                purpose="Record the verified-read preflight and findings for this disposable assembly fixture.",
                code='ctx.SetResult(Kit.Read.FeatureTree(ctx.Params.GetFiles("targets")[0]).Count);')
            try:
                if direct.get("ok") is not True:
                    raise RuntimeError(f"The direct reference request failed: {direct!r}")
                references = whole_reply(direct)
                if direct.get("truncated"):
                    result["fullDirectReferences"] = references
                if (not isinstance(references.get("rows"), list)
                        or references.get("total") != len(references["rows"])):
                    raise RuntimeError("The direct reference result is incomplete.")
                full_snippet = whole_reply(snippet)
                if snippet.get("truncated"):
                    result["fullSnippet"] = full_snippet
                result["snippetDisposition"] = snippet_disposition(full_snippet)
            except (OSError, RuntimeError) as error:
                result["dispositionError"] = str(error)
    finally:
        # Compare in the same pinned generation and capture the immediate
        # post-read assembly state before the remaining diagnostic samples.
        ended = attachment("afterStatus")
        after = inventory("afterDocuments")
        if ended != started:
            raise RuntimeError("The SolidWorks process generation changed during the reproduction.")
        if args.worker_probe:
            last = probe(args.assembly, started, evidence.setdefault("afterAssembly", {}))
            for role, result in targets.items():
                if role != "assembly":
                    probe(result["path"], started, result)

    if after != before:
        raise RuntimeError("Document inventory changed during the reproduction.")
    if args.worker_probe:
        if (observed_tree(last), active_selection(last, after)) != (observed_tree(first), active_selection(first, before)):
            raise RuntimeError("The active assembly's occurrence tree or selection changed during the reproduction.")

    invalid = [f"{role}: {result['dispositionError']}"
               for role, result in targets.items() if "dispositionError" in result]
    if invalid:
        raise RuntimeError("\n".join(invalid))


def collect(args, evidence):
    folder = Path(__file__).parent
    open_shim = run_path(str(folder / "e2-holdoff-probe.py"))["open_shim"]
    shared = run_path(str(folder / "e2-bore-faces.py"))
    with ExitStack() as stack:
        _, tool = open_shim(args, stack, args.instance, monotonic() + 30)
        collection(tool, args, evidence, shared["whole_reply"], shared["active_selection"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", required=True, type=Path, help="Installed Debug app folder containing SwAgent.Shim.exe")
    parser.add_argument("--instance", required=True, help="Existing isolated bridge instance attached to the fixture")
    parser.add_argument("--pid", required=True, type=int)
    parser.add_argument("--revision", required=True, choices=["32.5.0", "34.0.0"])
    for role in ("assembly", "gear", "context", "derived", "lightweight"):
        parser.add_argument("--" + role, required=True, help=f"Absolute Windows path of the {role} model")
    parser.add_argument("--evidence", required=True, type=Path, help="New JSON evidence file")
    parser.add_argument("--worker-probe", action="store_true",
                        help="Bracket public reads with topology and selection checks, then collect raw dependency evidence")
    args = parser.parse_args()
    if args.evidence.suffix.lower() != ".json":
        parser.error("--evidence requires a .json filename")
    evidence = {}
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            collect(args, evidence)
        except Exception as error:
            evidence["error"] = str(error)
            raise
        finally:
            json.dump(evidence, output, indent=2)
            output.write("\n")


if __name__ == "__main__":
    main()
