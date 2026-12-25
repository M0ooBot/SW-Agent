import importlib.util
import tempfile
import unittest
from pathlib import Path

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
    def test_failed_and_apart_writes_stay_out_of_the_everyday_figures(self):
        samples = [sample("u-drawing-edit-pdf", 2.0), sample("u-drawing-edit-pdf", 50.0, ok=False), sample("h-loft", 99.0),
                   sample("c-create-part", 8.0)]
        at = bench.summarize(samples)["levels"][15]
        self.assertEqual(at["writes"]["u-drawing-edit-pdf"]["failed"], 1)
        self.assertEqual(at["groups"]["everyday"]["total"], dict(median=2.0, p90=8.0))
        self.assertEqual(at["groups"]["checked"]["total"]["median"], 8.0)
        self.assertEqual(at["groups"]["unrestricted"]["total"]["median"], 2.0)

    def test_a_write_weighs_the_same_however_often_it_ran(self):
        samples = [sample("c-part-dimension", 100.0) for _ in range(20)] + [sample("u-drawing-edit-pdf", 1.0)]
        self.assertEqual(bench.summarize(samples)["overall"]["total"]["median"], 1.0)

    def test_a_level_weighs_its_share_of_real_writes_not_its_sample_count(self):
        samples = [sample("c-create-part", 1.0, level=1)] + [sample("c-create-part", 30.0, level=50) for _ in range(40)]
        overall = bench.summarize(samples)["overall"]["total"]
        self.assertEqual(overall, dict(median=1.0, p90=30.0))

    def test_a_write_with_no_success_is_named(self):
        summary = bench.summarize([sample("c-first-save", 1.0, ok=False), sample("u-drawing-edit-pdf", 1.0)])
        self.assertEqual(summary["levels"][15]["groups"]["everyday"]["noSuccessfulRun"], ["c-first-save"])

    def test_every_write_has_a_route_and_either_a_weight_or_apart(self):
        for name, spec in bench.WRITES.items():
            self.assertIn(spec["route"], ("checked", "unrestricted"), name)
            self.assertNotEqual(spec["weight"] > 0, "apart" in spec, name)

    def test_the_level_shares_cover_all_writes(self):
        self.assertAlmostEqual(sum(bench.LEVELS.values()), 1.0)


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

    def test_leaves_another_holders_lock_alone(self):
        Path(self.path).write_text("other")
        with self.assertRaises(bench.Failed):
            with bench.MeasuringLock(self.path, lambda: "", wait=0):
                pass
        self.assertEqual(Path(self.path).read_text(), "other")


class Reports(unittest.TestCase):
    def test_compare_shows_the_change_and_warns_about_another_revision(self):
        text = bench.compare(result([sample("u-drawing-edit-pdf", 10.0)]), result([sample("u-drawing-edit-pdf", 4.0)], revision="34.1.1"))
        self.assertIn("WARNING: revision differs", text)
        self.assertIn("| 15 | u-drawing-edit-pdf | 10.0 | 4.0 | -6.0 |", text)

    def test_table_names_the_commit_and_the_weighted_rows(self):
        text = bench.table(result([sample("u-drawing-edit-pdf", 3.0, before=1.0, snippet=1.5, after=0.5, added=1.5)]))
        self.assertIn("aaaaaaaa", text)
        self.assertIn("| 15 | u-drawing-edit-pdf | unrestricted | 78 | 3.0 / 3.0 | 1.0 / 1.0 | 1.5 / 1.5 | 0.5 / 0.5 | 1.5 / 1.5 | 0/1 |", text)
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

    def test_runs_of_another_revision_do_not_merge(self):
        with self.assertRaises(bench.Failed):
            bench.merge([result([sample("c-create-part", 1.0)]), result([sample("c-create-part", 1.0)], revision="34.1.1")])


if __name__ == "__main__":
    unittest.main()
