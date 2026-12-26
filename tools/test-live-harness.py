#!/usr/bin/env python3
"""The live scripts' handling of the SolidWorks they start (s11-s2-acceptance.py), without SolidWorks: the script that ends
one runs on a stand-in process, with a stand-in for what SolidWorks would answer. Run from WSL: python3 tools/test-live-harness.py
"""

import importlib.util
import io
import os
from pathlib import Path
import signal
from types import SimpleNamespace
import unittest

_spec = importlib.util.spec_from_file_location("s2", Path(__file__).with_name("s11-s2-acceptance.py"))
s2 = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s2)

ROOT = r"C:\SwAgentSpikes\run"
OWN = ["", ROOT + r"\fixtures\a.SLDPRT", r"C:\Temp\swx\VC~~\b^a.sldprt"]


def solidworks(paths=(), loaded=True, closes=True):
    """PowerShell standing in for the object SolidWorks registers, holding documents with these paths."""
    held = ",".join(f"'{path}'" for path in paths)
    return (f"$(if ($null -eq $global:held) {{ $global:held = [Collections.ArrayList]@({held}) }}; "
            f"[pscustomobject]@{{ StartupProcessCompleted = ${str(loaded).lower()} }} | "
            "Add-Member -PassThru ScriptMethod GetDocuments { foreach ($p in $global:held) { [pscustomobject]@{ Path = $p } | "
            "Add-Member -PassThru ScriptMethod GetPathName { $this.Path } } } | "
            f"Add-Member -PassThru ScriptMethod CloseAllDocuments {{ param($unsaved) if (${str(closes).lower()}) {{ $global:held.Clear() }} }})")


class StandIn(unittest.TestCase):
    """A process of the test's own, standing in for SolidWorks."""

    def setUp(self):
        made = s2.ps("$p = Start-Process powershell.exe -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile','-Command',"
                     "'Start-Sleep 300'; \"$($p.Id) $($p.StartTime.ToUniversalTime().Ticks)\"")
        self.pid, self.ticks = map(int, made.split())
        self.addCleanup(lambda: s2.ps(f"Stop-Process -Id {self.pid} -Force -ErrorAction SilentlyContinue; exit 0"))

    def alive(self):
        return s2.ps(f"[bool](Get-Process -Id {self.pid} -ErrorAction SilentlyContinue)") == "True"

    def close(self, lookup, idle="$true", ticks=None):
        return s2.close_solidworks(self.pid, ticks or self.ticks, [ROOT], wait=5, lookup=lookup, idle_window=idle)

    def test_an_idle_one_holding_only_the_runs_documents_is_ended(self):
        self.assertEqual("ended", self.close(solidworks(OWN)))
        self.assertFalse(self.alive())

    def test_one_that_never_registers_is_left_as_still_starting(self):
        self.assertEqual("left: still starting", self.close(s2.LOOKUP))
        self.assertTrue(self.alive())

    def test_one_still_loading_is_left(self):
        self.assertEqual("left: still starting", self.close(solidworks(loaded=False)))
        self.assertTrue(self.alive())

    def test_one_showing_a_dialog_is_left(self):
        self.assertIn("a dialog is open", self.close(solidworks(), idle="$false"))
        self.assertTrue(self.alive())

    def test_one_holding_a_document_the_run_did_not_make_is_left(self):
        for path in (r"C:\Users\someone\mine.SLDPRT", ROOT + r"-other\a.SLDPRT"):
            self.assertIn("did not make", self.close(solidworks([*OWN, path])))
            self.assertTrue(self.alive())

    def test_one_whose_documents_do_not_close_is_left(self):
        self.assertEqual("left: its documents did not close", self.close(solidworks(OWN, closes=False)))
        self.assertTrue(self.alive())

    def test_a_process_id_reused_by_another_process_is_not_touched(self):
        self.assertEqual("gone", self.close(solidworks(), ticks=self.ticks + 1))
        self.assertTrue(self.alive())

    def test_a_started_one_stops_the_next_start_until_it_is_gone(self):
        folder = r"C:\SwAgentSpikes\test-live-harness-" + str(os.getpid())
        self.addCleanup(lambda: s2.ps(f"Remove-Item -Recurse -Force '{folder}' -ErrorAction SilentlyContinue; exit 0"))
        s2.mark_started(self.pid, self.ticks, folder)
        self.assertEqual([self.pid], s2.still_running(folder))
        s2.ps(f"Stop-Process -Id {self.pid} -Force; Wait-Process -Id {self.pid} -ErrorAction SilentlyContinue")
        self.assertEqual([], s2.still_running(folder))


class CleanUp(unittest.TestCase):
    def run_with(self, how):
        run = s2.Run.__new__(s2.Run)
        run.args = SimpleNamespace(keep_solidworks=False)
        run.folder, run.sw, run.awake, run.stopping = ROOT, (4242, 1), None, False
        run.client = run.bridge = None
        run.evidence = io.StringIO()
        run.events = []
        run.record = lambda event, **fields: run.events.append(event)
        self.patch("close_solidworks", lambda *given, **named: how)
        return run

    def patch(self, name, value):
        before = getattr(s2, name)
        setattr(s2, name, value)
        self.addCleanup(setattr, s2, name, before)

    def test_a_solidworks_left_running_fails_the_run_and_names_it(self):
        run = self.run_with("left: still starting")
        with self.assertRaisesRegex(s2.Failed, "PID 4242 is left running .still starting."):
            run.close()
        self.assertIn("solidworks.leftRunning", run.events)
        self.assertTrue(run.evidence.closed)

    def test_an_ended_one_does_not(self):
        run = self.run_with("ended")
        run.close()
        self.assertIn("solidworks.stopped", run.events)

    def test_nothing_is_started_beside_one_left_running(self):
        run = self.run_with("ended")
        self.patch("still_running", lambda: [4242])
        with self.assertRaisesRegex(s2.Failed, "PID 4242"):
            run.start_solidworks()

    def test_a_second_stop_signal_does_not_cut_the_clean_up_short(self):
        run = self.run_with("ended")
        heard = []
        before = signal.signal(signal.SIGTERM, lambda *received: heard.append(received))
        self.addCleanup(signal.signal, signal.SIGTERM, before)
        run.stop_bridge = lambda: os.kill(os.getpid(), signal.SIGTERM)
        run.close()
        self.assertEqual([], heard)
        self.assertIn("solidworks.stopped", run.events)
        os.kill(os.getpid(), signal.SIGTERM)
        self.assertEqual(1, len(heard))


if __name__ == "__main__":
    unittest.main()
