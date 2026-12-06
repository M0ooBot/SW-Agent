"""Stage a sealed private keeper for an owned-stop acceptance case."""

import argparse
from hashlib import sha256

from r3_build_seal import DEBUG_SMOKE, verify_build_seal
import json
from pathlib import Path
import re
from subprocess import run


BUILD = Path("/mnt/c/SwAgentBuild")
BASELINE = BUILD / "spec10-u3b4-final" / "harness"
REQUIRED = (
    "e3-owned-stop.py", "e3-verify-owned-stages.py", "e2-holdoff-probe.py", "e3-assembly-save-set.py",
    "e3-service-grants.py", "e3-live-service-proof.py", "approve-dev-write.ps1",
    "e3-gear-spline-save-set.py", "invoke-dev-owned-stop.ps1",
)
ROUTES = (
    "stage_hang_killed", "cleanup_release_input", "cleanup_stop_now", "cleanup_stop_timeout",
    "cleanup_force_stop", "cleanup_force_stop_tray", "cleanup_stop_native_stage",
    "cleanup_release_during_backup", "cleanup_preflight_stop", "set_preflight_stop",
)


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def windows(path):
    return run(["wslpath", "-w", str(path)], check=True, capture_output=True, text=True).stdout.strip()


def stage(candidate, archive, commit, manifest_sha256, case="stage_hang_killed"):
    require(case in ROUTES, "Select one supported native control case.")
    require(re.fullmatch(r"[a-f0-9]{40}", commit), "Supply the exact integrated commit.")
    build = BUILD.resolve(strict=True)
    candidate = candidate.resolve(strict=True)
    require(candidate.parent == build and archive.parent.resolve(strict=True) == build and not archive.exists(),
            "Use a sealed candidate and a vacant staging directory directly under C:\\SwAgentBuild.")
    repo = Path(__file__).resolve().parent.parent
    inputs = {str(candidate / relative): digest
              for relative, digest in verify_build_seal(candidate, commit, manifest_sha256).items()}
    for leaf in (*REQUIRED, Path(__file__).name):
        relative = "tools/" + leaf
        expected = run(["git", "-C", str(repo), "show", f"{commit}:{relative}"], check=True, capture_output=True).stdout
        path = candidate / relative
        actual = path.read_bytes()
        require(actual.replace(b"\r\n", b"\n") == expected.replace(b"\r\n", b"\n"),
                f"Candidate differs from the reviewed source in {relative}.")
        inputs[str(path)] = sha256(actual).hexdigest()

    harness = archive / "harness"
    harness.mkdir(parents=True)
    for leaf in ("launch.ps1", "private-child.ps1", "verify-desktop.ps1", "run.py"):
        path = BASELINE / leaf
        raw = path.read_bytes()
        text = raw.decode("utf-8-sig").replace("\r\n", "\n")
        inputs[str(path)] = sha256(raw).hexdigest()
        if leaf == "launch.ps1":
            selector = "'cleanup_kill_reported','set_stop_now')][string]$Case)"
            require(text.count(selector) == 1, "The frozen keeper's case list changed.")
            additional = "','".join(route for route in ROUTES if route not in (
                "cleanup_release_input", "cleanup_stop_now", "cleanup_stop_timeout",
                "cleanup_force_stop", "cleanup_force_stop_tray"
            ))
            text = text.replace(selector, f"'cleanup_kill_reported','set_stop_now','{additional}')][string]$Case)")
            anchor = r"$root=$PSScriptRoot"
            require(text.count(anchor) == 1, "The frozen keeper root binding changed.")
            text = text.replace(anchor, anchor + r"""
$binding = Get-Content -LiteralPath (Join-Path (Split-Path $root -Parent) 'keeper-inputs.json') -Raw | ConvertFrom-Json -AsHashtable
if ($Case -cne $binding['case']) { throw 'Use the exact acceptance case sealed by this keeper.' }
if ([IO.Path]::GetFullPath($Build) -ine $binding['debugSmokeBin']) { throw 'Use the sealed Debug Smoke build.' }
foreach ($map in @($binding['files'], $binding['generated'])) {
    foreach ($entry in $map.GetEnumerator()) {
        if ((Get-FileHash -LiteralPath $entry.Key).Hash -ine $entry.Value) {
            throw "A pinned watchdog input changed: $($entry.Key)"
        }
    }
}
$sealedBinaries=@($binding['files'].Keys | Where-Object { $_ -match '\.(exe|dll)$' })
$actualBinaries=@(Get-ChildItem -LiteralPath $Build -Recurse -File | Where-Object { $_.Extension -in '.dll','.exe' } | ForEach-Object { $_.FullName })
if (Compare-Object -ReferenceObject $sealedBinaries -DifferenceObject $actualBinaries) { throw 'The sealed watchdog build binary inventory changed.' }
""")
            owned_start = "function OwnedStart([string]$image,[string]$argLine){"
            cad_start = "$cad=OwnedStart $target $cadCommand"
            require(text.count(owned_start) == 1 and text.count(cad_start) == 1,
                    "The frozen keeper's CAD launch changed.")
            text = text.replace(owned_start, owned_start[:-2] + ",[switch]$ShowWindow){")
            text = text.replace(cad_start, cad_start + " -ShowWindow")
            normal = "[SwAgent.Win32.Processes.SuspendedDesktopProcess]::Create($image, $argLine, $root, $desktop.StartupName, $handle)"
            require(text.count(normal) == 1, "The frozen keeper's desktop process launch changed.")
            simulated = "'cleanup_stop_timeout','cleanup_force_stop','cleanup_force_stop_tray')"
            require(text.count(simulated) == 1, "The frozen keeper's measure selector changed.")
            text = text.replace(simulated, simulated[:-1] + ",'cleanup_preflight_stop','set_preflight_stop')")
            text = text.replace(normal, r"""if($ShowWindow -and $image -ieq $target){
            [SwAgent.Win32.Processes.SuspendedDesktopProcess]::CreateVisible($image, $argLine, $root, $desktop.StartupName, $handle)
        } else {
            [SwAgent.Win32.Processes.SuspendedDesktopProcess]::Create($image, $argLine, $root, $desktop.StartupName, $handle)
        }""")
        if leaf == "run.py":
            original = 'TOOLS = ROOT.parent.parent / "spec10-u3b" / "tools"'
            require(text.count(original) == 1, "The frozen keeper's helper path changed.")
            text = text.replace(original, 'TOOLS = Path(' + repr(windows(candidate / "tools")) + ')')
        (harness / leaf).write_text(text, encoding="utf-8")
    records = {windows(Path(path)): digest for path, digest in inputs.items()}
    generated = {windows(path): sha256(path.read_bytes()).hexdigest() for path in harness.iterdir()}
    bin_path = candidate / DEBUG_SMOKE
    (archive / "keeper-inputs.json").write_text(json.dumps(
        dict(case=case, commit=commit, files=records, generated=generated, debugSmokeBin=windows(bin_path)), indent=2) + "\n",
        encoding="utf-8")
    print(windows(harness / "launch.ps1"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--candidate", required=True, type=Path)
    parser.add_argument("--archive", required=True, type=Path)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--manifest-sha256", required=True, help="Independently supplied SHA-256 of build-manifest.json")
    parser.add_argument("--case", choices=ROUTES, default="stage_hang_killed")
    args = parser.parse_args()
    stage(args.candidate, args.archive, args.commit, args.manifest_sha256, args.case)
