"""Native SolidWorks modal accounting for the X2 watchdog qualification."""

from contextlib import contextmanager
import json
from pathlib import Path
from subprocess import PIPE, Popen, TimeoutExpired
from tempfile import TemporaryDirectory
from time import monotonic, sleep
from uuid import uuid4


@contextmanager
def native_fixture(args, token, trial, require):
    command = [args.modal_helper, "extension-modal-fixture", str(args.pid), str(args.utc_start_ticks),
               token, "--disposable"]
    with TemporaryDirectory(prefix="sw-agent-x2-modal-") as folder:
        stdout = Path(folder, "stdout")
        stderr = Path(folder, "stderr")
        with stdout.open("wb") as report, stderr.open("wb") as errors:
            helper = Popen(command, stdin=PIPE, stdout=report, stderr=errors)
        stopped = False
        try:
            until = monotonic() + 40
            while monotonic() < until:
                header, separator, _ = stdout.read_bytes().partition(b"\n")
                if separator:
                    break
                if helper.poll() is not None:
                    raise RuntimeError("The modal helper exited without reporting an exact native fixture.")
                sleep(.1)
            else:
                raise TimeoutError("The modal helper did not report an exact native fixture in 40 seconds.")
            yield json.loads(header)
        finally:
            try:
                # EOF releases the fixture. Allow for a late lookup, guarded OK and STA exit.
                helper.stdin.close()
                try:
                    helper.wait(timeout=45)
                except TimeoutExpired:
                    stopped = True
                    helper.terminate()
                    helper.wait(timeout=5)
            except (OSError, TimeoutExpired) as error:
                trial["helper_stop_error"] = str(error)
            try:
                trial["fixture_cleanup_confirmed"] = (
                    stdout.read_bytes().splitlines()[-1:] == [b"Fixture answered."])
                trial["fixture_answered"] = (
                    not stopped and helper.returncode == 0 and trial["fixture_cleanup_confirmed"])
                if not trial["fixture_answered"]:
                    trial["helper_error"] = stderr.read_text(encoding="utf-8", errors="replace").strip()
                    trial["helper_terminated"] = stopped
            except OSError as error:
                trial["fixture_answered"] = False
                trial["helper_report_error"] = str(error)
        require(trial["fixture_answered"], f"The modal helper could not answer its fixture: {trial}")


def qualify_modal(args, root, evidence, mcp, ready, submit_spin, finish, revision, require, problem):
    faults_path = root / "extensions" / "faults.json"

    def faults():
        return json.loads(faults_path.read_text(encoding="utf-8")) if faults_path.is_file() else {}

    def bridge_events():
        return [line for log in sorted((root / "logs").glob("bridge-*.log"))
                for line in log.read_text(encoding="utf-8-sig").splitlines()]

    before = faults()
    history = before.get("echo", {})
    require(not history.get("workerLosses") and not history.get("disabled"),
            "The modal test requires a fresh fault history.")
    trials = evidence["modal_deadlines"] = []
    for _ in range(3):
        initial_events = len(bridge_events())
        receipt = submit_spin()
        require(receipt.get("ok") and receipt.get("id"), f"Modal spin submission failed: {receipt}")
        job = receipt["id"]
        trial = {"jobId": job}
        trials.append(trial)
        until = monotonic() + 15
        while monotonic() < until:
            running = mcp("sw_status")["queue"][0].get("running") or {}
            if running.get("jobId") == job and running.get("stage") == "acting":
                break
            sleep(.1)
        else:
            raise RuntimeError("The modal spin did not enter act.")
        # Act also covers initial target verification. Give the warmed worker time to enter the
        # CPU-only fixture, so the box belongs to the other STA throughout the spin.
        sleep(5)
        token = uuid4().hex
        with native_fixture(args, token, trial, require) as dialog:
            trial["dialog"] = dialog
            require(dialog["pid"] == args.pid and dialog["ticks"] == args.utc_start_ticks and
                    dialog["ClassName"] == "#32770" and dialog["text"] == f"SW-Agent X2 fixture {token}",
                    f"The modal helper reported an unexpected window: {dialog}")
            trial["outcome"] = finish(receipt, seconds=85)
            require(problem(trial["outcome"], "timeout"), f"The modal spin did not time out: {trial}")
            lines = bridge_events()[initial_events:]
            trial["watchdog"] = [
                line for line in lines
                if (f"watchdog.dialog user: SolidWorks PID {args.pid}" in line and
                    line.endswith(f"(0x{dialog['hwnd']})"))
                or (job in line and any(f" {event} " in line for event in (
                    "job.deadlineWaitsForHeartbeat", "job.heldByDialog", "worker.deadlineKill", "worker.ended")))
            ]
            events = [line.split(" ", 3)[2] for line in trial["watchdog"]]
            require(events == ["watchdog.dialog", "job.deadlineWaitsForHeartbeat", "worker.deadlineKill",
                               "worker.ended"] and f"killed: job {job} passed its deadline" in trial["watchdog"][-1],
                    f"The worker did not exit at a seen-but-unheld dialog deadline: {trial['watchdog']}")
            require(faults() == before, "The modal deadline changed the persistent fault history.")
        ready()
        result = trial["nextRevision"] = revision()
        require(result.get("ok") and result["value"]["revision"] == args.revision,
                f"The extension did not run after the modal deadline: {result}")
        trial["fault_write_failures"] = [
            line for line in bridge_events()[initial_events:] if " extension.fault.notRecorded " in line]
        require(not trial["fault_write_failures"], "The bridge could not record extension faults.")
        require(faults() == before, "Recovery changed the persistent fault history.")
    evidence["modal_faults"] = {"exists": faults_path.exists(), "state": faults()}
