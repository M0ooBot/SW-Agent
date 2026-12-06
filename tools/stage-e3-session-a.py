"""Stage a private replay of the unmodified Gear Generator Session A driver.

Run from WSL. This staging command never launches a bridge, CAD, or a desktop.
"""
from argparse import ArgumentParser
from hashlib import sha256
import json
import re
from pathlib import Path, PureWindowsPath
from subprocess import run

from importlib.util import module_from_spec, spec_from_file_location

TOOLS = Path(__file__).resolve().parent
spec = spec_from_file_location("save_set_stage", TOOLS / "stage-e3-save-set.py")
shared = module_from_spec(spec)
spec.loader.exec_module(shared)
BASELINE = shared.BASELINE
BUILD = BASELINE.parent.resolve()
DRIVER_COMMIT = "8a2558daf2c869eec87fa159926f3ada30a1d8c8"
RECEIPT_CLIENT_FILES = frozenset({
    "src/gear_generator/jobs/locators.py",
    "src/gear_generator/jobs/assembly_service.py",
})
DRIVER_PATH = "probe/csharp/m2_session_a.py"
DRIVER_SHA = "bf38fb7d70ec8d11ddf92d24dd984d627ae7187507f924ecec8f3da462ea3ecd"
replace = shared.replace_once
require = shared.require
read = shared.read
CAD_VERSIONS = "$versions=@{'32.5.0'=@('SOLIDWORKS (2)','32.5.0.0048');'34.0.0'=@('SOLIDWORKS (3)','34.0.0.5070')}"


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


def app_manifest(app, manifest, expected, commit):
    require(re.fullmatch(r"[a-fA-F0-9]{64}", expected) and digest(manifest) == expected.lower(),
            "Build manifest SHA-256 does not match the independently supplied pin.")
    build = json.loads(read(manifest))
    require(build["commit"] == commit, "The independently built app targets a different commit.")
    files = {}
    for path in sorted(app.rglob("*")):
        require(not path.is_symlink(), f"Redirected application input: {path}")
        if path.is_file():
            files[path.relative_to(app).as_posix()] = digest(path)
    require(files == build["files"], "App file inventory differs from the independent build manifest.")
    return files


def stage_desktop_verifier(source):
    verifier = replace(read(source), "$case=Split-Path -Parent $Manifest",
        CAD_VERSIONS + "\n" + r"""if (!$versions.ContainsKey([string]$m.revision)){throw 'Unexpected evidence CAD revision'}
$cadVersion=$versions[$m.revision]
$expectedCad=Join-Path ('C:\Program Files\SOLIDWORKS Corp\'+$cadVersion[0]) 'SLDWORKS.exe'
if($m.cadImage -cne $expectedCad){throw 'Unexpected evidence CAD image for pinned revision'}
$case=Split-Path -Parent $Manifest""")
    old_images = r"""$checkNames = @{"SwAgent.Host.exe"="$($m.Run)\bin\worker\SwAgent.Host.exe";"SwAgent.Bridge.exe"="$($m.Run)\bin\SwAgent.Bridge.exe";"SLDWORKS.exe"='C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\SLDWORKS.exe'}"""
    verifier = replace(verifier, old_images,
        r"""$bridgeImage="$($m.Run)\bin\SwAgent.Bridge.exe"
$workerImage="$($m.Run)\bin\worker\SwAgent.Host.exe" """.rstrip())
    return replace(verifier,
        "    if($process.Path -cne $checkNames[(Split-Path -Leaf $process.Path)]){throw 'Unexpected evidence process image'}",
        """    $expectedImage=if($processId -eq $m.CadPid){$expectedCad}elseif($processId -eq $m.BridgePid){$bridgeImage}else{$workerImage}
    if($process.Path -cne $expectedImage){throw 'Unexpected evidence process image'}
    if($processId -eq $m.CadPid -and $process.MainModule.FileVersionInfo.FileVersion -cne $cadVersion[1]){
        throw 'Unexpected evidence CAD version'
    }""")


def gear_worker_files(bundle, manifest, expected_sha256, expected_commit, baseline_pins):
    require(all(value is not None for value in (bundle, manifest, expected_sha256, expected_commit)),
            "Supply the Gear worker bundle, manifest, digest, and revision pins together.")
    require(not bundle.is_symlink() and bundle.resolve(strict=True).is_relative_to(BUILD),
            "Use a private Windows Gear worker bundle.")
    require(re.fullmatch(r"[a-fA-F0-9]{64}", expected_sha256) and digest(manifest) == expected_sha256.lower(),
            "Gear worker manifest SHA-256 differs from the independent pin.")
    sealed = json.loads(read(manifest))
    require(re.fullmatch(r"[a-f0-9]{40}", expected_commit) and sealed["commit"] == expected_commit,
            "Gear worker manifest targets a different commit.")
    expected_files = {
        PureWindowsPath(path).relative_to(shared.windows_path(BASELINE / "dev")).as_posix()
        for path in baseline_pins
    }
    files = {}
    for path in sorted(bundle.rglob("*")):
        require(not path.is_symlink(), f"Redirected worker bundle input: {path}")
        if path.is_file():
            files[path.relative_to(bundle).as_posix()] = digest(path)
    require(files.keys() == expected_files and files == sealed["files"],
            "Gear worker inventory differs from the pinned manifest or development package layout.")
    return {shared.windows_path(bundle / name): value for name, value in files.items()}


def gear_client_sources(repo, commit, original_driver):
    require(repo is not None and isinstance(commit, str) and re.fullmatch(r"[a-f0-9]{40}", commit),
            "Provide a local Gear repository and the exact reviewed receipt-client commit.")
    git = ["git", "--no-replace-objects", "-C", str(repo.resolve(strict=True))]
    ancestry = run([*git, "merge-base", "--is-ancestor", DRIVER_COMMIT, commit], capture_output=True)
    require(ancestry.returncode == 0, "The receipt client must descend from the original Gear driver revision.")

    def inventory(revision):
        tree = run([*git, "ls-tree", "-r", "-z", revision, "--", "src/gear_generator", "probe/csharp"],
                   capture_output=True, check=True).stdout
        files = {}
        for entry in tree.split(b"\0")[:-1]:
            metadata, name = entry.decode("utf-8").split("\t", 1)
            mode, kind, object_id = metadata.split()
            if name.startswith("src/gear_generator/") or name.endswith(".py"):
                require(kind == "blob" and mode in ("100644", "100755"),
                        f"Unexpected Gear runtime source type: {name}")
                files[name] = object_id
        return files

    baseline = inventory(DRIVER_COMMIT)
    client = inventory(commit)
    require(client.keys() == baseline.keys() and DRIVER_PATH in baseline,
            "The receipt client changed the inventory of original Gear runtime sources.")
    changed = {name for name in client if client[name] != baseline[name]}
    require(changed and changed <= RECEIPT_CLIENT_FILES,
            f"The receipt client changed sources outside the reviewed verifier scope: {sorted(changed)}.")
    blobs = {name: run([*git, "cat-file", "blob", object_id], capture_output=True, check=True).stdout
             for name, object_id in sorted(client.items())}
    # Keep the exact historical Windows driver bytes, including its checkout line endings.
    driver_bytes = original_driver.read_bytes()
    require(driver_bytes.replace(b"\r\n", b"\n") == blobs[DRIVER_PATH].replace(b"\r\n", b"\n"),
            "The historical Windows driver does not match the original Git source.")
    blobs[DRIVER_PATH] = driver_bytes
    return blobs

def stage(candidate, archive, commit, gear, python, build_manifest, build_manifest_sha256,
          gear_bundle=None, gear_bundle_manifest=None, gear_bundle_manifest_sha256=None, gear_bundle_commit=None,
          gear_client_repo=None, gear_client_commit=None):
    candidate = candidate.resolve(strict=True)
    gear = gear.resolve(strict=True)
    python = python.resolve(strict=True)
    require(candidate.parent == BUILD and archive.parent.resolve(strict=True) == BUILD and not archive.exists(),
            "Use a private Windows candidate mirror and a fresh sibling archive.")
    require(gear.is_relative_to(BUILD) and python.name.casefold() == "python.exe",
            "Use a private Windows Gear source mirror and Windows Python.")
    require(re.fullmatch(r"[a-f0-9]{40}", commit), "Use the full reviewed candidate Git commit.")
    actual = run(["git", "-C", str(TOOLS.parent), "rev-parse", commit], check=True,
                 capture_output=True, text=True).stdout.strip()
    require(actual == commit and len(commit) == 40, "Use the full reviewed candidate Git commit.")
    driver = gear / DRIVER_PATH
    require(digest(driver) == DRIVER_SHA, "The driver differs from Gear Generator 8a2558d.")
    app = candidate / "src/SwAgent.Smoke/bin/Debug/net10.0-windows/win-x64"
    paths = [python, *sorted((gear / "src/gear_generator").rglob("*.py")),
             *sorted((gear / "probe/csharp").glob("*.py"))]
    client_sources = None
    if gear_client_repo is not None or gear_client_commit is not None:
        client_sources = gear_client_sources(gear_client_repo, gear_client_commit, driver)
        driver = archive / "gear-client" / DRIVER_PATH
        paths = [python]
    paths += [app / leaf for leaf in app_manifest(app, build_manifest, build_manifest_sha256, commit)]
    require(all((app / leaf).is_file() for leaf in ("SwAgent.Bridge.exe", "SwAgent.Shim.exe",
            "worker/SwAgent.Host.exe")), "Build the reviewed Windows Debug cohort first.")
    for name in ("e2-holdoff-probe.py", "approve-dev-write.ps1"):
        path = candidate / "tools" / name
        expected = run(["git", "-C", str(TOOLS.parent), "show", f"{commit}:tools/{name}"],
                       check=True, capture_output=True).stdout
        require(path.read_bytes().replace(b"\r\n", b"\n") == expected.replace(b"\r\n", b"\n"),
                f"Candidate helper differs from the reviewed source: {name}")
        paths.append(path)
    inputs = {row["Path"]: row["Hash"] for row in json.loads(read(BASELINE / "input-sha256.json"))
              if "\\dev\\" in row["Path"].casefold()}
    require(len(inputs) >= 7, "The native baseline bundle manifest and six DLL pins are required.")
    bundle_pin = (gear_bundle, gear_bundle_manifest, gear_bundle_manifest_sha256, gear_bundle_commit)
    if any(value is not None for value in bundle_pin):
        inputs = gear_worker_files(*bundle_pin, inputs)
        gear_bundle_file_count = len(inputs)
    for path in paths:
        inputs[shared.windows_path(path)] = digest(path)
    launcher = replace(read(BASELINE / "launch-session-a.ps1"), "cadImage=$target;normalCompute=$true}",
                       "cadImage=$target;normalCompute=$true;revision=$Revision;}")
    launcher = shared.use_visible_control_start(launcher, visible_condition=shared.VISIBLE_NATIVE_REVISIONS)
    launcher = replace(launcher, "param([Parameter(Mandatory)][switch]$MergeConfirmed)",
        "param([Parameter(Mandatory)][switch]$GatesConfirmed,\n"
        "      [Parameter(Mandatory)][ValidateSet('32.5.0','34.0.0')][string]$Revision,\n"
        "      [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedBuildManifestSha256)")
    launcher = replace(launcher, "if(!$MergeConfirmed){throw 'Wait for the coordinator to confirm #27 merged'}",
        "if(!$GatesConfirmed){throw 'Confirm the U2.10 gates for both revisions before replay.'}")
    launcher = replace(launcher, r"""$gear='C:\SwAgentBuild\spec10-u1-evidence\m1-sp0-prep\source'
$source='C:\SwAgentBuild\spec10-u3a\src\SwAgent.Smoke\bin\Debug\net10.0-windows\win-x64'
$target='C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\SLDWORKS.exe'
if((Get-Item -LiteralPath $target).VersionInfo.FileVersion -ne '32.5.0.0048'){throw 'Unexpected SP5 image'}""",
        r"""$binding=Get-Content -Raw -LiteralPath (Join-Path $root 'replay-inputs.json') | ConvertFrom-Json
$source=$binding.app
$buildManifest=Join-Path $root 'build-manifest.json'
if($binding.buildManifestSha256 -ine $ExpectedBuildManifestSha256 -or
   (Get-FileHash -LiteralPath $buildManifest).Hash -ine $ExpectedBuildManifestSha256){throw 'Independent build manifest changed.'}
$build=Get-Content -Raw -LiteralPath $buildManifest | ConvertFrom-Json
if($build.commit -cne $binding.commit){throw 'Independent build manifest commit changed.'}
function VerifyApp([string]$directory){
    $files=@(Get-ChildItem -LiteralPath $directory -File -Recurse -Force)
    $expected=@($build.files.PSObject.Properties)
    if($files.Count -ne $expected.Count){throw 'Application inventory changed.'}
    foreach($entry in $expected){
        $file=Get-Item -LiteralPath (Join-Path $directory $entry.Name)
        if(($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
           (Get-FileHash -LiteralPath $file.FullName).Hash -ine $entry.Value){throw "Application drift: $($entry.Name)"}
    }
}
VerifyApp $source
""" + CAD_VERSIONS + r"""
$target=Join-Path ('C:\Program Files\SOLIDWORKS Corp\'+$versions[$Revision][0]) 'SLDWORKS.exe'
if((Get-Item -LiteralPath $target).VersionInfo.FileVersion -cne $versions[$Revision][1]){throw 'Unexpected SolidWorks image'}""")
    copy_app = r'Copy-Item -Path "$source\*" -Destination "$case\bin" -Recurse'
    launcher = replace(launcher, copy_app, copy_app + "\n" + r'VerifyApp "$case\bin"')
    launcher = replace(launcher, r'''"$root\dev"''', "$binding.bundle")
    archive_inputs = r'''"$root\replay-inputs.json","$root\build-manifest.json"'''
    if gear_bundle:
        launcher = replace(launcher, '$input=Get-Content', r'''$gearManifest=Join-Path $root 'gear-bundle-manifest.json'
if((Get-FileHash -LiteralPath $gearManifest).Hash -ine 'PINNED_GEAR_MANIFEST'){throw 'Independent Gear worker manifest changed.'}
$gearEntries=@(Get-ChildItem -LiteralPath $binding.bundle -Recurse -Force)
if((Get-Item -LiteralPath $binding.bundle).Attributes -band [IO.FileAttributes]::ReparsePoint -or
   ($gearEntries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) -or
   @($gearEntries | Where-Object { !$_.PSIsContainer }).Count -ne PINNED_GEAR_COUNT){
    throw 'Gear worker bundle file inventory changed.'
}
$sealedGear=Get-Content -Raw -LiteralPath $gearManifest | ConvertFrom-Json
if($binding.gearRevision -cne $sealedGear.commit){throw 'Gear worker revision binding changed.'}
foreach($entry in $sealedGear.files.PSObject.Properties){
    $file=Join-Path $binding.bundle $entry.Name
    if((Get-FileHash -LiteralPath $file).Hash -ine $entry.Value){throw "Gear worker file changed: $($entry.Name)"}
}
$input=Get-Content'''.replace("PINNED_GEAR_MANIFEST", gear_bundle_manifest_sha256.lower())
                    .replace("PINNED_GEAR_COUNT", str(gear_bundle_file_count)))
        archive_inputs += r''',"$root\gear-bundle-manifest.json"'''
    if client_sources:
        archive_inputs += r''',"$root\gear-client-manifest.json"'''
    launcher = replace(launcher, r'''"$root\stage.log"''', archive_inputs)
    launcher = replace(launcher, r'    $env:HOME="$case\p"' + "\n", "")
    launcher = replace(launcher, r"""$python='C:\Users\M0obo\anaconda3\python.exe'""", "$python=$binding.python")
    launcher = launcher.replace("-lt 15)", "-lt 45)").replace("exceeded 15 minutes", "exceeded 45 minutes")
    launcher = replace(launcher, "Session A baseline did not match exact expected refusal.",
                       "Session A did not complete both reviewed saves.")
    launcher = replace(launcher, '''    $proof | ConvertTo-Json''',
        r'''    if(Test-Path -LiteralPath "$case\assembly-review"){
        Copy-Item -LiteralPath "$case\assembly-review" -Destination $archive -Recurse
    }
    if(Test-Path -LiteralPath "$case\stage-receipts"){
        Copy-Item -LiteralPath "$case\stage-receipts" -Destination $archive -Recurse
    }
    $proof | ConvertTo-Json''')
    launcher = replace(launcher, "'desktop-processes.json','review-ended.json'",
                       "'durable-worker-save-progress.json','desktop-processes.json','review-ended.json'")
    desktop_verifier = stage_desktop_verifier(BASELINE / "verify-desktop.ps1")
    controller = read(BASELINE / "session-a-control.py")
    first = controller.index("MIRROR = ")
    last = controller.index("SECRET_KEYS = ", first)
    controller = controller[:first] + controller[last:]
    controller = replace(controller, '    m = load(manifest)', '''    m = load(manifest)
    binding = load(ROOT / "replay-inputs.json")
    tools = Path(binding["tools"])
    driver = Path(binding["driver"])
    approve = tools / "approve-dev-write.ps1"
    helper = run_path(str(tools / "e2-holdoff-probe.py"))
    assembly_review = case / "assembly-review"
    assembly_review.mkdir()
    reviews = []''')
    controller = replace(controller, '''    report = {"reproduced": False, "revision": "32.5.0", "source": "a26c39e", "gearRevision": "8a2558daf2c869eec87fa159926f3ada30a1d8c8"}''',
        '''    report = {"passed": False, "revision": m["revision"], "source": binding["commit"],
              "gearRevision": binding["gearRevision"], "reviews": reviews,
              "replayVerifierRevision": binding["replayVerifierRevision"],
              "replayVerifierSha256": binding["replayVerifierSha256"]}
    if "gearBundleManifestSha256" in binding:
        report.update(gearDriverRevision=binding["gearDriverRevision"], gearDriverSha256=binding["driverSha256"],
                      gearBundleManifestSha256=binding["gearBundleManifestSha256"])
    if "gearClientRevision" in binding:
        report.update(gearClientRevision=binding["gearClientRevision"],
                      gearDriverRevision=binding["gearDriverRevision"], gearDriverSha256=binding["driverSha256"],
                      gearClientManifestSha256=binding["gearClientManifestSha256"])''')
    controller = replace(controller, "from concurrent.futures import ThreadPoolExecutor\n", "")
    controller = replace(controller, "    targets = [folder / name for name in names]\n", "")
    controller = controller.replace('== "32.5.0"', '== m["revision"]').replace("U2 Session A baseline approval", "U2 Session A approval")
    controller = controller.replace("str(DRIVER)", "str(driver)").replace("str(APPROVE)", "str(approve)")
    controller = controller.replace('minutes=15', 'minutes=45').replace('"--wait", "180"', '"--wait", "900"')
    controller = replace(controller, '''                        and capabilities["qualification"]["state"] == "verified", f"Unexpected {name} capabilities.")
            require(status["writeCapabilities"]["isolatedAssemblyCreation"]["qualification"]["state"] == "verified",
                    "Expected revision-qualified isolated assembly creation.")''',
        '''                        , f"Unexpected {name} capabilities.")
            from hashlib import sha256
            require(sha256(driver.read_bytes()).hexdigest() == binding["driverSha256"], "Pinned driver changed.")''')
    start = controller.index('                                if "changeId" in report:')
    end = controller.index('                                path = data / "changes"', start)
    controller = controller[:start] + '''                                require(len(reviews) < 2, "Unexpected third approval.")
                                change = match[1]
                                require(change not in reviews, "Duplicate approval.")
                                report_path = case if not reviews else assembly_review
                                review_names = names if not reviews else ["Session-A.sldasm"]
                                review_targets = [folder / name for name in review_names]
''' + controller[end:]
    controller = controller.replace('{"fileNames": names, "overwrite": False}', '{"fileNames": review_names, "overwrite": False}')
    controller = controller.replace('len(planned) == 3 and len(set(request["targets"])) == 3',
                                    'len(planned) == len(review_names) == len(set(request["targets"]))')
    controller = controller.replace("zip(planned, targets)", "zip(planned, review_targets)")
    controller = controller.replace("any(target.exists() for target in targets)", "any(target.exists() for target in review_targets)")
    controller = controller.replace('case / "pre-approval.json", ledger', 'report_path / "pre-approval.json", ledger')
    controller = controller.replace("str(targets[0])", "str(review_targets[0])")
    controller = controller.replace('write(case / "approval.json", approval)',
                                    'write(report_path / "approval.json", approval)\n                                reviews.append(change)')
    start = controller.index('            require("changeId" in report')
    end = controller.index("        except Exception as error:", start)
    controller = controller[:start] + '''            from replay_evidence import verify
            verify(case, data, folder, reviews, report, m, observed_ticks, tool, write)
            final_flags = read_flags()
            write(case / "final-flags.json", final_flags)
            require(flags["value"] == final_flags.get("value"), "Worker settings changed during the replay.")
            require(pin_status()["writeCapabilities"]["workerGeneration"] ==
                    status["writeCapabilities"]["workerGeneration"], "Worker generation changed during the replay.")
            report["passed"] = True
''' + controller[end:]
    controller = replace(controller, '            report["controllerError"] = safe(str(error))',
        '''            report["controllerError"] = safe(str(error))
            from replay_evidence import archive_failure
            try:
                archive_failure(case, data, tool, write)
            except Exception as capture_error:
                report["receiptCaptureError"] = safe(str(capture_error))
'''.rstrip())
    if client_sources:
        launcher = replace(launcher, "$python' -B -u ", "$python' -E -s -B -u ")
        controller = replace(controller, '[sys.executable, "-B", "-u", str(driver)',
                             '[sys.executable, "-E", "-s", "-B", "-u", str(driver)')
    archive.mkdir()
    binding = dict(commit=commit, app=shared.windows_path(app), tools=shared.windows_path(candidate / "tools"),
                   driver=shared.windows_path(driver), driverSha256=DRIVER_SHA, python=shared.windows_path(python),
                   bundle=shared.windows_path(gear_bundle or BASELINE / "dev"),
                   gearRevision=gear_bundle_commit or DRIVER_COMMIT,
                   buildManifestSha256=build_manifest_sha256.lower())
    if gear_bundle:
        binding["gearDriverRevision"] = DRIVER_COMMIT
        binding["gearBundleManifestSha256"] = gear_bundle_manifest_sha256.lower()
        staged_gear_manifest = archive / "gear-bundle-manifest.json"
        staged_gear_manifest.write_bytes(gear_bundle_manifest.read_bytes())
        inputs[shared.windows_path(staged_gear_manifest)] = gear_bundle_manifest_sha256.lower()
    if client_sources:
        client_root = archive / "gear-client"
        client_files = {}
        for leaf, contents in client_sources.items():
            path = client_root / leaf
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(contents)
            client_files[leaf] = digest(path)
            inputs[shared.windows_path(path)] = client_files[leaf]
        client_manifest = archive / "gear-client-manifest.json"
        client_manifest.write_text(json.dumps(dict(commit=gear_client_commit, base=DRIVER_COMMIT,
                                                   files=client_files), indent=2), encoding="utf-8")
        client_sha = digest(client_manifest)
        binding.update(gearClientRevision=gear_client_commit, gearClientManifestSha256=client_sha,
                       gearDriverRevision=DRIVER_COMMIT)
        inputs[shared.windows_path(client_manifest)] = client_sha
        launcher = replace(launcher, '$input=Get-Content', r'''$clientRoot=Join-Path $root 'gear-client'
$clientManifest=Join-Path $root 'gear-client-manifest.json'
if((Get-FileHash -LiteralPath $clientManifest).Hash -ine 'PINNED_CLIENT_MANIFEST' -or
   $binding.gearClientManifestSha256 -ine 'PINNED_CLIENT_MANIFEST' -or
   $binding.driver -cne (Join-Path $clientRoot 'probe\csharp\m2_session_a.py')){
    throw 'Pinned Gear receipt client or driver binding changed.'
}
$sealedClient=Get-Content -Raw -LiteralPath $clientManifest | ConvertFrom-Json
$clientEntries=@(Get-ChildItem -LiteralPath $clientRoot -Force -Recurse)
if($binding.gearClientRevision -cne $sealedClient.commit -or
   ((Get-Item -LiteralPath $clientRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
   ($clientEntries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) -or
   @($clientEntries | Where-Object { !$_.PSIsContainer }).Count -ne @($sealedClient.files.PSObject.Properties).Count){
    throw 'Pinned Gear receipt client inventory changed.'
}
foreach($entry in $sealedClient.files.PSObject.Properties){
    if((Get-FileHash -LiteralPath (Join-Path $clientRoot $entry.Name)).Hash -ine $entry.Value){
        throw "Pinned Gear receipt client source changed: $($entry.Name)"
    }
}
$input=Get-Content'''.replace("PINNED_CLIENT_MANIFEST", client_sha))
    verifier_git = ["git", "--no-replace-objects", "-C", str(TOOLS.parent)]
    verifier_revision = run([*verifier_git, "rev-parse", "HEAD"], capture_output=True, check=True, text=True).stdout.strip()
    verifier_bytes = run([*verifier_git, "show", f"{verifier_revision}:tools/replay_evidence.py"],
                         capture_output=True, check=True).stdout
    verifier_path = archive / "replay_evidence.py"
    verifier_path.write_bytes(verifier_bytes)
    verifier_sha = digest(verifier_path)
    binding.update(replayVerifierRevision=verifier_revision, replayVerifierSha256=verifier_sha)
    inputs[shared.windows_path(verifier_path)] = verifier_sha
    launcher = replace(launcher, '$input=Get-Content', r'''$replayVerifier=Join-Path $root 'replay_evidence.py'
if((Get-FileHash -LiteralPath $replayVerifier).Hash -ine 'PINNED_VERIFIER_SHA' -or
   $binding.replayVerifierSha256 -ine 'PINNED_VERIFIER_SHA' -or
   $binding.replayVerifierRevision -cne 'PINNED_VERIFIER_REVISION'){
    throw 'Pinned Session A replay verifier changed.'
}
$input=Get-Content'''.replace("PINNED_VERIFIER_SHA", verifier_sha)
                     .replace("PINNED_VERIFIER_REVISION", verifier_revision))
    (archive / "build-manifest.json").write_bytes(build_manifest.read_bytes())
    (archive / "replay-inputs.json").write_text(json.dumps(binding, indent=2), encoding="utf-8")
    (archive / "input-sha256.json").write_text(json.dumps(
        [{"Path": path, "Hash": value} for path, value in inputs.items()], indent=2), encoding="utf-8")
    require(all(ord(char) >= 32 or char in "\n\r\t" for char in launcher),
            "Generated launcher contains a control character.")
    for leaf in ("assembly-review", "stage-receipts"):
        require(launcher.count("$case\\" + leaf) == 2, f"Missing literal archive path for {leaf}.")
    (archive / "launch-session-a.ps1").write_text(launcher, encoding="utf-8")
    (archive / "session-a-control.py").write_text(controller, encoding="utf-8")
    (archive / "verify-desktop.ps1").write_text(desktop_verifier, encoding="utf-8")
    print(shared.windows_path(archive / "launch-session-a.ps1"))


if __name__ == "__main__":
    parser = ArgumentParser(description=__doc__)
    for argument in ("candidate", "archive", "gear", "python"):
        parser.add_argument(f"--{argument}", type=Path, required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--build-manifest", type=Path, required=True)
    parser.add_argument("--build-manifest-sha256", required=True)
    parser.add_argument("--gear-bundle", type=Path)
    parser.add_argument("--gear-bundle-manifest", type=Path)
    parser.add_argument("--gear-bundle-manifest-sha256")
    parser.add_argument("--gear-bundle-commit")
    parser.add_argument("--gear-client-repo", type=Path)
    parser.add_argument("--gear-client-commit")
    stage(**vars(parser.parse_args()))
