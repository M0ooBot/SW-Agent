from pathlib import Path
from runpy import run_path
import unittest


class SaveLauncherTests(unittest.TestCase):
    def test_visible_sp0_save_suites_have_no_case_allowlist(self):
        configure = run_path(str(Path(__file__).with_name("stage-e3-save-set.py")))["use_visible_control_start"]
        source = """
function OwnedStart([string]$image,[string]$command){
[SwAgent.Win32.Processes.SuspendedDesktopProcess]::Create($image,$command,$case,$desktop.StartupName,$handle)
        $start.Resume()
    $cad=OwnedStart $target ('"'+$target+'"')
normalCompute=$true;revision=$Revision;
    $last=''
        $windows=@($desktop.Windows() | Where-Object Visible
"""
        launcher = configure(source)
        self.assertIn("$visibleControlStart=$Revision -ceq '34.0.0' -and !$ProbeOnly "
                      "-and $Suite -cne 'edit_with_style_spline_component'", launcher)
        self.assertIn("-ShowWindow:$visibleControlStart", launcher)
        self.assertIn("CreateVisible($image,$command,$case,$desktop.StartupName,$handle)", launcher)
        self.assertIn("InputName() -cne $before", launcher)
        self.assertLess(launcher.index("The visible launch did not bind"), launcher.index("$start.Resume()"))
        self.assertIn("normalShowRequested=$visibleControlStart", launcher)


if __name__ == "__main__":
    unittest.main()
