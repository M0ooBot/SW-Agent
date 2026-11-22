#!/bin/sh
# SW-Agent's PreToolUse deny check for Claude Code in WSL (SPEC/01 §10): the WSL plugin's hook runs
# it with the hook's JSON on stdin. It hands the input to the Windows shim's --deny-check through
# WSL interop, which judges each path as Windows opens it and fails closed (exit 2) when it cannot
# decide; the shim's answer (stdout, stderr, exit 0 or 2) is this hook's answer.
#
# When the shim cannot be started (missing, interop off, or any exit other than 0 and 2), this
# falls back to an extension check of the path fields, so .sldprt, .sldasm and .slddrw paths are
# still denied by name, and says so on stderr. It does not block every call then: a broken install
# must not stop all file work (DESIGN.md §2: the agent is cooperative).
#
# This is a template, filled in like the launcher (sw-agent-shim.sh): the placeholder in shim= below
# becomes the data root's WSL path from wslpath -u (so the automount root is honoured), with each '
# written as '\''.
# Keep it LF, UTF-8 without a BOM. tools/test-wsl-launcher.sh checks it.
shim='/mnt/c/Users/test/AppData/Local/SwAgentData-devtest/bin/SwAgent.Shim.exe'
if [ "$#" -eq 1 ] && [ "$1" = --shell-warning ]; then
  [ -x "$shim" ] || exit 0
  "$shim" --shell-warning 2>/dev/null
  exit 0
fi
deny='{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"SolidWorks files are binary; use the sw_* tools"}}'

input=$(mktemp) || { echo "SW-Agent deny check: cannot create a temporary file; the call is blocked." >&2; exit 2; }
trap 'rm -f "$input"' EXIT
trap 'exit 2' HUP INT TERM
cat > "$input" || { echo "SW-Agent deny check: cannot read the hook input; the call is blocked." >&2; exit 2; }

"$shim" --deny-check < "$input"
status=$?
case $status in
  0|2) exit $status ;;
esac

echo "SW-Agent deny check: the Windows check could not run ($shim, exit $status); checking file extensions only." >&2
# A path field (file_path, notebook_path, path) whose value ends in a SolidWorks extension, ignoring
# case, perhaps followed by a stream suffix (::$DATA), trailing periods, spaces or separators.
if grep -Eiq '"(file_path|notebook_path|path)"[[:space:]]*:[[:space:]]*"[^"]*\.(sldprt|sldasm|slddrw)(:[^"]*)?([. /]|\\\\)*"' "$input"; then
  printf '%s\n' "$deny"
fi
exit 0
