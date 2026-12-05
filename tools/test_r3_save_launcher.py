from pathlib import Path
from runpy import run_path
import unittest


class SaveLauncherTests(unittest.TestCase):
    def test_visible_sp5_and_sp0_save_suites_have_no_case_allowlist(self):
        configure = run_path(str(Path(__file__).with_name("stage-e3-save-set.py")))["use_visible_control_start"]
        source = """
function OwnedStart([string]$image,[string]$command){
    if([SwAgent.Win32.Windows.PrivateDesktop]::InputName() -ne $before -or $desktop.Name -eq $before)
[SwAgent.Win32.Processes.SuspendedDesktopProcess]::Create($image,$command,$case,$desktop.StartupName,$handle)
    $start=$job.UseLaunchHandle[SwAgent.Win32.Processes.SuspendedDesktopProcess]($factory)
        $start.Resume()
    $cad=OwnedStart $target ('"'+$target+'"')
normalCompute=$true;revision=$Revision;
    $last=''
        $windows=@($desktop.Windows() | Where-Object Visible
"""
        launcher = configure(source)
        self.assertIn("$visibleControlStart=$Revision -cin @('32.5.0','34.0.0') -and !$ProbeOnly "
                      "-and $Suite -cne 'edit_with_style_spline_component'", launcher)
        self.assertIn("-ShowWindow:$visibleControlStart", launcher)
        self.assertIn("CreateVisible($image,$command,$script:case,$script:desktop.StartupName,$handle)", launcher)
        self.assertIn("InputName() -ne $script:before -or $script:desktop.Name -eq $script:before", launcher)
        self.assertIn("InputName() -cne $script:before", launcher)
        self.assertIn("$start=$script:job.UseLaunchHandle", launcher)
        self.assertLess(launcher.index("The visible launch did not bind"), launcher.index("$start.Resume()"))
        self.assertIn("normalShowRequested=$visibleControlStart", launcher)

    def test_coexistence_requires_parent_attestation_before_the_opted_in_document_query(self):
        configure = run_path(str(Path(__file__).with_name("stage-e3-save-set.py")))["use_pinned_external_cad"]
        launcher = """[switch]$ProbeOnly
)
if(Get-Process SLDWORKS -ErrorAction SilentlyContinue){throw 'A fresh sole CAD slot is required'}
$Seed=$null
try {
    $env:USERPROFILE
    if(Get-Process SLDWORKS -ErrorAction SilentlyContinue){throw 'The sole CAD slot changed before launch'}
    $manifest | ConvertTo-Json -Depth 4 | Set-Content
    $control=OwnedStart $sh $command
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $lastCadWindows=''
        if($tick.Elapsed.TotalSeconds -gt 4){
            if($other){
        $snapshot=$desktop.Windows()
    $proof.exit=$control.process.ExitCode
    $proof.ownedProcessesGone=$proof.cadSlotEmptyAfter -and !$procs
"""
        controller = """def attach():
    if ready:
        if bridge:
            bridge = ["--sw-pid", str(manifest["cadPid"]), "--test-allow", f"{manifest['cadPid']}@{manifest['cadTicks']}"]
            initial = tool("sw_query", code="OpenDocuments()")
            record(archive, "initial-inventory", initial)
            require(status.get("openDocuments") == 0 and initial.get("value") == [],
                    "Unexpected document inventory in fresh CAD")
            record(archive, "desktop-processes", json.loads(desktops.stdout))
"""
        launch, control = configure(launcher, controller)
        compile(control, "<controller fixture>", "exec")
        self.assertIn("elseif(Get-Process SLDWORKS -ErrorAction SilentlyContinue)", launch)
        self.assertIn("if($external){Complete-R3Coexistence}", launch)
        self.assertIn("if($external -or $CaptureStartupModal){Initialize-R3IsolationProbe}", launch)
        self.assertLess(launch.index("$proof.cadSlotEmptyBefore=$first.Count -eq 0"),
                        launch.index("Assert-R3IdentitySet @($external) $first"))
        self.assertLess(launch.index("$privateExpected=[pscustomobject]"),
                        launch.index("Wait-R3PrivateDesktop"))
        self.assertLess(launch.index("Wait-R3PrivateDesktop"),
                        launch.index("$control=OwnedStart"))
        self.assertIn("Assert-R3IdentitySet @($external,$privateExpected) $current", launch)
        self.assertIn("if(($external -or $CaptureStartupModal) -and !$privateValidation -and $startupModalSample.ElapsedMilliseconds", launch)
        self.assertIn("Read-R3StartupModalEvidence $cad $privateExpected $desktop $before", launch)
        self.assertIn("cad-startup-modals.jsonl", launch)
        self.assertIn("[switch]$CaptureStartupModal", launch)
        self.assertIn("cad-startup-modal-$($modal.hwnd).bmp", launch)
        self.assertIn('if not external:\n                initial = tool("sw_query"', control)
        self.assertLess(control.index('authorized["privateJobVerified"]'),
                        control.rindex('initial = tool("sw_query"'))
        self.assertEqual(control.count('"--test-allow"'), 1)
        self.assertIn('f"{manifest[\'cadPid\']}@{manifest[\'cadTicks\']}"', control)


if __name__ == "__main__":
    unittest.main()
