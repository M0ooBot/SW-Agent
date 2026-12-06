#!/bin/sh
# SW-Agent's PreToolUse deny check for Claude Code in WSL (SPEC/01 §10): the WSL plugin's hook runs
# it with the hook's JSON on stdin. It hands the input to the Windows shim's --deny-check through
# WSL interop, which judges each path as Windows opens it and fails closed (exit 2) when it cannot
# decide; the shim's answer (stdout, stderr, exit 0 or 2) is this hook's answer.
#
# When the shim cannot be started (missing, interop off, or any exit other than 0 and 2), this
# falls back to a name check of the path fields, so .sldprt, .sldasm and .slddrw paths are still
# denied by name, and so are changes to a data root's settings.json (the user's safety mode), and
# says so on stderr. It does not block every call then: a broken install must not stop all file
# work (DESIGN.md §2: the agent is cooperative).
#
# This is a template, filled in like the launcher (sw-agent-shim.sh): the placeholder in shim= below
# becomes the data root's WSL path from wslpath -u (so the automount root is honoured), with each '
# written as '\''.
# Keep it LF, UTF-8 without a BOM. tools/test-wsl-launcher.sh checks it.
shim='/mnt/c/Users/test/AppData/Local/SwAgentData-devtest/bin/SwAgent.Shim.exe'
if [ "$#" -eq 1 ] && [ "$1" = --shell-warning ]; then
  [ -x "$shim" ] || exit 0
  # The distro's Windows path of / (empty if wslpath fails) lets the shim read the scripts a command
  # runs and the project's opt-out file when they live in the distro.
  "$shim" --shell-warning --wsl-root "$(wslpath -w / 2>/dev/null)" 2>/dev/null
  exit 0
fi
settings_deny='{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"This is SW-Agent'"'"'s settings.json, which holds the user'"'"'s safety mode. Only the user sets the safety mode, from the SW-Agent tray, so SW-Agent denies file tools that change this file. Read the mode in sw_status.safetyMode; if the task needs a different mode, ask the user."}}'
deny='{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"SolidWorks files (.sldprt, .sldasm, .slddrw) are opaque binaries, so SW-Agent denies file tools on them. To check that a file exists or to list files, use Glob, or ls / Test-Path in the shell. For its references use sw_references (or Kit.Read.References, whose rows say whether each file Exists); for features, properties or geometry use sw_feature_tree or sw_query with Kit.Read; to change it use the sw_* write tools."}}'

input=$(mktemp) || { echo "SW-Agent deny check: cannot create a temporary file; the call is blocked." >&2; exit 2; }
trap 'rm -f "$input"' EXIT
trap 'exit 2' HUP INT TERM
cat > "$input" || { echo "SW-Agent deny check: cannot read the hook input; the call is blocked." >&2; exit 2; }

"$shim" --deny-check < "$input"
status=$?
case $status in
  0|2) exit $status ;;
esac

echo "SW-Agent deny check: the Windows check could not run ($shim, exit $status); checking file names only." >&2
# A path field (file_path, notebook_path, path) whose value ends in a SolidWorks extension, ignoring
# case, perhaps followed by a stream suffix (::$DATA), trailing periods, spaces or separators.
if grep -Eiq '"(file_path|notebook_path|path)"[[:space:]]*:[[:space:]]*"[^"]*\.(sldprt|sldasm|slddrw)(:[^"]*)?([. /]|\\\\)*"' "$input"; then
  printf '%s\n' "$deny"
# A file tool that changes a file, on a data root's settings.json (SwAgentData or SwAgentData-<instance>), which holds the
# user's safety mode.
elif grep -Eq '"tool_name"[[:space:]]*:[[:space:]]*"(Write|Edit|MultiEdit|NotebookEdit)"' "$input" &&
  grep -Eiq '"(file_path|notebook_path)"[[:space:]]*:[[:space:]]*"[^"]*SwAgentData(-[a-z0-9-]+)?(/|\\\\)+settings\.json"' "$input"; then
  printf '%s\n' "$settings_deny"
fi
exit 0
