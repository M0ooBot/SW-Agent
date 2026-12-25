#!/bin/sh
# Builds the read-savings branch in its Windows mirror and runs the tests it needs (SPEC/12), holding the measuring lock.
# Run from WSL. No SolidWorks: the tests use stand-ins. Logs: <mirror>/test-logs.
set -u

repo=$(cd "$(dirname "$0")/.." && pwd)
lock=/mnt/c/SwAgentBuild/write-speed-measuring.lock
mirror=/mnt/c/SwAgentBuild/write-speed-reads
mine="write-speed-reads pid $$ since $(date -Iseconds)"

# noclobber makes taking the lock atomic; another holder's file is never touched.
if ! (set -C; printf '%s\n' "$mine" > "$lock") 2>/dev/null; then
  echo "The measuring lock is held: $(cat "$lock")" >&2
  exit 1
fi
release() { [ "$(cat "$lock" 2>/dev/null)" = "$mine" ] && rm -f "$lock"; }
trap release EXIT
trap 'exit 130' INT TERM

mkdir -p "$mirror" || exit 1
rsync -a --delete --exclude .git --exclude bin/ --exclude obj/ --exclude test-logs/ "$repo/" "$mirror/" || exit 1
mkdir -p "$mirror/test-logs"
logs=$mirror/test-logs

win() { powershell.exe -NoProfile -Command "Set-Location 'C:\SwAgentBuild\write-speed-reads'; $1; exit \$LASTEXITCODE"; }

build() {
  echo "build $1 $2"
  win "dotnet build $1 -c $2 -m:2 -nologo" > "$logs/build-$2-$(basename "$1").log" 2>&1 || {
    grep -E "error|Build FAILED" "$logs/build-$2-$(basename "$1").log" | head -40
    exit 1
  }
}

for project in Host Bridge Core; do build "tests\\SwAgent.$project.Tests" Debug; done
# The Debug-only additions must leave the Release worker building.
build "src\\SwAgent.Host" Release

failed=0
# run <project> <log> [filter arguments]
run() {
  project=$1 log=$logs/$2.log
  shift 2
  exe=$(ls "$mirror"/tests/SwAgent."$project".Tests/bin/Debug/*/SwAgent."$project".Tests.exe 2>/dev/null | head -1)
  [ -n "$exe" ] || { echo "no test executable for $project" >&2; exit 1; }
  "$exe" "$@" > "$log" 2>&1
  status=$?
  total=$(grep -aE "^ *total: " "$log" | tail -1 | tr -dc '0-9')
  echo "$log: exit $status, total ${total:-?}"
  [ $status -eq 0 ] || { failed=1; grep -aE "^failed |error|Assert" "$log" | head -40; }
}

# The first filtered run must show the size of its class; otherwise the filter was not passed on and nothing below means anything.
expected=$(cat "$repo"/tests/SwAgent.Host.Tests/Jobs/CheckedAct*.cs | grep -cE '^ *\[(Fact|InlineData)')
run Host checked-act --filter-class SwAgent.Host.Tests.Jobs.CheckedActRecheckTests
if [ "${total:-0}" -ne "$expected" ]; then
  echo "CheckedActRecheckTests has $expected tests, but the filtered run reported ${total:-none}." >&2
  exit 1
fi
run Host structure --filter-class SwAgent.Host.Tests.Jobs.LivePartStructureTests SwAgent.Host.Tests.Verification.ReadModelStateTests
run Host captures --filter-class SwAgent.Host.Tests.Jobs.SessionCaptureTests
run Host all
run Bridge bridge
run Core core

[ $failed -eq 0 ] && echo "PASSED" || echo "FAILED, see $logs"
exit $failed
