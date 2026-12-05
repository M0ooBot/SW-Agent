"""Stage a pinned U2 save-set controller from the private Windows baseline harness.

Run in WSL after mirroring and building the reviewed integrated commit. This
program reads Git and files, and never launches CAD or a bridge.
"""
from argparse import ArgumentParser
from copy import deepcopy
from hashlib import sha256

from r3_build_seal import verify_build_seal
import json
from pathlib import Path
import re
from runpy import run_path
from subprocess import run


BASELINE = Path("/mnt/c/SwAgentBuild/spec10-u2-baseline")
RUNNER = "e3-gear-spline-save-set.py"
STYLE_RUNNER = "e3-u2-assembly.py"
STYLE_CASE = "edit_with_style_spline_component"
SOURCE_FILES = (
    RUNNER, STYLE_RUNNER, "approve-dev-write.ps1", "e2-dev-write-approval.py", "e2-holdoff-probe.py",
    "e3-live-service-proof.py", "e3-service-grants.py", "invoke-dev-owned-stop.ps1",
    "save-set-process-proof.ps1", "e3-verify-owned-stages.py", "e3-r3-heavy-cleanup.py",
)


def replace_once(text, old, new):
    if text.count(old) != 1:
        raise ValueError(f"Unrecognized baseline launcher or controller: {old}")
    return text.replace(old, new)


def windows_path(path):
    return run(["wslpath", "-w", str(path)], capture_output=True, text=True, check=True).stdout.strip()


def read(path):
    return path.read_text(encoding="utf-8-sig")


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def use_visible_control_start(launcher):
    launcher = replace_once(launcher,
        "function OwnedStart([string]$image,[string]$command){",
        "function OwnedStart([string]$image,[string]$command,[switch]$ShowWindow){")
    launcher = replace_once(launcher,
        "[SwAgent.Win32.Processes.SuspendedDesktopProcess]::Create($image,$command,$case,$desktop.StartupName,$handle)",
        r"""if($ShowWindow){
            [SwAgent.Win32.Processes.SuspendedDesktopProcess]::CreateVisible($image,$command,$case,$desktop.StartupName,$handle)
        } else {
            [SwAgent.Win32.Processes.SuspendedDesktopProcess]::Create($image,$command,$case,$desktop.StartupName,$handle)
        }""")
    launcher = replace_once(launcher,
        "        $start.Resume()",
        r"""        if($ShowWindow){
            $live=[SwAgent.Win32.Processes.ProcessScan]::Read($proc.Id)
            if($live.Pid -ne $proc.Id -or [string]$live.Start.UtcTicks -cne $ticks -or
               ![string]::Equals($live.ExePath,$image,[StringComparison]::OrdinalIgnoreCase) -or $proc.HasExited -or
               [SwAgent.Win32.Windows.PrivateDesktop]::InputName() -cne $before -or $desktop.Name -ceq $before){
                throw 'The visible launch did not bind the expected process generation, image and private desktop before resume.'
            }
        }
        $start.Resume()""")
    launcher = replace_once(launcher,
        """    $cad=OwnedStart $target ('"'+$target+'"')""",
        """    $visibleControlStart=$Revision -ceq '34.0.0' -and $Suite -in @(
        'set_release_input','set_worker_killed','set_preflight_decline','set_preflight_expiry')
    $cad=OwnedStart $target ('"'+$target+'"') -ShowWindow:$visibleControlStart""")
    launcher = replace_once(launcher, "normalCompute=$true;revision=$Revision;",
        "normalCompute=$true;normalShowRequested=$visibleControlStart;revision=$Revision;")
    launcher = replace_once(launcher, "    $last=''", "    $last=''\n    $lastCadWindows=''")
    launcher = replace_once(launcher, "        $windows=@($desktop.Windows() | Where-Object Visible",
        r"""        $snapshot=$desktop.Windows()
        if($visibleControlStart){
            $cadWindows=@($snapshot | Where-Object Pid -eq $cad.pid | ForEach-Object {
                [ordered]@{hwnd=$_.Hwnd.ToInt64();owner=$_.Owner.ToInt64();class=$_.ClassName;visible=$_.Visible;
                    title=[SwAgent.Win32.Windows.WindowSnapshot]::Caption($_.Hwnd)}
            })
            $cadState=ConvertTo-Json -InputObject $cadWindows -Compress
            if($cadState -ne $lastCadWindows){
                $record=[ordered]@{observedUtc=[DateTimeOffset]::UtcNow.ToString('O');pid=$cad.pid;
                    startedTicks=$cad.ticks;desktop=$desktop.StartupName;windows=$cadWindows}
                Add-Content -LiteralPath "$archive\cad-presentation.jsonl" -Value ($record | ConvertTo-Json -Depth 5 -Compress)
                $lastCadWindows=$cadState
            }
        }
        $windows=@($snapshot | Where-Object Visible""")
    return launcher


def stage(candidate, archive, commit, manifest_sha256, save_stage_multiple=16):
    require(type(save_stage_multiple) is int and save_stage_multiple > 0, "Use the positive built save-set multiplier.")
    require(re.fullmatch("[0-9a-f]{40}", commit), "Use the full Git ID of the reviewed integrated commit.")
    build = Path("/mnt/c/SwAgentBuild").resolve(strict=True)
    candidate = candidate.resolve(strict=True)
    require(candidate.parent == build, "A direct private C:\\SwAgentBuild candidate mirror is required.")
    require(archive.parent.resolve(strict=True) == build and not archive.exists(),
            "Use a fresh direct C:\\SwAgentBuild evidence staging directory.")
    repo = Path(__file__).resolve().parent.parent
    hashes = verify_build_seal(candidate, commit, manifest_sha256)
    sources = ["tools/" + leaf for leaf in SOURCE_FILES] + [
        "src/SwAgent.Host/Jobs/AgentAcceptanceFixture.cs",
        "src/SwAgent.Host/Jobs/AgentAcceptanceFixture.U2StyleAssembly.cs",
        "src/SwAgent.Host/Jobs/AgentAcceptanceFixture.R3HeavyTemplates.cs",
        "src/SwAgent.Host/Jobs/AgentWriteAct.R3HeavyCleanupFixture.cs",
        "src/SwAgent.Bridge/Jobs/WriteAdmission.Agent.cs",
    ]
    for relative in sources:
        expected = run(["git", "-C", str(repo), "show", f"{commit}:{relative}"],
                       check=True, capture_output=True).stdout
        actual = (candidate / relative).read_bytes()
        require(actual.replace(b"\r\n", b"\n") == expected.replace(b"\r\n", b"\n"),
                f"The Windows mirror's {relative} differs from the reviewed commit.")
        hashes[relative] = sha256(actual).hexdigest()
    runner = run_path(str(candidate / "tools" / RUNNER))
    modes = (*runner["PROOF_CASES"], *runner["PREFLIGHT_CASES"], STYLE_CASE)

    launcher = use_visible_control_start(read(BASELINE / "launch-u2-proofs.ps1"))
    config = "[Parameter(Mandatory)][string]$CandidateRoot, [ValidateSet(" + ",".join(
        f"'{mode}'" for mode in modes) + ")][string]$Suite='set_spline_parts', [switch]$ProbeOnly"
    launcher = replace_once(launcher,
        "[string]$Driver, [ValidateSet('smoke','baseline','measure','assembly')][string]$Suite='smoke', [switch]$ProbeOnly, [string]$Seed",
        config)
    launcher = replace_once(launcher, r"""$source='C:\SwAgentBuild\spec10-u2\src\SwAgent.Smoke\bin\Debug\net10.0-windows\win-x64'
if(!$ProbeOnly){$Driver=(Resolve-Path -LiteralPath $Driver).Path}""",
        r"""$CandidateRoot=(Resolve-Path -LiteralPath $CandidateRoot).Path
$binding=Get-Content -Raw -LiteralPath (Join-Path $root 'candidate-source.json') | ConvertFrom-Json
if ($CandidateRoot -cne $binding.candidateRoot) { throw 'The staged candidate root did not match.' }
foreach ($entry in $binding.files.PSObject.Properties) {
    if ((Get-FileHash -LiteralPath (Join-Path $CandidateRoot $entry.Name)).Hash -ine $entry.Value) {
        throw "The staged candidate source or the sealed Windows build changed: $($entry.Name)"
    }
}
$source=Join-Path $CandidateRoot 'src\SwAgent.Smoke\bin\Debug\net10.0-windows\win-x64'
$sealedBinaries=@($binding.files.PSObject.Properties.Name | Where-Object { $_ -match '\.(exe|dll)$' })
$actualBinaries=@(Get-ChildItem -LiteralPath $source -Recurse -File | Where-Object { $_.Extension -in '.dll','.exe' } | ForEach-Object { $_.FullName.Substring($CandidateRoot.TrimEnd('\').Length+1).Replace('\','/') })
if (Compare-Object -ReferenceObject $sealedBinaries -DifferenceObject $actualBinaries) { throw 'The sealed Windows build binary inventory changed.' }
$Driver=Join-Path $root 'proofs-control.py'
$Seed=$null""")
    launcher = replace_once(launcher, r"""'gear-generator-m2-dev'="$root\dev" """.rstrip(),
                            r"""'gear-generator-m2-dev'='C:\SwAgentBuild\spec10-u2-baseline\dev'""")
    launcher = replace_once(launcher, r"""$sourceFile="C:\SwAgentBuild\spec10-u2\$relative" """.rstrip(),
                            "$sourceFile=Join-Path $CandidateRoot $relative")
    launcher = replace_once(launcher, r"""$fixtureSources=@('src\SwAgent.Host\Jobs\AgentAcceptanceFixture.U2Assembly.cs',""",
        r"""$fixtureSources=@('src\SwAgent.Host\Jobs\AgentAcceptanceFixture.U2StyleAssembly.cs',
    'src\SwAgent.Host\Jobs\AgentAcceptanceFixture.SaveSetMutation.cs',
    'src\SwAgent.Host\Jobs\AgentSaveSetAcceptance.cs','src\SwAgent.Host\Jobs\AgentWriteAct.SaveSet.cs',
    'src\SwAgent.Host\Jobs\AgentFirstSaveSet.cs','src\SwAgent.Host\Jobs\FirstSavePartProof.cs',""")
    launcher = replace_once(launcher, "[ordered]@{base='901e7ad';fixtures=$sourceHashes}",
                            "[ordered]@{commit=$binding.commit;tools=$binding.files;fixtures=$sourceHashes}")
    launcher = replace_once(launcher,
        "normalCompute=$true;normalShowRequested=$visibleControlStart;revision=$Revision;build=$source}",
        "normalCompute=(!$Suite.StartsWith('calibrate_'));measureOwnedStages=$Suite.StartsWith('calibrate_');" +
        "normalShowRequested=$visibleControlStart;revision=$Revision;build=$source;candidateRoot=$CandidateRoot}")
    launcher = replace_once(launcher, '$root=$PSScriptRoot', """$root=$PSScriptRoot
$plan=Get-Content -Raw -LiteralPath (Join-Path $root "proofs-plan-$Suite.json") | ConvertFrom-Json
$controllerLimit=[int]( @($plan)[0].timeoutSeconds ) + 180""")
    launcher = replace_once(launcher, "$clock.Elapsed.TotalMinutes -lt 45", "$clock.Elapsed.TotalSeconds -lt $controllerLimit")
    launcher = replace_once(launcher, "    if(!$control.process.HasExited){throw 'Disposable reproduction controller exceeded 45 minutes'}",
        r"""    if(!$control.process.HasExited){
        $stageFile=Join-Path (Join-Path $archive 'save-proofs') 'active-stage.json'
        if($Suite -eq 'edit_with_style_spline_component'){$stageFile="C:\SwAgentSpikes\$instance-output\style-progress.json"}
        $lastStage=Get-Content -Raw -LiteralPath $stageFile -ErrorAction SilentlyContinue
        [ordered]@{status='timed-out';scope='controller';suite=$Suite;timeoutSeconds=$controllerLimit;
            recordedUtc=[DateTimeOffset]::UtcNow.ToString('O');lastStage=$lastStage} |
            ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $archive 'controller-timeout.json')
        throw "Disposable reproduction controller exceeded $controllerLimit seconds"
    }""")
    launcher = replace_once(launcher, """} finally {
    $job.Dispose()
""", r"""} finally {
    if($Suite -eq 'edit_with_style_spline_component' -and $cad -and !$cad.process.HasExited){
        $verifiedClean=$false
        $styleReport=Join-Path $archive 'assembly-proofs.json'
        $styleProgress="C:\SwAgentSpikes\$instance-output\style-progress.json"
        try {
            if($control -and $control.process.HasExited -and (Test-Path -LiteralPath $styleReport -PathType Leaf)){
                $styleTerminal=Get-Content -Raw -LiteralPath $styleReport | ConvertFrom-Json
                $verifiedClean=$styleTerminal.phase -ceq $Suite -and $styleTerminal.instance -ceq $instance -and
                    $styleTerminal.pid -eq $cad.pid -and [string]$styleTerminal.ticks -ceq $cad.ticks -and
                    $styleTerminal.revision -ceq $Revision -and
                    $styleTerminal.cleanFixtureRetained -is [bool] -and $styleTerminal.cleanFixtureRetained
            }
        } catch { $proof.styleTerminalError=$_.Exception.Message }
        $proof.styleCleanFixtureVerified=$verifiedClean
        if(!$verifiedClean){
            $proof.stylePreservedForOperator=$true
            $proof.cadPid=$cad.pid
            $proof.cadTicks=$cad.ticks
            $proof.styleProgress=$styleProgress
            $proof.activeController=$control -and !$control.process.HasExited
            try {
                $proof | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$archive\retained-style-isolation.json"
            } catch { Write-Warning "Could not persist the private style retention receipt: $($_.Exception.Message)" }
            Write-Warning "The exact private SolidWorks PID $($cad.pid) remains live. Keep this launcher open to preserve it. Inspect the dedicated desktop only after the automation processes have retired. Progress: $styleProgress. Evidence: $archive."
            while(!$cad.process.WaitForExit(1000)){}
        }
    }
    $job.Dispose()
""")
    controller = read(BASELINE / "proofs-control.py")
    controller = replace_once(controller, r"""TOOLS = Path(r"C:\SwAgentBuild\spec10-u2\tools")
HELPER = run_path(str(TOOLS / "e2-holdoff-probe.py"))""", "")
    controller = replace_once(controller, "    manifest = load(manifest_path)", """    manifest = load(manifest_path)
    tools = Path(manifest["candidateRoot"]) / "tools"
    helper = run_path(str(tools / "e2-holdoff-probe.py"))""")
    controller = controller.replace("HELPER[", "helper[").replace("driver = TOOLS /", "driver = tools /")
    controller = replace_once(controller, '    guard.pop("SWAGENT_MEASURE_GEAR_CLEANUP", None)', """
    guard.pop("SWAGENT_MEASURE_GEAR_CLEANUP", None)
    measurement = manifest["suite"].startswith("calibrate_")
    require(manifest["measureOwnedStages"] is measurement and manifest["normalCompute"] is not measurement,
            "The launcher did not bind the owned stage measurement setting.")
    if measurement:
        guard["SWAGENT_MEASURE_GEAR_CLEANUP"] = "1"
    guard.pop("SW_AGENT_TEST_SAVE_SET_CONTROL", None)
    guard.pop("SW_AGENT_TEST_R3_HEAVY", None)
    if manifest["suite"] in {"calibrate_cleanup_many_heavy", "cleanup_many_heavy"}:
        guard["SW_AGENT_TEST_R3_HEAVY"] = f"{manifest['cadPid']}@{manifest['cadTicks']}"
    stop_mode = {"set_release_input": "pause-release", "set_worker_killed": "pause-force"}.get(manifest["suite"])
    if stop_mode:
        guard["SW_AGENT_TEST_SAVE_SET_CONTROL"] = stop_mode""".lstrip("\n"))
    controller = replace_once(controller, "from subprocess import PIPE, Popen, run",
                              "from subprocess import PIPE, Popen, TimeoutExpired, run")
    controller = replace_once(controller,
        r"""    (directory / (key + ".json")).write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")""",
        """    with (directory / (key + ".json")).open("w", encoding="utf-8") as stream:
        json.dump(value, stream, indent=2)
        stream.flush()
        os.fsync(stream.fileno())""")
    controller = replace_once(controller, """                child = run([sys.executable, "-B", "-u", str(driver), *arguments], env=guard, cwd=case,
                            timeout=stage.get("timeoutSeconds", 780), check=False)""",
        """                timeout = stage["timeoutSeconds"]
                with Popen([sys.executable, "-B", "-u", str(driver), *arguments], env=guard, cwd=case) as child:
                    try:
                        child.wait(timeout=timeout)
                    except TimeoutExpired:
                        live_stage = (case.with_name(instance + "-output") / "style-progress.json"
                                      if manifest["suite"] == "edit_with_style_spline_component"
                                      else archive / "save-proofs" / "active-stage.json")
                        try:
                            last_stage = load(live_stage) if live_stage.is_file() else None
                        except (OSError, ValueError) as error:
                            last_stage = {"unreadable": str(error)}
                        try:
                            record(archive, "controller-timeout", dict(
                                status="timed-out", scope="runner", suite=manifest["suite"], driver=stage["file"],
                                timeoutSeconds=timeout, pid=child.pid,
                                recordedUtc=datetime.now(timezone.utc).isoformat(), lastStage=last_stage))
                        finally:
                            if child.poll() is None:
                                child.kill()
                            child.wait(timeout=20)
                        raise""")

    archive.mkdir()
    (archive / "candidate-source.json").write_text(json.dumps(
        dict(commit=commit, candidateRoot=windows_path(candidate), files=hashes), indent=2) + "\n", encoding="utf-8")
    (archive / "launch-save-set.ps1").write_text(launcher, encoding="utf-8")
    (archive / "proofs-control.py").write_text(controller, encoding="utf-8")
    for name in ("verify-proofs-desktop.ps1", "input-sha256.json"):
        (archive / name).write_bytes((BASELINE / name).read_bytes())
    plan = json.loads(read(BASELINE / "proofs-plan-baseline.json"))
    for mode in modes:
        if mode == STYLE_CASE:
            continue
        case_plan = deepcopy(plan)
        case_plan[0]["arguments"][-2] = mode
        case_plan[0]["timeoutSeconds"] = runner["staged_timeout_seconds"](mode)
        if mode in (*runner["R3_SAVE_CASES"], "set_bevel_pair"):
            case_plan[0]["arguments"].extend(("--save-stage-multiple", str(save_stage_multiple)))
        (archive / f"proofs-plan-{mode}.json").write_text(json.dumps(case_plan, indent=2) + "\n", encoding="utf-8")
    style_plan = json.loads(read(BASELINE / "proofs-plan-prepared.json"))
    require(len(style_plan) == 1 and style_plan[0]["file"] == STYLE_RUNNER and
            style_plan[0]["arguments"][-2:] == ["--phase", "both"],
            "Unrecognized prepared assembly plan.")
    style_plan[0]["arguments"][-1] = STYLE_CASE
    style_plan[0]["timeoutSeconds"] = 540
    (archive / f"proofs-plan-{STYLE_CASE}.json").write_text(json.dumps(style_plan, indent=2) + "\n", encoding="utf-8")
    print(windows_path(archive / "launch-save-set.ps1"))


if __name__ == "__main__":
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("--candidate", type=Path, required=True, help="Built Windows mirror under /mnt/c/SwAgentBuild")
    parser.add_argument("--archive", type=Path, required=True, help="New direct child of /mnt/c/SwAgentBuild")
    parser.add_argument("--commit", required=True, help="The exact integrated Git commit as a full 40-hex ID")
    parser.add_argument("--manifest-sha256", required=True, help="Independently supplied SHA-256 of build-manifest.json")
    parser.add_argument("--save-stage-multiple", type=int, default=16)
    args = parser.parse_args()
    stage(args.candidate, args.archive, args.commit, args.manifest_sha256, args.save_stage_multiple)
