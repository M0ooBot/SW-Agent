import contextlib
import importlib.util
import io
import json
import os
import re
import shutil
import signal
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from time import monotonic

_spec = importlib.util.spec_from_file_location("bench", Path(__file__).with_name("write-speed-bench.py"))
bench = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(bench)


def sample(write, total, ok=True, level=15, **phases):
    return dict(write=write, level=level, docs=level, ok=ok, total=total, before=None, snippet=None, after=None, outside=None,
                added=None) | phases


def result(samples, **meta):
    return dict(meta=dict(dict(commit="a" * 40, revision="34.0.0", rounds=5), **meta), summary=bench.summarize(samples), samples=samples)


class Quantiles(unittest.TestCase):
    def test_quantile_interpolates(self):
        self.assertEqual(bench.quantile([4, 1, 3, 2], 0.5), 2.5)
        self.assertAlmostEqual(bench.quantile([1, 2, 3, 4, 5], 0.9), 4.6)
        self.assertEqual(bench.quantile([7], 0.9), 7)
        self.assertIsNone(bench.quantile([], 0.5))

    def test_weighted_quantile_follows_the_weights(self):
        self.assertEqual(bench.weighted_quantile([(1, 9), (100, 1)], 0.5), 1)
        self.assertEqual(bench.weighted_quantile([(1, 9), (100, 1)], 0.9), 1)
        self.assertEqual(bench.weighted_quantile([(1, 8), (100, 2)], 0.9), 100)
        self.assertEqual(bench.weighted_quantile([(5, 0), (6, 1)], 0.5), 6)
        self.assertIsNone(bench.weighted_quantile([], 0.5))


class Fixtures(unittest.TestCase):
    def test_the_suppressed_occurrences_exist_at_every_level(self):
        self.assertEqual((bench.component(15, 1), bench.component(15, 2)), ("part-12-2", "part-11-2"))
        self.assertEqual((bench.component(50, 1), bench.component(50, 2)), ("part-11-2", "part-10-2"))


class Phases(unittest.TestCase):
    def test_splits_at_the_boundaries_with_dotnet_timestamps(self):
        at = lambda second: f"2026-12-23T08:50:{second}+00:00"
        stages = [dict(stage=name, at=at(second)) for name, second in
                  (("queued", "00.0000001"), ("acting", "03.5000000"), ("verifying", "05.5000000"), ("done", "06.0000000"))]
        split = bench.phases(stages, 6.4)
        self.assertAlmostEqual(split["before"], 3.5, places=5)
        self.assertAlmostEqual(split["snippet"], 2.0, places=5)
        self.assertAlmostEqual(split["after"], 0.5, places=5)
        self.assertAlmostEqual(split["outside"], 0.4, places=5)

    def test_a_missing_boundary_is_not_guessed(self):
        split = bench.phases([dict(stage="queued", at="2026-12-23T08:50:00Z"), dict(stage="done", at="2026-12-23T08:50:01Z")], 1.5)
        self.assertEqual((split["before"], split["snippet"], split["after"], split["outside"]), (None, None, None, 0.5))
        self.assertIsNone(bench.phases([], 1.0)["outside"])


class Summaries(unittest.TestCase):
    def test_apart_writes_stay_out_of_the_weighted_figures(self):
        samples = [sample("u-open-read-close", 2.0), sample("h-loft", 99.0), sample("c-create-part", 8.0)]
        at = bench.summarize(samples)["levels"][15]
        self.assertEqual(at["groups"]["everyday"]["total"], dict(median=2.0, p90=8.0))
        self.assertEqual(at["groups"]["checked"]["total"]["median"], 8.0)
        self.assertEqual(at["groups"]["unrestricted"]["total"]["median"], 2.0)

    def test_a_write_weighs_the_same_however_often_it_ran(self):
        samples = [sample("c-part-dimension", 100.0) for _ in range(20)] + [sample("u-part-edit-save", 1.0)]
        self.assertEqual(bench.summarize(samples)["overall"]["total"]["median"], 1.0)

    def test_the_weight_is_of_the_write_at_its_document_count(self):
        samples = [sample("c-create-part", 1.0, level=1)] + [sample("c-create-part", 30.0, level=50) for _ in range(40)]
        self.assertEqual(bench.summarize(samples)["overall"]["total"], dict(median=1.0, p90=30.0))

    def test_every_write_is_weighted_or_apart(self):
        weighted = {name for _, name in bench.WEIGHTS}
        for name, spec in bench.WRITES.items():
            self.assertIn(spec["route"], ("checked", "unrestricted"), name)
            self.assertNotEqual(name in weighted, "apart" in spec, name)

    def test_uncovered_weight_is_reported(self):
        summary = bench.summarize([sample("u-open-read-close", 1.0)])
        self.assertAlmostEqual(summary["covered"], bench.WEIGHTS[15, "u-open-read-close"] / sum(bench.WEIGHTS.values()))
        self.assertIn((1, "u-drawing-edit-pdf"), summary["notRun"])


class Overlap(unittest.TestCase):
    def test_a_round_hit_on_either_side_is_left_out_of_both(self):
        at = lambda minute: dict(started=f"2026-12-25T04:{minute:02d}:00-05:00", ended=f"2026-12-25T04:{minute:02d}:30-05:00")
        before = result([sample("u-part-edit-save", 1.0) | at(0) | dict(round=0), sample("u-part-edit-save", 1.0) | at(2) | dict(round=1)])
        after = result([sample("u-part-edit-save", 1.0) | at(10) | dict(round=0), sample("u-part-edit-save", 9.0) | at(20) | dict(round=1)])
        (old, new), hit = bench.without_overlap(before, after, ["04:20-04:25"])
        self.assertEqual(hit, [((15, "u-part-edit-save"), 1)])
        self.assertEqual(([s["round"] for s in old["samples"]], [s["round"] for s in new["samples"]]), ([0], [0]))

    def test_the_interval_is_in_the_time_zone_of_the_recording(self):
        for offset in ("-05:00", "+00:00", "+09:00"):
            run = result([sample("u-part-edit-save", 1.0) | dict(round=0, started=f"2026-12-25T04:20:00{offset}", ended=f"2026-12-25T04:20:30{offset}")])
            _, hit = bench.without_overlap(run, run, ["04:20-04:25"])
            self.assertEqual(hit, [((15, "u-part-edit-save"), 0)], offset)


class Plans(unittest.TestCase):
    def test_a_plan_orders_levels_and_rounds(self):
        self.assertEqual(bench.plan("50:2 15,1:5 50:3", [1, 15, 50], 6), [([50], 2, False), ([15, 1], 5, False), ([50], 3, False)])
        self.assertEqual(bench.plan(None, [1, 15], 6), [([1, 15], 6, False)])
        self.assertEqual(bench.plan("15:2?", [15], 6), [([15], 2, True)])


class Frozen(unittest.TestCase):
    """The real set's weights and acceptance limits are fixed before its first run."""

    def test_every_weight_and_limit(self):
        self.assertEqual(bench.REAL_WEIGHTS, {
            (1, "r-drawing-pdf"): 53.4, (41, "r-drawing-pdf"): 7.6, (9, "r-dump-suppress"): 62.0, (1, "r-open-errors"): 48.0,
            (2, "r-open-errors-unsaved"): 24.0, (6, "r-tiny-unsaved"): 38.0, (1, "r-first-save"): 11.5, (8, "r-first-save"): 11.5,
            (1, "r-export-step"): 18.0, (10, "r-loaded-dimension"): 9.0, (33, "r-loaded-dimension"): 9.0,
            (1, "r-create-part"): 4.5, (10, "r-assembly-suppress"): 4.5})
        self.assertEqual(bench.REAL_TARGET, dict(median=16.8, p90=65.9))
        self.assertEqual(bench.REAL_SHOULD_TAKE, {
            "r-drawing-pdf": 13, "r-dump-suppress": 28, "r-open-errors": 10, "r-open-errors-unsaved": 10, "r-tiny-unsaved": 6,
            "r-first-save": 67, "r-export-step": 57, "r-loaded-dimension": 20})
        self.assertEqual(bench.SCALES["full"], dict(big=350, mid=15, features=90, perCut=60))

    def test_one_write_far_from_its_real_time_fails_the_set_whatever_the_overall_figure(self):
        good = [sample(name, float(should), level=1) for name, should in bench.REAL_SHOULD_TAKE.items()]
        overall = dict(total=dict(median=16.8, p90=65.9))
        self.assertTrue(bench.judge(dict(summary=dict(overall=overall), samples=good))[0])
        off = [s | dict(total=s["total"] * 1.6) if s["write"] == "r-tiny-unsaved" else s for s in good]
        self.assertFalse(bench.judge(dict(summary=dict(overall=overall), samples=off))[0])


class Warnings(unittest.TestCase):
    def test_compare_warns_about_another_solidworks(self):
        calm = result(rounds("u-part-edit-save", [2.0] * 5))
        shared = result(rounds("u-part-edit-save", [2.0] * 5, otherSolidWorks=[123]))
        self.assertIn("another SolidWorks was running during 5 of the after samples", bench.compare(calm, shared))

    def test_three_alternated_rounds_call_only_a_tenth_the_same_way(self):
        rows = lambda values: list(enumerate(values))
        self.assertEqual(bench.verdict(rows([10, 10, 10]), rows([8, 8, 8]), True), "faster")
        self.assertEqual(bench.verdict(rows([10, 10, 10]), rows([9.3, 9.3, 9.3]), True), "too few runs")
        self.assertEqual(bench.verdict(rows([10, 10, 10]), rows([10.2, 9.8, 10]), True), "within noise")
        self.assertEqual(bench.verdict(rows([10, 10, 10]), rows([8, 8, 11]), True), "too few runs")


class RealSet(unittest.TestCase):
    def test_every_real_write_is_weighted_or_apart_and_the_weights_are_the_reports(self):
        weighted = {name for _, name in bench.REAL_WEIGHTS}
        for name, spec in bench.REAL_WRITES.items():
            self.assertNotEqual(name in weighted, "apart" in spec, name)
        self.assertAlmostEqual(sum(bench.REAL_WEIGHTS.values()), 61 + 62 + 72 + 38 + 23 + 18 + 18 + 9)

    def test_the_set_is_summarized_with_its_own_weights_and_judged_by_acceptance(self):
        samples = [sample("r-tiny-unsaved", 16.0, level=6), sample("r-dump-suppress", 17.0, level=9)]
        summary = bench.summarize(samples, "real")
        self.assertEqual(summary["overall"]["total"]["median"], 17.0)
        self.assertIn("FAIL", bench.acceptance(dict(summary=summary)))

    def test_every_fixture_an_assembly_names_is_built_before_it(self):
        built = set()
        for step, name, params in bench.real_files():
            for part in params.get("parts", "").split("|"):
                if part:
                    self.assertIn(part, built, name)
            built.add(name)


class FakeClient:
    """Answers every snippet with success and keeps what was asked."""

    def __init__(self):
        self.calls = []

    def call(self, tool, **arguments):
        self.calls.append(arguments)
        return dict(ok=True, result="Part1" if arguments.get("newDocument") else 1)


def fake_bench(folder, chosen, spec="one"):
    """A Bench whose SolidWorks is a FakeClient and whose PowerShell does nothing."""
    client = FakeClient()
    instance = SimpleNamespace(spec=spec, fast=None, guided=False, data="", client=client, measured=[], samples=[], outputs={})
    b = object.__new__(bench.Bench)
    b.args = SimpleNamespace(set=chosen, plan=None, warmup=0, unlocked=True)
    b.writes, b.only, b.scale, b.root, b.restoring = bench.sets()[chosen][0], None, "full", bench.REAL_ROOT, False
    b.current, b.instances, b.folder, b.pid, b.docs, b.level = instance, [instance], folder, 1, None, None
    b.monitor = SimpleNamespace(load=lambda *_: 10.0, builds=lambda *_: "", solidworks=lambda *_: set())
    b.record = lambda *_, **__: None
    b.mirror = lambda *_: None
    b.probe, b.stuck = lambda *_: dict(flag=False, frozen=[]), []
    b.big = True
    return b, instance, client


class Rounds(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = folder.name
        original = bench.ps
        bench.ps = lambda script, **__: "False False 1920x1080" if "BenchSee" in script else ""
        self.addCleanup(setattr, bench, "ps", original)
        self.addCleanup(setattr, bench, "wsl_cores", bench.wsl_cores)
        bench.wsl_cores = lambda *_: 0.0

    def test_a_real_round_runs_every_weighted_write_of_the_real_set(self):
        b, instance, _ = fake_bench(self.folder, "real")
        b.real_round(0)
        ran = {(s["level"], s["write"]) for s in instance.measured}
        self.assertEqual(ran, set(bench.REAL_WEIGHTS))

    def test_a_refused_step_export_falls_back_to_an_unrestricted_one_and_times_both(self):
        b, instance, client = fake_bench(self.folder, "real")
        sent = []
        plain = client.call

        def refusing(tool, **arguments):
            sent.append(arguments)
            if "Kit.Docs.Export" in arguments.get("code", ""):
                return dict(ok=False, error=dict(code="preflight_failed", ruleId=bench.UNVERIFIABLE_RULE))
            return plain(tool, **arguments)

        client.call = refusing
        b.real_round(0)
        export = next(s for s in instance.measured if s["write"] == "r-export-step")
        self.assertTrue(export["ok"])
        self.assertEqual(len(export["refused"]), 1)
        fallback = next(a for a in sent if a.get("code") == bench.EXPORT_UNRESTRICTED)
        self.assertEqual(fallback["effects"], "unrestricted")
        self.assertTrue(fallback["params"]["destination"].endswith(r"export\curves.step"))

    def test_without_the_big_parts_nothing_opens_them_and_the_overall_figure_is_not_judged(self):
        b, instance, _ = fake_bench(self.folder, "real")
        b.big = False
        b.real_round(0)
        ran = {s["write"] for s in instance.measured}
        self.assertEqual(ran, {name for _, name in bench.REAL_WEIGHTS} - set(bench.BIG_WRITES))
        self.assertFalse(any(step[1].startswith("big") for step in bench.real_files("full", big=False)))
        good = [sample(name, float(should), level=1) for name, should in bench.REAL_SHOULD_TAKE.items() if name in ran]
        result = dict(summary=dict(overall=dict(total=dict(median=16.8, p90=65.9))), samples=good, meta=dict(withoutBig=True))
        passed, lines = bench.judge(result)
        self.assertFalse(passed)
        self.assertIn("PARTIAL, PASS", lines[0])
        self.assertIn("NOT JUDGED YET", lines[1])

    def test_a_run_of_one_write_opens_only_what_it_needs(self):
        b, instance, _ = fake_bench(self.folder, "real")
        opened = []
        b.real_context = lambda documents, *open_: opened.append((documents, open_))
        b.only = {"r-assembly-suppress"}
        b.real_round(0)
        self.assertEqual(opened, [(10, ("asm-10.SLDASM",))])
        self.assertEqual({s["write"] for s in instance.measured}, {"r-assembly-suppress"})

    def test_the_real_set_runs_once_per_round_whatever_levels_are_asked(self):
        with tempfile.NamedTemporaryFile("w", suffix=".json", delete=False) as ready:
            ready.write('{"pid": 1, "startTicks": 2}')
        self.addCleanup(os.unlink, ready.name)
        saved = {name: getattr(bench, name) for name in ("wsl", "local_app_data", "Instance", "Monitor")}
        self.addCleanup(lambda: [setattr(bench, name, value) for name, value in saved.items()])
        bench.wsl = lambda path: ready.name if path == "ready" else os.path.join(self.folder, "")
        bench.local_app_data = lambda: ""
        bench.Instance = lambda spec, local: SimpleNamespace(spec=spec, fast=None)
        bench.Monitor = lambda: SimpleNamespace(busy_now=lambda: "")
        b = bench.Bench(SimpleNamespace(ready="ready", instance=["one"], work="w", levels="1,15,50", set="real", only=None,
                                        unlocked=True, rest=0, scale="full"))
        b.watching = False
        self.assertEqual(b.levels, [0])


class Proof(unittest.TestCase):
    JOBS = [("j_A", "preflight"), ("j_B", "act")]

    def lines(self, mode, start):
        return [f"t [1] job.commandInProgress j_A unrestricted_snippet {mode}",
                f"t [1] job.commandInProgress j_B unrestricted_snippet_act {mode}",
                f"t [1] job.commandInProgressSnippet j_B {mode} start={start} end={start}"]

    def test_only_the_arms_own_mode_and_flag_prove_a_sample(self):
        self.assertTrue(bench.mode_proof(self.lines("Off", "False"), self.JOBS, "off")["proven"])
        self.assertTrue(bench.mode_proof(self.lines("ReadsAndSnippet", "True"), self.JOBS, "reads+snippet")["proven"])
        self.assertFalse(bench.mode_proof(self.lines("Off", "False"), self.JOBS, "reads")["proven"])
        self.assertFalse(bench.mode_proof(self.lines("Reads", "True"), self.JOBS, "reads")["proven"])
        self.assertFalse(bench.mode_proof([], self.JOBS, "off")["proven"])
        self.assertFalse(bench.mode_proof(self.lines("Off", "unread"), self.JOBS, "off")["proven"])
        left = [line.replace("end=False", "end=True") for line in self.lines("Reads", "False")]
        self.assertFalse(bench.mode_proof(left, self.JOBS, "reads")["proven"])
        self.assertFalse(bench.mode_proof(self.lines("Off", "False")[:2], self.JOBS, "off")["proven"])

    def test_a_segment_stays_open_until_every_write_is_settled(self):
        arm = lambda totals: [sample("u-part-edit-save", t) | dict(round=n) for n, t in enumerate(totals)]
        self.assertFalse(bench.unsettled([arm([10, 10, 10]), arm([8, 8, 8])], 15))
        self.assertFalse(bench.unsettled([arm([10, 10, 10]), arm([10.1, 9.9, 10])], 15))
        self.assertTrue(bench.unsettled([arm([10, 10, 10]), arm([9.2, 9.3, 9.2])], 15))
        self.assertTrue(bench.unsettled([arm([10, 10]), arm([8, 8])], 15))
        self.assertTrue(bench.unsettled([arm([10, 10, 10]), arm([10, 10, 14])], 15))


PID = 4711


class World:
    """A fake PC for the whole fast-mode command: a clock, a file system under a temporary folder for the Windows paths, the
    PowerShell scripts the tool runs, the installed instances, the spike, the bridge and SolidWorks behind it."""

    def __init__(self, test, probe_answers=True, spike="ready"):
        folder = tempfile.TemporaryDirectory()
        test.addCleanup(folder.cleanup)
        self.root, self.time, self.probe_answers, self.spike_behaviour = Path(folder.name), 0.0, probe_answers, spike
        self.changes, self.runs, self.flag_scripts = 0, [], []
        self.switches = dict(CommandInProgress=False, EnableGraphicsUpdate=True, EnableFeatureTree=True)
        # A write whose code holds this, in this mode, leaves CommandInProgress set.
        self.sticks = None
        replaced = dict(ps=self.ps, wsl=self.wsl, sleep=self.sleep, monotonic=lambda: self.time, Shim=self.shim, Popen=self.popen,
                        Monitor=self.monitor, install=self.install, spawn_spike=self.spawn_spike,
                        local_app_data=lambda: r"C:\Local")
        for name, value in replaced.items():
            test.addCleanup(setattr, bench, name, getattr(bench, name))
            setattr(bench, name, value)
        test.addCleanup(setattr, bench.Bench, "watch_memory_box", bench.Bench.watch_memory_box)
        bench.Bench.watch_memory_box = lambda self: None
        Path(self.wsl(bench.LOCK)).parent.mkdir(parents=True)
        for number_ in (signal.SIGTERM, signal.SIGHUP):
            test.addCleanup(signal.signal, number_, signal.getsignal(number_))

    def wsl(self, path):
        return str(self.root / path.replace(":", "").replace("\\", "/"))

    def sleep(self, seconds):
        self.time += seconds

    def ps(self, script, timeout=300):
        if "BenchSee" in script:
            return "False False 1920x1080"
        if "BenchRot" in script:
            self.flag_scripts.append(script)
            if not (self.probe_answers and f'"SolidWorks_PID_{PID}"' in script):
                return json.dumps(dict(error="not in the running object table"))
            for switch in self.switches:
                for value in re.findall(rf"(?:\$sw|\$o) '{switch}' \$(true|false)", script):
                    self.switches[switch] = value == "true"
            frozen = [f"{kind}: bench" for kind, switch in (("graphics", "EnableGraphicsUpdate"), ("tree", "EnableFeatureTree"))
                      if not self.switches[switch]]
            return json.dumps(dict(flag=self.switches["CommandInProgress"], frozen=frozen))
        if "Get-Process -Name SLDWORKS" in script:
            return "0"
        if script.startswith("New-Item"):
            for path in re.findall(r"'([^']+)'", script):
                Path(self.wsl(path)).mkdir(parents=True, exist_ok=True)
        if script.startswith("robocopy"):
            source, target = (Path(self.wsl(path)) for path in re.findall(r"'([^']+)'", script)[:2])
            shutil.copytree(source, target, dirs_exist_ok=True) if source.exists() else target.mkdir(parents=True, exist_ok=True)
        if "safety-mode" in script:
            return '{"ok": true}'
        return ""

    def install(self, args):
        app = Path(self.wsl(rf"C:\Local\SwAgent-{args.instance}\app"))
        (app / "worker").mkdir(parents=True)
        Path(self.wsl(rf"C:\Local\SwAgentData-{args.instance}")).mkdir(parents=True)
        for name in ("SwAgent.Bridge.dll", "SwAgent.Core.dll", "worker/SwAgent.Host.dll", "worker/SwAgent.Kit.dll"):
            (app / name).write_text(name)
        stamp = dict(commit=args.commit, hashes=bench.installed_hashes(str(app)))
        (app.parent / "bench-product.json").write_text(json.dumps(stamp))

    def spawn_spike(self, mirror, log):
        run = Path(self.wsl(bench.SPIKES_ROOT), "runs", "new-run")
        world = self

        class Spike:
            def poll(self):
                return 0 if (run / "release").exists() else None

        if world.spike_behaviour == "late":
            # The run folder appears only some time after the start, and ready.json never does.
            original = world.sleep

            def sleeping(seconds):
                original(seconds)
                if world.time > 1000:
                    run.mkdir(parents=True, exist_ok=True)

            bench.sleep = sleeping
        else:
            run.mkdir(parents=True)
            (run / "ready.json").write_text(json.dumps(dict(pid=PID, startTicks=1, release=bench.SPIKES_ROOT + r"\runs\new-run\release")))
        return Spike()

    def released(self):
        return Path(self.wsl(bench.SPIKES_ROOT), "runs", "new-run", "release").exists()

    def popen(self, command, **_):
        return SimpleNamespace(wait=lambda timeout=None: 0, poll=lambda: 0)

    def monitor(self):
        return SimpleNamespace(load=lambda *_: 10.0, builds=lambda *_: "", solidworks=lambda *_: {PID}, busy_now=lambda: "",
                               close=lambda: None)

    def shim(self, path, instance):
        return Solid(self, instance)


class Solid:
    """The shim, bridge, worker and SolidWorks of one start of an instance: the worker reads its setting once, writes a change
    record and its log lines as the real one does, and answers every snippet."""

    def __init__(self, world, instance):
        self.world = world
        self.data = Path(world.wsl(rf"C:\Local\SwAgentData-{instance}"))
        (self.data / "changes").mkdir(parents=True, exist_ok=True)
        (self.data / "logs").mkdir(parents=True, exist_ok=True)
        setting = self.data / "command-in-progress.txt"
        self.mode = bench.ARMS[setting.read_text() if setting.exists() else "off"]
        self.pending = {}

    def close(self):
        pass

    def call(self, tool, **arguments):
        if tool == "sw_status":
            return dict(state="ready", solidWorks=dict(pid=PID, revision="34.0.0"))
        if tool == "sw_change":
            return self.pending.pop(arguments["id"], dict(ok=True))
        if tool == "sw_cancel":
            return dict(ok=True)
        code, purpose = arguments["code"], arguments["purpose"]
        self.world.changes += 1
        change = f"c_{self.world.changes}"
        if "a write that fails" in code:
            return dict(ok=False, error=dict(code="query_failed"), changeId=change)
        if "i < 120" in code:
            self.pending[change] = dict(ok=False, error=dict(code="cancelled"), changeId=change)
            return dict(pending=True, changeId=change)
        if "generate" in purpose:
            return dict(ok=True, result=dict(parts=1), changeId=change)
        if "measure the saved files" in purpose:
            return dict(ok=True, result=[], changeId=change)
        if "setup" in purpose:
            return dict(ok=True, result=arguments.get("params", {}).get("level", 0), changeId=change)
        self.record(change)
        if self.world.sticks == (self.mode, code):
            self.world.switches["CommandInProgress"] = True
        result = "Part1" if arguments.get("newDocument") else dict(mass=1.0)
        return dict(ok=True, result=result, changeId=change)

    def record(self, change):
        self.world.time += 2
        at = lambda second: f"2026-12-25T10:00:{second:02d}.0000000+00:00"
        stages = [dict(stage=name, at=at(second)) for second, name in enumerate(("queued", "acting", "verifying", "done"))]
        jobs = [dict(jobId=f"j_{change}p", changeStage="preflight"), dict(jobId=f"j_{change}a", changeStage="act")]
        (self.data / "changes" / f"{change}.json").write_text(json.dumps(dict(stages=stages, queueJobs=jobs, report={})))
        held = str(self.mode == "ReadsAndSnippet")
        with (self.data / "logs" / "worker-2026-12-25.log").open("a") as log:
            for job in (f"j_{change}p", f"j_{change}a"):
                log.write(f"t [1] job.commandInProgress {job} tool {self.mode}\n")
                if job.endswith("a"):
                    log.write(f"t [1] job.commandInProgressSnippet {job} {self.mode} start={held} end={held}\n")
                log.write(f"t [1] job.done {job} tool run=1ms\n")


class WholeCommand(unittest.TestCase):
    def run_command(self):
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            code = bench.main(["fast-mode"])
        return code, output.getvalue()

    def test_every_arm_runs_is_proven_and_reported_and_the_spike_released(self):
        world = World(self)
        code, output = self.run_command()
        self.assertEqual(code, 0, output[-3000:])
        report = next(Path(world.wsl(r"C:\SwAgentBench")).glob("*/fast-mode.md")).read_text()
        for arm in ("off", "reads"):
            row = next(line for line in report.splitlines() if line.startswith(f"| {arm} |"))
            counted, unproven, flag, unknown = (cell.strip() for cell in row.split("|")[2:6])
            self.assertGreater(int(counted), 30, row)
            self.assertEqual((unproven, unknown), ("0", "0"), row)
            self.assertEqual(flag, f"0 of {counted} read", row)
        self.assertIn("- reads, killed worker: ", report)
        self.assertNotIn("- off, killed worker: ", report)
        self.assertIn("set back from outside: 0 times", report)
        self.assertNotIn("checkFailed", report)
        self.assertNotIn("WARNING: failed", report)
        self.assertIn("paired writes have equal receipts", report)
        self.assertIn("INTERIM", output)
        self.assertTrue(world.released())
        self.assertFalse(Path(world.wsl(bench.LOCK)).exists())

    def test_a_flag_left_set_is_recorded_reset_and_its_sample_not_counted(self):
        world = World(self)
        world.sticks = ("Reads", bench.DIMENSION)
        code, output = self.run_command()
        self.assertEqual(code, 0, output[-3000:])
        folder = next(Path(world.wsl(r"C:\SwAgentBench")).glob("*/fast-mode.md")).parent
        reads = json.loads((folder / "result-wsfast-reads.json").read_text())
        stuck = [s for s in reads["unproven"] if s["flagAfter"]["flag"]]
        self.assertTrue(stuck)
        self.assertEqual({s["write"] for s in stuck}, {"c-part-dimension", "c-loaded-part-dimension"} & {s["write"] for s in stuck})
        self.assertFalse(any(s["flagAfter"]["flag"] for s in reads["samples"]))
        self.assertFalse(world.switches["CommandInProgress"])
        self.assertNotIn("set back from outside: 0 times", (folder / "fast-mode.md").read_text())

    def test_a_probe_that_cannot_read_stops_the_command_before_anything_is_timed(self):
        world = World(self, probe_answers=False)
        with self.assertRaises(bench.Failed) as caught:
            self.run_command()
        self.assertIn("probe cannot read", str(caught.exception))
        self.assertTrue(world.released())

    def test_a_spike_that_never_gets_ready_is_released_even_when_its_folder_is_late(self):
        world = World(self, spike="late")
        with self.assertRaises(bench.Failed):
            self.run_command()
        self.assertTrue(world.released())

    def test_a_check_that_breaks_leaves_the_report_and_the_other_checks(self):
        world = World(self)

        written = []

        def broken(self_, instance):
            written.append(Path(world.wsl(self_.folder), "fast-mode.md").exists())
            raise OSError("no such process")

        self.addCleanup(setattr, bench.Bench, "kill_worker", bench.Bench.kill_worker)
        bench.Bench.kill_worker = broken
        code, output = self.run_command()
        self.assertEqual(code, 0, output[-3000:])
        report = next(Path(world.wsl(r"C:\SwAgentBench")).glob("*/fast-mode.md")).read_text()
        self.assertIn('reads, killed worker: {"checkFailed": "OSError', report)
        self.assertIn("reads, cancelled: ", report)
        self.assertEqual(written, [True, True], "the report must be there before the checks")


def real_result(cells, rounds=4, **meta):
    samples = [sample(name, 5.0 + n, level=level) | dict(round=n, added=1.0, receipt={}) for level, name in cells for n in range(rounds)]
    return dict(meta=dict(set="real", revision="34", product=dict(commit="x", hashes={}), cpu={}, rounds=rounds, productDirty=False,
                          unlocked=False, **meta), samples=samples, warmup=[])


class Series(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = root = Path(folder.name)
        (root / "pristine").mkdir()
        (root / "pristine" / "manifest.json").write_text("{}")
        (root / "pristine" / "big.SLDPRT").write_text("")
        self.made = made = []

        class Fake:
            def __init__(self, args):
                self.args, self.folder, self.instances = args, "run", []
                made.append(args)

            def run(self):
                return {}

            def shutdown(self):
                pass

        monitor = lambda: SimpleNamespace(busy_now=lambda: "", close=lambda: None)
        installed = lambda name, local: SimpleNamespace(product=dict(commit={"wsold": "7303395", "wsnew": "c50e1e3d"}[name]))
        replaced = dict(Bench=Fake, Instance=installed, local_app_data=lambda: "", series_report=lambda *_: "report",
                        Monitor=monitor, ps=lambda *_, **__: "0", sleep=lambda *_: None,
                        wsl=lambda path: str(root / "lock") if path == bench.LOCK else str(root),
                        held_solidworks=lambda year, work: work("ready"))
        for name, value in replaced.items():
            self.addCleanup(setattr, bench, name, getattr(bench, name))
            setattr(bench, name, value)
        self.args = SimpleNamespace(state=str(root / "state.json"), old="wsold", new="wsnew", rounds=4, year="2026", rest=0,
                                    groups="suppress,big", scale="full", expect_old="7303395", expect_new="c50e1e3d")

    def run_series(self):
        with contextlib.redirect_stdout(io.StringIO()):
            bench.series(self.args)

    def test_each_build_goes_first_both_with_and_without_the_save_under_the_held_lock_and_a_restart_goes_on(self):
        self.run_series()
        self.run_series()
        self.assertEqual(len(self.made), 8)
        for write in ("r-assembly-suppress", "r-dump-suppress"):
            seen = {(a.first_round % 2, a.instance[0]) for a in self.made if write in a.only}
            self.assertEqual(seen, {(0, "wsold"), (0, "wsnew"), (1, "wsold"), (1, "wsnew")})
        for args in self.made:
            self.assertTrue(args.warm_pass and args.fixed_order and not args.unlocked)
            self.assertTrue(args.held_lock.ours() is False)  # released after the step
        self.assertFalse((self.root / "lock").exists())

    def test_the_state_of_another_run_is_refused(self):
        self.run_series()
        self.args.rounds = 8
        with self.assertRaises(bench.Failed):
            self.run_series()

    def test_rounds_that_do_not_balance_are_refused(self):
        self.args.rounds = 5
        with self.assertRaises(bench.Failed):
            self.run_series()

    def test_a_failed_step_is_listed_and_the_others_run(self):
        first = bench.Bench.run
        calls = []

        def breaking(self_):
            calls.append(1)
            if len(calls) == 1:
                raise bench.Failed("The curve part was not created")
            return first(self_)

        bench.Bench.run = breaking
        self.run_series()
        state = json.loads((self.root / "state.json").read_text())
        self.assertEqual(len(state["done"]), 7)
        self.assertIn("curve part", state["failures"][0]["error"])


class Stopping(Series):
    def test_a_solidworks_left_running_stops_the_series_after_the_failure_is_saved(self):
        def left(year, work):
            raise bench.LeftRunning("not ended")

        bench.held_solidworks = left
        with self.assertRaises(bench.LeftRunning):
            self.run_series()
        state = json.loads((self.root / "state.json").read_text())
        self.assertEqual((len(state["failures"]), state["done"]), (1, {}))
        self.assertFalse((self.root / "lock").exists())


class Joining(unittest.TestCase):
    CELLS = [cell for cell in bench.REAL_WEIGHTS]

    def test_no_figure_over_all_writes_while_a_weighted_write_or_a_round_is_missing(self):
        text = bench.compare(real_result(self.CELLS), real_result(self.CELLS))
        self.assertIn("| all |", text)
        self.assertNotIn("Change by rounds", text)
        some = [p for p in self.CELLS if p[1] not in bench.BIG_WRITES]
        text = bench.compare(real_result(some), real_result(some))
        self.assertNotIn("| all |", text)
        self.assertIn("NO FIGURE OVER ALL WRITES", text)
        self.assertIn("Covered: 55.5 %", text)
        text = bench.compare(real_result(self.CELLS, incomplete=["9 r-dump-suppress: 3 of 4 samples"]), real_result(self.CELLS))
        self.assertNotIn("| all |", text)
        self.assertIn("INCOMPLETE before: 9 r-dump-suppress: 3 of 4", text)

    def test_the_series_joins_every_group_by_round_and_says_what_is_short(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name)
        self.addCleanup(setattr, bench, "wsl", bench.wsl)
        bench.wsl = lambda path: str(root / path)
        done = {}
        for index, group in enumerate(("suppress", "big")):
            cells = [c for c in self.CELLS if c[1] in bench.SERIES_GROUPS[group]]
            (root / group).mkdir()
            for name in ("wsold", "wsnew"):
                result = real_result(cells, rounds=4 if group == "suppress" else 3)
                (root / group / f"result-{name}.json").write_text(json.dumps(result))
            done[f"{group}-0"] = dict(folder=group, group=group, round=index)
        args = SimpleNamespace(old="wsold", new="wsnew", groups="suppress,big", rounds=4)
        text = bench.series_report(args, dict(done=done, failures=[]), root)
        joined = json.loads((root / "result-wsnew.json").read_text())
        self.assertEqual(len(joined["samples"]), 4 + 3 * 3)
        self.assertIn("INCOMPLETE", text)
        self.assertIn("| wsold | 10 | r-assembly-suppress | 4 | 0 | 0 | 0 |", text)
        self.assertIn("Steps that failed (set-up or lock): 0.", text)
        self.assertIn("| without dump/suppress on the large part |", text)
        self.assertIn("Acceptance (", text)


class Warm(unittest.TestCase):
    def test_the_warm_pass_runs_every_write_on_both_builds_and_counts_none(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.addCleanup(setattr, bench, "ps", bench.ps)
        self.addCleanup(setattr, bench, "wsl_cores", bench.wsl_cores)
        bench.ps = lambda script, **__: "False False 1x1" if "BenchSee" in script else ""
        bench.wsl_cores = lambda *_: 0.0
        b, one, client = fake_bench(folder.name, "real")
        two = SimpleNamespace(**vars(one))
        two.spec, two.measured, two.samples, two.outputs = "two", [], [], {}
        for instance in (one, two):
            instance.unproven = []
        b.instances, b.only = [one, two], {"r-assembly-suppress"}
        b.lock = bench.nullcontext()
        ran = []
        b.switch = lambda instance: ran.append(instance.spec) or setattr(b, "current", instance)
        b.close_documents, b.stop = lambda: None, lambda instance: None
        b.real_context = lambda *_: None
        b.warm_pass(2)
        self.assertEqual(ran, ["one", "two"])
        self.assertEqual((one.measured, two.measured, one.samples, b.current, b.warming), ([], [], [], None, False))


class Modes(Series):
    def setUp(self):
        self.kept = bench.modes_report
        super().setUp()
        self.addCleanup(setattr, bench, "modes_report", self.kept)
        bench.modes_report = lambda *_: "report"

    def test_the_modes_of_one_build_take_turns_on_the_writes_that_open_walk_or_rebuild(self):
        self.args.modes, self.args.groups = "reads,reads+snippet", None
        self.run_series()
        self.assertEqual(len(self.made), 8)
        for args in self.made:
            self.assertEqual(sorted(args.instance), ["wsnew:reads", "wsnew:reads+snippet"])
            self.assertTrue(args.warm_pass)
        ran = {write for args in self.made for write in args.only.split(",")}
        self.assertEqual(ran, {"r-drawing-pdf", "r-dump-suppress", "r-open-errors", "r-open-errors-unsaved"})
        firsts = {(a.first_round % 2, a.instance[0]) for a in self.made if "r-open-errors" in a.only}
        self.assertEqual(len(firsts), 4)

    def test_two_rounds_have_each_mode_first_once_and_a_stop_file_ends_between_steps(self):
        self.args.modes, self.args.groups = "reads,reads+snippet", None
        first = bench.Bench.shutdown

        def stopping(self_):
            if self_.args.first_round == 1 and "r-open-errors" in self_.args.only:
                (self.root / "stop").write_text("")
            return first(self_)

        bench.Bench.shutdown = stopping
        self.run_series()
        self.assertEqual(len(self.made), 4)
        self.assertEqual({a.instance[0] for a in self.made if a.first_round == 0}, {"wsnew:reads"})
        self.assertEqual({a.instance[0] for a in self.made if a.first_round == 1}, {"wsnew:reads+snippet"})
        self.assertEqual(self.args.rounds, 2)

    def test_the_report_names_what_differs_between_the_modes(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name)
        bench.wsl = lambda path: str(root / path)
        cells = [c for c in bench.REAL_WEIGHTS if c[1] == "r-drawing-pdf"]
        (root / "run").mkdir()
        for name, veto, read in (("wsnew-reads", [], "a"), ("wsnew-reads-snippet", ['{"call": "save"}'], "b")):
            result = real_result(cells)
            for s in result["samples"]:
                s.update(changeId=f"{name}-{s['level']}-{s['round']}", snippet=4.0, receipt=dict(result=dict(digest=read)),
                         notices=dict(vetoedSaves=veto), flagAfter=dict(flag=False))
            result["checks"] = {"edit and rebuild": dict(ok=True, flag=False, notices=dict(vetoedSaves=veto))}
            (root / "run" / f"result-{name}.json").write_text(json.dumps(result))
        args = SimpleNamespace(new="wsnew", modes="reads,reads+snippet", groups="drawing", rounds=4)
        text = self.kept(args, dict(done={"drawing-0": dict(folder="run", group="drawing", round=0)}, failures=[]), root)
        self.assertIn("differ in 8 of 8 pairs", text)
        self.assertIn("vetoedSaves", text)
        self.assertIn("edit and rebuild: DIFFERENT in 1 of 1 holds (drawing-0)", text)
        self.assertIn("| reads+snippet | 8 | 0 | 0 | 0 |", text)
        self.assertIn("20.3 %", text)
        for name in ("wsnew-reads", "wsnew-reads-snippet"):
            path = root / "run" / f"result-{name}.json"
            result = json.loads(path.read_text())
            result["checks"] = {"save of an undeclared unsaved document": dict(ok=True, notices=dict(vetoedSaves=[])),
                                "save of a declared unsaved document": dict(checkFailed="x")}
            result["samples"], result["unproven"] = [], result["samples"]
            path.write_text(json.dumps(result))
        text = self.kept(args, dict(done={"drawing-0": dict(folder="run", group="drawing", round=0)}, failures=[]), root)
        self.assertIn("CHECK DID NOT WORK (no save was vetoed under reads)", text)
        self.assertIn("CHECK DID NOT WORK (it failed or did not run)", text)
        self.assertIn("INCOMPLETE", text)
        self.assertIn("| reads | 0 | 8 |", text)


class Notices(unittest.TestCase):
    def test_identifiers_are_left_out_and_the_stamps_movement_kept(self):
        report = lambda ref, stamp: dict(documents=dict(changed=[dict(documentRef=ref, path=r"C:\a\p.SLDPRT", dirty=[False, True],
                                                                     stamp=stamp)]), findings=[dict(kind="copiesPruned")])
        self.assertEqual(bench.notices(report("x", [1, 5])), bench.notices(report("y", [11, 15])))
        veto = lambda at: dict(vetoedSaves=[dict(at=at, call="save", path="p")])
        self.assertEqual(bench.notices(veto("2026-12-27T17:20:32+00:00")), bench.notices(veto("2026-12-27T17:21:36+00:00")))
        self.assertNotEqual(bench.notices(report("x", [1, 5])), bench.notices(report("x", [1, 6])))


class KeptFixtures(unittest.TestCase):
    def test_a_second_build_keeps_the_pristine_fixtures_and_takes_nothing_from_work(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name)
        for name, value in dict(wsl=lambda path: folder.name, ps=lambda *_, **__: "1000").items():
            self.addCleanup(setattr, bench, name, getattr(bench, name))
            setattr(bench, name, value)
        (root / ".bench-fixtures").write_text("")
        (root / "work").mkdir()
        (root / "pristine").mkdir()
        sizes = {}
        for _, name, _ in bench.real_files("smoke"):
            megabytes = 20 if name.startswith("big") else 2 if name.startswith("mid") else 0
            with (root / "pristine" / name).open("wb") as file:
                file.truncate(megabytes * 1_000_000 + 1)
            sizes[name] = (root / "pristine" / name).stat().st_size
            (root / "work" / name).write_text("edited by a run")
        manifest = json.dumps(dict(sizes=sizes))
        (root / "pristine" / "manifest.json").write_text(manifest)
        b, _, client = fake_bench(folder.name, "real")
        b.scale, b.root = "smoke", "root"
        b.real_fixtures()
        self.assertEqual(client.calls, [])
        self.assertEqual((root / "pristine" / "manifest.json").read_text(), manifest)
        (root / "pristine" / "small-00.SLDPRT").write_text("changed")
        with self.assertRaises(bench.Failed) as caught:
            b.real_fixtures()
        self.assertIn("--delete", str(caught.exception))


class Lock(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.path = str(Path(folder.name) / "measuring.lock")

    def test_held_only_inside_the_block_and_released_on_failure(self):
        with self.assertRaises(RuntimeError):
            with bench.MeasuringLock(self.path, lambda: ""):
                self.assertTrue(Path(self.path).exists())
                raise RuntimeError("write failed")
        self.assertFalse(Path(self.path).exists())

    def test_gives_the_lock_back_when_the_pc_stays_busy(self):
        with self.assertRaises(bench.Failed):
            with bench.MeasuringLock(self.path, lambda: "1 testhost.exe", wait=0):
                pass
        self.assertFalse(Path(self.path).exists())

    def test_holds_the_lock_while_waiting_for_builds_to_finish(self):
        seen = []

        def busy():
            seen.append(Path(self.path).exists())
            return "" if len(seen) > 1 else "1 testhost.exe"

        with bench.MeasuringLock(self.path, busy, poll=0):
            pass
        self.assertEqual(seen, [True, True])

    def test_takes_over_the_lock_of_a_run_that_died(self):
        Path(self.path).write_text("write-speed-bench pid 999999999 since then")
        with bench.MeasuringLock(self.path, lambda: "", wait=0):
            self.assertIn(f"pid {os.getpid()} ", Path(self.path).read_text())
        self.assertFalse(Path(self.path).exists())

    def test_a_lock_taken_over_by_another_is_noticed_and_left(self):
        with bench.MeasuringLock(self.path, lambda: "") as lock:
            self.assertTrue(lock.ours())
            Path(self.path).write_text("other")
            self.assertFalse(lock.ours())
        self.assertEqual(Path(self.path).read_text(), "other")

    def test_rests_before_taking_the_lock_again(self):
        lock = bench.MeasuringLock(self.path, lambda: "", rest=0.2)
        with lock:
            pass
        started = monotonic()
        with lock:
            self.assertGreaterEqual(monotonic() - started, 0.18)

    def test_leaves_another_holders_lock_alone(self):
        Path(self.path).write_text("other")
        with self.assertRaises(bench.Failed):
            with bench.MeasuringLock(self.path, lambda: "", wait=0):
                pass
        self.assertEqual(Path(self.path).read_text(), "other")


class Reports(unittest.TestCase):
    def test_compare_shows_the_change_and_warns_about_another_revision(self):
        text = bench.compare(result([sample("u-open-read-close", 10.0)]), result([sample("u-open-read-close", 4.0)], revision="34.1.1"))
        self.assertIn("WARNING: revision differs", text)
        self.assertIn("| 15 | u-open-read-close | 10.0 → 4.0 |", text)

    def test_table_names_the_product_and_each_writes_share(self):
        text = bench.table(result([sample("u-open-read-close", 3.0, before=1.0, snippet=1.5, after=0.5, added=1.5)], product=product("a")))
        self.assertIn("aaaaaaaa", text)
        self.assertIn("| 15 | u-open-read-close | unrestricted | 7.1 | 3.0 / 3.0 | 1.0 / 1.0 | 1.5 / 1.5 | 0.5 / 0.5 | 1.5 / 1.5 | 0/1 |", text)
        self.assertIn("**everyday, weighted**", text)


class Merging(unittest.TestCase):
    def test_merged_runs_are_summarized_together(self):
        one, two = result([sample("c-create-part", 1.0, level=1)]), result([sample("c-create-part", 9.0, level=50)])
        merged = bench.merge([one, two])
        self.assertEqual(sorted(merged["summary"]["levels"]), [1, 50])
        self.assertEqual(len(merged["samples"]), 2)

    def test_a_later_run_of_a_write_replaces_the_earlier_one(self):
        merged = bench.merge([result([sample("c-create-part", 1.0, ok=False), sample("c-first-save", 2.0)]),
                              result([sample("c-create-part", 9.0)])])
        self.assertEqual([(s["write"], s["total"]) for s in merged["samples"]], [("c-first-save", 2.0), ("c-create-part", 9.0)])

    def test_appended_runs_add_rounds_and_keep_them_apart(self):
        one = result([sample("c-create-part", 1.0) | dict(round=0)])
        merged = bench.merge([one, one], append=True)
        self.assertEqual([s["round"] for s in merged["samples"]], [0, 100])

    def test_a_result_from_before_there_were_sets_merges_with_the_small_set(self):
        samples = [sample("c-create-part", 1.0)]
        self.assertEqual(len(bench.merge([result(samples), result(samples, set="small")])["samples"]), 1)

    def test_runs_of_another_revision_do_not_merge(self):
        with self.assertRaises(bench.Failed):
            bench.merge([result([sample("c-create-part", 1.0)]), result([sample("c-create-part", 1.0)], revision="34.1.1")])


def product(mark):
    return dict(commit=mark * 40, hashes={"bridge": mark * 64, "host": mark * 64, "kit": mark * 64})


def rounds(write, totals, level=15, **fields):
    return [sample(write, total, level=level, added=total / 2) | dict(round=n) | fields for n, total in enumerate(totals)]


class NoFalseGain(unittest.TestCase):
    def test_a_write_that_starts_failing_is_named_and_withholds_the_weighted_rows(self):
        before = result(rounds("u-part-edit-save", [2.0] * 5) + rounds("c-first-save", [60.0] * 5))
        after = result(rounds("u-part-edit-save", [2.0] * 5) + rounds("c-first-save", [1.0] * 5, ok=False))
        text = bench.compare(before, after)
        self.assertIn("WARNING: failed after: c-first-save at 15", text)
        self.assertIn("WEIGHTED ROWS WITHHELD", text)
        self.assertNotIn("everyday, weighted", text)
        self.assertIn("WARNING: failed: c-first-save at 15", bench.table(after))
        self.assertNotIn("| **everyday, weighted**", bench.table(after))

    def test_different_level_sets_are_weighted_over_what_both_ran(self):
        before = result(rounds("u-part-edit-save", [2.0] * 5) + rounds("u-part-edit-save", [50.0] * 5, level=50))
        after = result(rounds("u-part-edit-save", [2.0] * 5))
        text = bench.compare(before, after)
        self.assertIn("WARNING: not run after: u-part-edit-save at 50", text)
        self.assertIn("| all | **everyday, weighted, total** | 2.0 → 2.0 |", text)


class Products(unittest.TestCase):
    def test_runs_of_different_binaries_do_not_merge(self):
        with self.assertRaises(bench.Failed):
            bench.merge([result(rounds("c-create-part", [1.0]), product=product("a")),
                         result(rounds("c-create-part", [1.0]), product=product("b"))])

    def test_compare_names_the_products_and_warns_when_one_is_not_recorded(self):
        samples = rounds("c-create-part", [1.0] * 5)
        text = bench.compare(result(samples, product=product("a")), result(samples, product=product("b")))
        self.assertIn("aaaaaaaa", text)
        self.assertIn("bbbbbbbb", text)
        self.assertIn("WARNING: the product is not recorded", bench.compare(result(samples), result(samples, product=product("b"))))


class Noise(unittest.TestCase):
    def test_a_drift_inside_the_spread_between_runs_is_not_a_change(self):
        before = result(rounds("u-part-edit-save", [9.2, 9.7, 9.7, 10.0, 11.3]))
        after = result(rounds("u-part-edit-save", [11.6, 12.0, 12.1, 12.3, 12.8]))
        row = next(line for line in bench.compare(before, after).splitlines() if "| u-part-edit-save |" in line)
        self.assertIn("within noise", row)
        self.assertIn("9.2 to 11.3", row)
        self.assertIn("11.6 to 12.8", row)

    def test_alternated_rounds_that_all_move_one_way_are_a_change(self):
        before = result(rounds("u-part-edit-save", [10.0, 11.0, 12.0, 13.0, 14.0]), pair="s1")
        after = result(rounds("u-part-edit-save", [8.0, 9.0, 10.0, 11.0, 12.0]), pair="s1")
        self.assertIn("faster", bench.compare(before, after))

    def test_compare_warns_about_runs_that_are_not_comparable(self):
        calm = result(rounds("u-part-edit-save", [2.0] * 5, cpu=30.0), pair="s1")
        loaded = result(rounds("u-part-edit-save", [2.0] * 5, cpu=99.0, buildsDuring=True), pair="s1", unlocked=True, productDirty=True)
        text = bench.compare(calm, loaded)
        for words in ("unlocked", "dirty", "builds ran during", "CPU load differs"):
            self.assertIn(words, text)


if __name__ == "__main__":
    unittest.main()
