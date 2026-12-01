#!/usr/bin/env python3
"""Qualify installed Echo routing through two Windows shims with CAD disallowed."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
import os
from pathlib import Path
import re
from runpy import run_path
from subprocess import PIPE, Popen
from time import monotonic, sleep


def require(condition, evidence):
    if not condition:
        raise RuntimeError(str(evidence))


def call(rpc, name, /, **arguments):
    response = rpc("tools/call", {"name": name, "arguments": arguments}, deadline=monotonic() + 25)
    return json.loads(response["content"][0]["text"])


def qualify(args, evidence):
    helpers = run_path(str(Path(__file__).with_name("e2-holdoff-probe.py")))
    root = Path(os.environ["LOCALAPPDATA"]) / ("SwAgentData-" + args.instance)
    packages = json.loads((root / "extensions/installed.json").read_bytes())["extensions"]
    require(len(packages) == 1 and packages[0]["id"] == "echo" and packages[0]["enabled"]
            and packages[0]["digest"] == args.digest, "Expected the verified Echo package in the isolated instance.")
    data = root / "extension-data" / "echo"
    require(not (data / "starts").exists() and not (data / "cancelled").exists(), "Use a fresh fixture installation.")

    with ExitStack() as stack:
        bridge = Popen([args.app / "SwAgent.Bridge.exe", "--instance", args.instance, "--test-allow-none", "--test-headless"],
                       stdin=PIPE)
        stack.callback(helpers["stop"], bridge)
        until = monotonic() + 15
        status_file = root / "status.json"
        while monotonic() < until:
            if status_file.exists() and json.loads(status_file.read_bytes())["bridge"]["pid"] == bridge.pid:
                break
            require(bridge.poll() is None, "The no-CAD bridge exited during startup.")
            sleep(.15)
        else:
            raise TimeoutError("The no-CAD bridge did not publish its status.")

        first, _ = helpers["open_shim"](args, stack, args.instance, monotonic()+15, client_name="Echo first")
        second, _ = helpers["open_shim"](args, stack, args.instance, monotonic()+15, client_name="Echo second")
        for rpc in (first, second):
            opened = call(rpc, "extension_open", name="echo")
            require(opened.get("ok"), opened)
        with ThreadPoolExecutor(max_workers=2) as pool:
            one = pool.submit(call, first, "echo_add", a=6.0, b=7)
            two = pool.submit(call, second, "echo_add", a=2147483647, b=1)
            answers = evidence["parallelAdd"] = [one.result(), two.result()]
        require([item.get("sum") for item in answers] == [13, 2147483648]
                and all(item.get("sessionLabel") for item in answers)
                and answers[0]["sessionLabel"] != answers[1]["sessionLabel"], answers)

        def pending(tool):
            started = monotonic()
            result = call(first, tool)
            elapsed = monotonic() - started
            evidence.setdefault("pending", []).append({"tool": tool, "elapsedSeconds": round(elapsed, 2), "result": result})
            require(result.get("pending") and result.get("id") and elapsed < 20, result)
            return started, result["id"]

        def finish(identifier, started, expected, *, minimum, maximum):
            until = started + maximum
            while monotonic() < until:
                result = call(first, "sw_change", id=identifier, waitSeconds=3)
                if not result.get("pending"):
                    elapsed = monotonic() - started
                    evidence[expected] = {"elapsedSeconds": round(elapsed, 2), "result": result}
                    require(minimum <= elapsed < maximum, evidence[expected])
                    return result
                sleep(.15)
            raise TimeoutError(f"Echo did not reach {expected} before the client deadline.")

        started, identifier = pending("echo_wait")
        waited = finish(identifier, started, "wait", minimum=39, maximum=50)
        require(waited.get("ok") and waited.get("waitedSeconds") == 40, waited)

        started, identifier = pending("echo_wait")
        cancelled = call(first, "sw_cancel", id=identifier)
        require(cancelled.get("ok"), cancelled)
        result = finish(identifier, started, "cancelled", minimum=0, maximum=30)
        marker = data / "cancelled"
        until = monotonic() + 5
        while not marker.exists() and monotonic() < until:
            sleep(.1)
        require(result.get("error", {}).get("code") == "cancelled" and marker.is_file(), result)
        evidence["cancellationNotification"] = marker.read_text(encoding="utf-8")

        started, identifier = pending("echo_slow")
        timed_out = finish(identifier, started, "timeout", minimum=59, maximum=75)
        require(timed_out.get("error", {}).get("code") == "extension_timeout", timed_out)
        reused = evidence["afterTimeout"] = call(first, "echo_add", a=-7, b=9)
        require(reused.get("ok") and reused.get("sum") == 2 and reused.get("sessionLabel") == answers[0]["sessionLabel"], reused)
        frontend_starts = (data / "starts").read_text(encoding="utf-8").splitlines()
        require(len(frontend_starts) == 1, frontend_starts)
        evidence["frontendPid"] = int(frontend_starts[0])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Directory with the Debug bridge")
    parser.add_argument("shim_exe", type=Path)
    parser.add_argument("instance", help="Fresh verified fixture installation, x5echo plus 12 hexadecimal characters")
    parser.add_argument("digest")
    parser.add_argument("evidence", type=Path)
    args = parser.parse_args()
    require(re.fullmatch(r"x5echo[0-9a-f]{12}", args.instance), "Use a dedicated x5echo instance.")
    evidence = {"instance": args.instance, "digest": args.digest, "passed": False}
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            qualify(args, evidence)
            evidence["passed"] = True
        except Exception as error:
            evidence["failure"] = str(error)
            raise
        finally:
            json.dump(evidence, output, indent=2)
            output.write("\n")


if __name__ == "__main__":
    main()