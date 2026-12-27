#!/usr/bin/env python3
"""The live scripts' handling of the SolidWorks they start (s11-s2-acceptance.py), without SolidWorks: the script that ends
one runs on a stand-in process, with a stand-in for what SolidWorks would answer. Run from WSL: python3 tools/test-live-harness.py
"""

import base64
import importlib.util
import io
import os
from pathlib import Path
import signal
from time import monotonic, monotonic_ns, sleep
from types import SimpleNamespace
import unittest

_spec = importlib.util.spec_from_file_location("s2", Path(__file__).with_name("s11-s2-acceptance.py"))
s2 = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s2)

# No test may so much as look into the user's temporary folder: a script that names it is not run.
_run = s2.ps


def _guarded(script, timeout=300):
    if "GetTempPath" in script:
        raise AssertionError("A test's script names the real temporary folder")
    return _run(script, timeout=timeout)


s2.ps = _guarded

ROOT = r"C:\SwAgentSpikes\run"
DATA = r"C:\Users\someone\AppData\Local\SwAgentData-x"
OWN = [ROOT + r"\fixtures\a.SLDPRT", r"C:\Temp\swx\VC~~\b^a.sldprt"]


def solidworks(paths=(), loaded=True, closes=True):
    """PowerShell standing in for the object SolidWorks registers. A path without a backslash is an untitled document's title."""
    held = ",".join(f"'{path}'" for path in paths)
    return (f"$(if ($null -eq $global:held) {{ $global:held = [Collections.ArrayList]@({held}) }}; "
            f"[pscustomobject]@{{ StartupProcessCompleted = ${str(loaded).lower()} }} | "
            "Add-Member -PassThru ScriptMethod GetDocuments { foreach ($d in $global:held) { [pscustomobject]@{ Name = $d } | "
            "Add-Member -PassThru ScriptMethod GetPathName { if ($this.Name.Contains('\\')) { $this.Name } else { '' } } | "
            "Add-Member -PassThru ScriptMethod GetTitle { $this.Name } } } | "
            f"Add-Member -PassThru ScriptMethod CloseAllDocuments {{ param($unsaved) if (${str(closes).lower()}) {{ $global:held.Clear() }} }})")


# A process with a dialog window of its own, unowned and off the screen, so that nothing comes to the front.
DIALOG = r"""
Add-Type -Name U -Namespace T -MemberDefinition '[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern System.IntPtr CreateWindowEx(int ex, string cls, string name, uint style, int x, int y, int w, int h, System.IntPtr parent, System.IntPtr menu, System.IntPtr instance, System.IntPtr param);'
$box = [T.U]::CreateWindowEx(0x08000080, '#32770', 'stand-in', 2415919104, -30000, -30000, 200, 100, 0, 0, 0, 0)
$null = [T.U]::CreateWindowEx(0, 'Button', 'BUTTON', 0x50000000, 0, 0, 50, 20, $box, 0, 0, 0)
if ('TEXT') { $null = [T.U]::CreateWindowEx(0, 'Static', 'TEXT', 0x50000000, 0, 30, 180, 20, $box, 0, 0, 0) }
if ($box -ne [IntPtr]::Zero -and [int64]$box -ne 0) { New-Item -ItemType File -Force 'READY' | Out-Null }
Start-Sleep 300
"""


class StandIn(unittest.TestCase):
    """A process of the test's own, standing in for SolidWorks."""

    command = "Start-Sleep 300"
    spinning = "while ($true) { }"

    def setUp(self):
        self.folder = r"C:\SwAgentSpikes\test-live-harness-" + str(os.getpid())
        self.addCleanup(lambda: s2.ps(f"Remove-Item -Recurse -Force '{self.folder}' -ErrorAction SilentlyContinue; exit 0"))
        self.pid, self.ticks = self.process(self.command)

    def process(self, command):
        encoded = base64.b64encode(command.encode("utf-16-le")).decode()
        made = s2.ps("$p = Start-Process powershell.exe -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile',"
                     f"'-EncodedCommand','{encoded}'; \"$($p.Id) $($p.StartTime.ToUniversalTime().Ticks)\"")
        pid, ticks = map(int, made.split())
        self.addCleanup(lambda: s2.ps(f"Stop-Process -Id {pid} -Force -ErrorAction SilentlyContinue; exit 0"))
        return pid, ticks

    def alive(self):
        return s2.ps(f"[bool](Get-Process -Id {self.pid} -ErrorAction SilentlyContinue)") == "True"

    def close(self, lookup, idle="$true", ticks=None, titles=(), wait=6, settle=0, pid=None):
        return s2.close_solidworks(pid or self.pid, ticks or self.ticks, [ROOT, DATA], titles, wait=wait, settle=settle, pause=1,
                                   lookup=lookup, idle_window=idle, folder=self.folder)

    def left(self, answer, how):
        self.assertIn(how, answer)
        self.assertTrue(answer.startswith("left: "), answer)
        self.assertTrue(self.alive())


class Closing(StandIn):
    def test_an_idle_one_holding_only_the_runs_documents_is_ended_and_forgotten(self):
        s2.ps(f"New-Item -ItemType File -Force '{self.folder}\\{self.pid}-{self.ticks}' | Out-Null")
        paths = [*OWN, DATA + r"\copies\c.SLDPRT", "Part1"]
        self.assertEqual("ended", self.close(solidworks(paths), titles=["Part1"]))
        self.assertFalse(self.alive())
        self.assertEqual("False", s2.ps(f"Test-Path '{self.folder}\\{self.pid}-{self.ticks}'"))

    def test_it_is_looked_for_under_the_name_it_registers(self):
        sent = []
        before = s2.ps
        s2.ps = lambda script, timeout=0: sent.append(script) or "left: x"
        try:
            s2.close_solidworks(4242, 1, [ROOT])
        finally:
            s2.ps = before
        self.assertIn("[OwnSolidWorks]::Find('SolidWorks_PID_4242')", sent[0])

    def test_one_that_never_registers_is_left_as_still_starting(self):
        self.left(self.close(s2.LOOKUP), "still starting")

    def test_one_still_loading_is_left(self):
        self.left(self.close(solidworks(loaded=False)), "still starting")

    def test_one_whose_window_is_not_ready_is_left(self):
        self.left(self.close(solidworks(), idle="$false"), "a dialog is open")

    def test_idle_must_last_for_the_settling_time(self):
        self.left(self.close(solidworks(), wait=5, settle=30), "not been idle for long enough")

    def test_idle_broken_now_and_then_never_adds_up(self):
        busy = "((++$global:looks) % 3) -ne 0"
        self.left(self.close(solidworks(), idle=busy, wait=9, settle=4), "")

    def test_one_using_the_processor_is_not_idle(self):
        self.pid, self.ticks = self.process(self.spinning)
        self.left(self.close(solidworks(), wait=10, settle=3), "using the processor")

    def test_the_idle_time_measured_is_told(self):
        measured = []
        self.assertEqual("ended", s2.close_solidworks(self.pid, self.ticks, [ROOT], wait=20, settle=3, pause=1, lookup=solidworks(),
                                                      idle_window="$true", folder=self.folder, measured=measured))
        self.assertRegex(measured[0], r"^idle: [0-9.]+ s of processor time over [0-9]+ s$")

    def test_nothing_is_killed_after_the_deadline(self):
        # Idle from the third look on, which is past the deadline with the settling time to come.
        late = "(++$global:looks) -ge 3"
        self.left(self.close(solidworks(), idle=late, wait=3, settle=2), "")

    def test_one_holding_a_document_the_run_did_not_make_is_left(self):
        for document in (r"C:\Users\someone\mine.SLDPRT", ROOT + r"-other\a.SLDPRT", "Part7"):
            self.left(self.close(solidworks([*OWN, document]), titles=["Part1"]), "did not make")

    def test_one_whose_documents_do_not_close_is_left(self):
        self.left(self.close(solidworks(OWN, closes=False)), "did not close")

    def test_a_process_id_reused_by_another_process_is_not_touched(self):
        self.assertEqual("gone", self.close(solidworks(), ticks=self.ticks + 1))
        self.assertTrue(self.alive())


class Dialogs(StandIn):
    def dialog(self, text, button="Yes"):
        ready = self.folder + "\\ready-" + str(monotonic_ns())
        s2.ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.pid, self.ticks = self.process(DIALOG.replace("BUTTON", button).replace("TEXT", text).replace("READY", ready))
        deadline = monotonic() + 60
        while s2.ps(f"Test-Path '{ready}'") != "True":
            self.assertLess(monotonic(), deadline)
            sleep(1)

    def dialogs(self):
        return s2.ps(s2.WINDOWS + f"[OwnSolidWorks]::Dialogs({self.pid})")

    def test_one_showing_an_unowned_dialog_with_a_button_is_left(self):
        self.dialog("Continue?")
        self.left(self.close(solidworks()), "a dialog is open")

    def test_the_components_updating_panel_does_not_count(self):
        self.dialog("Components Updating")
        self.assertIn("caption=stand-in", self.dialogs())
        self.assertEqual("ended", self.close(solidworks()))

    def test_a_components_panel_with_a_close_button_does_not_count(self):
        for title in ("Components", "Components Update"):
            with self.subTest(title):
                self.dialog(title, button="&Close")
                self.assertEqual("ended", self.close(solidworks()))

    def test_components_without_a_close_button_is_a_question(self):
        self.dialog("Components")
        self.left(self.close(solidworks()), "a dialog is open")


class Starting(StandIn):
    def start(self, name):
        return s2.start_disposable(r"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", 10,
                                   s2.new_temp_folder(self.folder),
                                   command="powershell.exe -NoProfile -WindowStyle Hidden -Command Start-Sleep 60", name=name,
                                   folder=self.folder)

    def test_a_start_is_recorded_in_the_call_that_makes_it(self):
        pid, ticks = self.start("no-such-process")
        self.addCleanup(lambda: s2.ps(f"Stop-Process -Id {pid} -Force -ErrorAction SilentlyContinue; exit 0"))
        self.assertEqual("True", s2.ps(f"Test-Path '{self.folder}\\{pid}-{ticks}'"))

    def test_nothing_is_started_beside_one_that_runs_and_the_text_says_whose(self):
        s2.ps(f"New-Item -ItemType File -Force '{self.folder}\\{self.pid}-{self.ticks}' | Out-Null")
        with self.assertRaises(s2.Failed) as refused:
            self.start("powershell")
        text = str(refused.exception)
        self.assertIn("of an earlier run is still running", text)
        self.assertIn(str(self.pid), text.split("of an earlier run")[1].split(".")[0])
        self.assertIn("no run started is running", text)
        self.assertIn("possibly yours", text)


POWERSHELL = r"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"
# What a process started as SolidWorks is started writes about the environment it got.
TELL = ("powershell.exe -NoProfile -WindowStyle Hidden -Command \"Set-Content -LiteralPath (Join-Path $env:TEMP 'told') "
        "-Value @($env:TEMP, $env:TMP, $env:USERPROFILE, $env:APPDATA, $env:PATH); Start-Sleep 30\"")


class TemporaryFolders(unittest.TestCase):
    """Each disposable SolidWorks' own temporary folder, under a root of the test's own."""

    def setUp(self):
        self.root = r"C:\SwAgentSpikes\test-live-harness-temp-" + str(os.getpid())
        s2.ps(f"New-Item -ItemType Directory -Force '{self.root}' | Out-Null")
        self.addCleanup(lambda: s2.ps(f"Remove-Item -Recurse -Force '{self.root}' -ErrorAction SilentlyContinue; exit 0"))
        self.temp = s2.new_temp_folder(self.root)

    def start(self, **named):
        pid, ticks = s2.start_disposable(POWERSHELL, 10, self.temp, name="no-such-process", folder=self.root + r"\started",
                                         **named)
        self.addCleanup(lambda: s2.ps(f"Stop-Process -Id {pid} -Force -ErrorAction SilentlyContinue; exit 0"))
        return pid, ticks

    def make(self, folder, name):
        s2.ps(f"New-Item -ItemType File -Force -Path '{folder}\\{name}' | Out-Null")

    def there(self, path):
        return s2.ps(f"Test-Path -LiteralPath '{path}'") == "True"

    def test_a_start_gets_the_users_environment_with_only_the_temporary_folder_replaced(self):
        pid, ticks = self.start(command=TELL)
        deadline = monotonic() + 60
        while not self.there(self.temp + r"\told"):
            self.assertLess(monotonic(), deadline)
            sleep(1)
        sleep(1)
        told = s2.ps(f"Get-Content -LiteralPath '{self.temp}\\told'").splitlines()
        self.assertEqual([self.temp, self.temp], told[:2])
        usual = s2.ps("[Environment]::GetEnvironmentVariable('USERPROFILE'); [Environment]::GetEnvironmentVariable('APPDATA')")
        self.assertEqual(usual.splitlines(), told[2:4])
        self.assertIn(r"system32", told[4].lower())
        # The record says which folder is this process's.
        self.assertEqual(self.temp, s2.ps(f"Get-Content -LiteralPath '{self.root}\\started\\{pid}-{ticks}' -Encoding UTF8"))
        # The user's and the machine's own settings are as they were.
        for scope in ("User", "Machine"):
            self.assertNotIn(self.root, s2.ps(f"[Environment]::GetEnvironmentVariable('TEMP', '{scope}')"))

    def test_every_run_gets_a_folder_of_its_own(self):
        names = {s2.new_temp_folder() for _ in range(3)}
        self.assertEqual(3, len(names))
        self.assertTrue(all(name.startswith(s2.TEMP_ROOT + "\\") for name in names))

    def test_no_start_on_a_folder_that_holds_anything(self):
        self.make(self.temp, "something")
        with self.assertRaisesRegex(s2.Failed, "is not empty"):
            self.start()

    def test_no_start_when_the_names_are_running_out(self):
        for index in range(3):
            self.make(self.temp, f"swt{index}.tmp")
        with self.assertRaisesRegex(s2.Failed, "already holds 3 .*loops for ever"):
            self.start(limit=2)
        self.assertEqual(50000, s2.TEMP_LIMIT)

    def test_no_start_of_an_executable_of_another_version(self):
        with self.assertRaisesRegex(s2.Failed, "is file version 10, not the 34 asked for"):
            s2.start_disposable(POWERSHELL, 34, self.temp, name="no-such-process", folder=self.root)

    def test_only_cams_names_are_counted(self):
        for name in ("swt0.tmp", "SWTAB.TMP", "swt12345.tmp", "swtG.tmp", "swt-notes.tmp", "other.tmp"):
            self.make(self.temp, name)
        self.assertEqual(2, s2.count_icons(self.temp))

    def test_the_folder_goes_with_what_it_holds_and_a_link_in_it_is_not_followed(self):
        outside = self.root + r"\outside"
        self.make(outside, "swt1.tmp")
        self.make(self.temp, "swt2.tmp")
        self.make(self.temp + r"\swx1\VC~~", "a^b.sldprt")
        s2.ps(f"New-Item -ItemType Junction -Path '{self.temp}\\link' -Target '{outside}' | Out-Null")
        self.assertEqual(1, s2.remove_temp(self.temp, self.root))
        self.assertFalse(self.there(self.temp))
        self.assertTrue(self.there(outside + r"\swt1.tmp"))

    def test_only_a_folder_named_as_a_run_names_it_directly_under_the_root_is_removed(self):
        name = self.temp.rsplit("\\", 1)[1]
        self.make(self.temp, "kept")
        for folder in (self.root, self.root + "\\", self.root + r"\..", self.root + r"\.", self.root + r"\one",
                       self.temp + "\\", self.temp + r"\..", self.temp + "x", self.root + "\\x" + name,
                       self.root + r"\a" + "\\" + name, r"C:\Users\someone\AppData\Local\Temp" + "\\" + name):
            with self.subTest(folder), self.assertRaisesRegex(s2.Failed, "is left"):
                s2.remove_temp(folder, self.root)
        self.assertTrue(self.there(self.temp + r"\kept"))

    def test_a_folder_that_is_itself_a_link_is_left_with_what_it_points_at(self):
        outside = self.root + r"\outside"
        self.make(outside, "swt1.tmp")
        s2.ps(f"New-Item -ItemType Junction -Path '{self.temp}' -Target '{outside}' | Out-Null")
        with self.assertRaisesRegex(s2.Failed, "is a link"):
            s2.remove_temp(self.temp, self.root)
        self.assertTrue(self.there(outside + r"\swt1.tmp"))
        self.assertTrue(self.there(self.temp))
        s2.ps(f"[IO.Directory]::Delete('{self.temp}')")

    def test_the_record_of_a_started_one_says_its_folder(self):
        s2.ps(f"Set-Content -LiteralPath '{self.root}\\4242-1' -Value '{self.temp}' -Encoding UTF8")
        self.assertEqual(self.temp, s2.temp_of(4242, 1, self.root))
        self.assertIsNone(s2.temp_of(4242, 2, self.root))

    def test_a_windows_process_started_from_here_sees_the_folder(self):
        from subprocess import run
        script = "$env:TEMP; $env:TMP; [IO.Path]::GetTempPath(); $env:USERPROFILE"
        told = run([*s2.POWERSHELL, script], capture_output=True, text=True, timeout=120,
                   env=s2.temp_environment(self.temp)).stdout.split("\n")
        self.assertEqual([self.temp, self.temp, self.temp + "\\"], [line.strip() for line in told[:3]])
        self.assertEqual(s2.ps("$env:USERPROFILE"), told[3].strip())

    def test_each_year_comes_from_the_folder_it_registered(self):
        self.assertEqual((32, 34), (s2.major_of("2024"), s2.major_of("2026")))
        asked, before = [], s2.ps
        s2.ps = lambda script, timeout=0: asked.append(script) or ("" if "2024" in script else "D:\\CAD\\SOLIDWORKS\\")
        try:
            installed = s2.Installed()
            self.assertEqual(["2024", "2026"], sorted(installed))
            self.assertEqual(r"D:\CAD\SOLIDWORKS\SLDWORKS.exe", installed["2026"])
            self.assertEqual(installed["2026"], installed["2026"])
            with self.assertRaisesRegex(s2.Failed, "SolidWorks 2024 has no SolidWorks Folder"):
                installed["2024"]
        finally:
            s2.ps = before
        self.assertEqual(2, len(asked))
        self.assertIn(r"SOLIDWORKS 2026\Setup", asked[0])


class Asking(unittest.TestCase):
    def test_a_real_com_object_answers_its_properties_and_methods(self):
        told = s2.ps(s2.WINDOWS + "$d = New-Object -ComObject Scripting.Dictionary; $null = Ask $d 'Add' @('a', 1); "
                     "$d -is [__ComObject]; Ask $d 'Count'; @(Ask $d 'Keys')")
        self.assertEqual(["True", "1", "a"], told.splitlines())

    def test_a_member_that_is_not_there_is_an_error_and_not_nothing(self):
        for script in ("Ask (New-Object -ComObject Scripting.Dictionary) 'NoSuch'", "Ask ([pscustomobject]@{ A = 1 }) 'NoSuch'"):
            with self.subTest(script), self.assertRaises(s2.Failed):
                s2.ps(s2.WINDOWS + script)


class Blocked(unittest.TestCase):
    def test_a_powershell_that_may_block_ends_itself(self):
        started = monotonic()
        with self.assertRaises(s2.Failed):
            s2.ps(s2.ends_itself(3) + "Start-Sleep 120", timeout=90)
        self.assertLess(monotonic() - started, 60)


class CleanUp(unittest.TestCase):
    def run_with(self, how, attached=True):
        run = s2.Run.__new__(s2.Run)
        run.args = SimpleNamespace(keep_solidworks=False)
        run.folder, run.data, run.sw, run.awake, run.stopping = ROOT, DATA, (4242, 1), None, False
        run.attached, run.created = attached, {"Part1"}
        run.client = run.bridge = None
        run.evidence = io.StringIO()
        run.events, run.asked = [], []
        run.record = lambda event, **fields: run.events.append(event)
        self.patch("close_solidworks", lambda *given, **named: run.asked.append((given, named)) or how)
        return run

    def patch(self, name, value):
        before = getattr(s2, name)
        setattr(s2, name, value)
        self.addCleanup(setattr, s2, name, before)

    def test_the_runs_temporary_folder_goes_only_once_its_solidworks_has_ended(self):
        for how, removed in (("ended", True), ("gone", True), ("left: still starting", False)):
            run = self.run_with(how)
            run.temp = s2.new_temp_folder()
            asked = []
            self.patch("remove_temp", lambda folder: asked.append(folder) or 3)
            try:
                run.close()
            except s2.Failed:
                pass
            self.assertEqual([run.temp] if removed else [], asked, how)
            self.assertIn("temporary.removed" if removed else "temporary.left", run.events)

    def test_the_bridge_and_the_shim_get_the_temporary_folder_of_the_solidworks(self):
        run = self.run_with("ended")
        self.assertIsNone(run.environment())
        run.temp = s2.new_temp_folder()
        environment = run.environment()
        self.assertEqual((run.temp, run.temp), (environment["TEMP"], environment["TMP"]))
        self.assertEqual(["TEMP", "TMP"], environment["WSLENV"].split(":")[-2:])

    def test_a_solidworks_left_running_fails_the_run_and_names_it(self):
        run = self.run_with("left: still starting")
        with self.assertRaisesRegex(s2.Failed, "PID 4242 is left running .still starting."):
            run.close()
        self.assertIn("solidworks.leftRunning", run.events)
        self.assertTrue(run.evidence.closed)

    def test_the_close_is_told_the_runs_folders_and_documents(self):
        run = self.run_with("ended")
        run.close()
        given, named = run.asked[0]
        self.assertEqual((4242, 1, [ROOT, DATA], {"Part1"}), given)
        self.assertEqual(600, named["wait"])

    def test_one_that_never_attached_is_waited_for_longer(self):
        run = self.run_with("ended", attached=False)
        run.close()
        self.assertEqual(1800, run.asked[0][1]["wait"])

    def test_the_documents_a_call_makes_without_a_file_are_the_runs_own(self):
        run = self.run_with("ended")
        run.created = set()
        seen = iter([{"Part1"}, {"Part1", "Part2"}])
        run.untitled = lambda: next(seen)
        run.client = SimpleNamespace(call=lambda name, **arguments: {"ok": True})
        run.call("sw_run_snippet", code="ctx.Sw.NewDocument(t, 0, 0, 0);")
        self.assertEqual({"Part2"}, run.created)

    def test_a_stop_signal_waits_for_the_clean_up_and_is_then_delivered(self):
        run = self.run_with("ended")
        heard = []
        before = signal.signal(signal.SIGTERM, lambda *received: heard.append(list(run.events)))
        self.addCleanup(signal.signal, signal.SIGTERM, before)
        run.stop_bridge = lambda: os.kill(os.getpid(), signal.SIGTERM)
        run.close()
        self.assertEqual([["solidworks.stopped"]], heard)


if __name__ == "__main__":
    unittest.main()
