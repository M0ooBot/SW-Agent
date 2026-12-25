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
running=
pidfile=$mirror/test-logs/windows.pid
# The Windows processes outlive this shell, so an interrupted run stops their tree before it lets go of the lock.
finish() {
  if [ -n "$running" ]; then
    pid=$(tr -dc '0-9' < "$pidfile" 2>/dev/null)
    if [ -z "$pid" ] || { ! taskkill.exe /T /F /PID "$pid" > /dev/null 2>&1 &&
        tasklist.exe /FI "PID eq $pid" 2>/dev/null | grep -q " $pid "; }; then
      echo "The Windows processes of this run could not be stopped, so the lock is kept: $lock" >&2
      return
    fi
  fi
  release
}
trap finish EXIT
trap 'exit 130' HUP INT TERM

mkdir -p "$mirror" || exit 1
rsync -a --delete --exclude .git --exclude bin/ --exclude obj/ --exclude test-logs/ "$repo/" "$mirror/" || exit 1
mkdir -p "$mirror/test-logs"
logs=$mirror/test-logs

# win <command> <log>: runs a command in the mirror on Windows, recording the process to stop. It waits on a background job, so
# that a signal is handled at once.
win() {
  rm -f "$pidfile"
  running=1
  powershell.exe -NoProfile -Command "Set-Content -Path 'C:\SwAgentBuild\write-speed-reads\test-logs\windows.pid' -Value \$PID; Set-Location 'C:\SwAgentBuild\write-speed-reads'; $1; exit \$LASTEXITCODE" < /dev/null > "$2" 2>&1 &
  wait $!
  status=$?
  running=
  return $status
}

build() {
  echo "build $1 $2"
  # No build servers or reused nodes: they would outlive the run, outside the tree it can stop.
  win "dotnet build $1 -c $2 -m:2 -nologo -nodeReuse:false -p:UseSharedCompilation=false" "$logs/build-$2-$(basename "$1").log" || {
    grep -E "error|Build FAILED" "$logs/build-$2-$(basename "$1").log" | head -40
    exit 1
  }
}

for project in Host Bridge Core; do build "tests\\SwAgent.$project.Tests" Debug; done
# The Debug-only additions must leave the Release worker building.
build "src\\SwAgent.Host" Release

failed=0
# run <project> <log> [-class <full name>]...   The test programs use xUnit's own runner, not "dotnet test".
run() {
  project=$1 log=$logs/$2.log
  shift 2
  exe=$(ls "$mirror"/tests/SwAgent."$project".Tests/bin/Debug/*/SwAgent."$project".Tests.exe 2>/dev/null | head -1)
  [ -n "$exe" ] || { echo "no test executable for $project" >&2; exit 1; }
  arguments=
  for argument in "$@"; do arguments="$arguments '$argument'"; done
  win "Set-Location '$(wslpath -w "$(dirname "$exe")")'; & '$(wslpath -w "$exe")' $arguments" "$log"
  status=$?
  total=$(grep -aoE "Total: *[0-9]+" "$log" | tail -1 | tr -dc '0-9')
  echo "$log: exit $status, total ${total:-?}"
  [ $status -eq 0 ] || { failed=1; grep -aE "\[FAIL\]|error|Assert" "$log" | head -40; }
}

# The first filtered run must show the size of its class; otherwise the filter was not passed on and nothing below means anything.
expected=$(cat "$repo"/tests/SwAgent.Host.Tests/Jobs/CheckedAct*.cs | grep -cE '^ *\[(Fact|InlineData)')
run Host checked-act -class SwAgent.Host.Tests.Jobs.CheckedActRecheckTests
if [ "${total:-0}" -ne "$expected" ]; then
  echo "CheckedActRecheckTests has $expected tests, but the filtered run reported ${total:-none}." >&2
  exit 1
fi
run Host structure -class SwAgent.Host.Tests.Jobs.LivePartStructureTests -class SwAgent.Host.Tests.Verification.ReadModelStateTests
run Host captures -class SwAgent.Host.Tests.Jobs.SessionCaptureTests
run Host all
run Bridge bridge
run Core core

[ $failed -eq 0 ] && echo "PASSED" || echo "FAILED, see $logs"
exit $failed
