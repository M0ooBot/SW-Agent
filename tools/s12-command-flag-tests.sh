#!/bin/sh
# Builds the CommandInProgress fix in its Windows mirror and runs the tests it needs (SPEC/12), holding the measuring lock.
# Run from WSL. No SolidWorks: the tests use stand-ins (the EndToEnd tests that would start a worker skip while one runs).
# Logs: <mirror>/test-logs.
set -u

repo=$(cd "$(dirname "$0")/.." && pwd)
lock=/mnt/c/SwAgentBuild/write-speed-measuring.lock
mirror=/mnt/c/SwAgentBuild/command-flag
windows='C:\SwAgentBuild\command-flag'
mine="command-flag tests pid $$ since $(date -Iseconds)"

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
rsync -a --delete --exclude .git --exclude bin/ --exclude obj/ --exclude test-logs/ --exclude artifacts/knowledge/ "$repo/" "$mirror/" || exit 1
mkdir -p "$mirror/test-logs"
logs=$mirror/test-logs

# win <command> <log>: runs a command in the mirror on Windows, recording the process to stop. It waits on a background job, so
# that a signal is handled at once.
win() {
  rm -f "$pidfile"
  running=1
  powershell.exe -NoProfile -Command "Set-Content -Path '$windows\test-logs\windows.pid' -Value \$PID; Set-Location '$windows'; $1; exit \$LASTEXITCODE" < /dev/null > "$2" 2>&1 &
  wait $!
  status=$?
  running=
  return $status
}

build() {
  log=$logs/build-$2-$(basename "$1").log
  echo "build $1 $2"
  # No build servers or reused nodes: they would outlive the run, outside the tree it can stop.
  win "dotnet build $1 -c $2 -m:2 -nologo -nodeReuse:false -p:UseSharedCompilation=false" "$log" || {
    grep -E "error|Build FAILED" "$log" | head -40
    exit 1
  }
}

build SwAgent.sln Debug
# The Debug-only additions must leave the Release worker building.
build "src\\SwAgent.Host" Release

failed=0
# run <project> <log> [filter arguments]. Through dotnet test: the test programs run directly use xUnit's own runner, which has
# other options.
run() {
  project=SwAgent.$1.Tests log=$logs/$2.log
  extra=
  [ "$1" = Bridge ] && extra="--long-running 60"
  shift 2
  arguments=
  for argument in "$@"; do arguments="$arguments '$argument'"; done
  win "dotnet test --project tests\\$project\\$project.csproj -c Debug --no-build --timeout 20m $extra $arguments" "$log"
  status=$?
  total=$(grep -aE "^ *total: " "$log" | tail -1 | tr -dc '0-9')
  echo "$log: exit $status, total ${total:-?}"
  [ $status -eq 0 ] || { failed=1; grep -aE -A6 "^failed " "$log" | head -60; }
}

# A filtered run must show the size of its class; otherwise the filter was not passed on and nothing below means anything.
# filtered <project> <log> <class> <source file>
filtered() {
  expected=$(grep -cE '^ *\[(Fact|InlineData)' "$repo/$4")
  run "$1" "$2" --filter-class "$3"
  if [ "${total:-0}" -ne "$expected" ]; then
    echo "$3 has $expected tests, but the filtered run reported ${total:-none}." >&2
    exit 1
  fi
}

filtered Host counting SwAgent.Host.Tests.Journal.CommandFlagCountingTests tests/SwAgent.Host.Tests/Journal/CommandFlagCountingTests.cs
filtered Host write-flag SwAgent.Host.Tests.Journal.WriteCommandFlagTests tests/SwAgent.Host.Tests/Journal/WriteCommandFlagTests.cs
filtered Bridge once SwAgent.Bridge.Tests.OncePerInstanceTests tests/SwAgent.Bridge.Tests/OncePerInstanceTests.cs
run Host host
run Bridge bridge
run Core core
run Shim shim
run EndToEnd end-to-end

[ $failed -eq 0 ] && echo "PASSED" || echo "FAILED, see $logs"
exit $failed
