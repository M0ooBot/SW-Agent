#!/bin/sh
# SW-Agent's WSL launcher (SPEC/01 §11, DESIGN.md §6.1), installed as ~/.local/bin/sw-agent-shim.
# The WSL plugin's MCP server runs it; it runs the Windows shim through WSL interop and states the
# caller: this distro, and its automount root ([automount] root in /etc/wsl.conf, default /mnt).
# exec, so stdio passes straight through and the shim's exit is the server's exit.
#
# This is a template. The dev install (and later the installer) writes it with @DATA_ROOT_WSL@
# replaced by the data root's WSL path (wslpath -u), with each ' in that path written as '\'' (the
# path sits in single quotes, so nothing in it is expanded). Keep it LF, UTF-8 without a BOM.
# tools/test-wsl-launcher.sh checks it.
root=$(awk -F= '
  /^[[:space:]]*\[/ { sec = tolower($0); next }
  sec ~ /\[automount\]/ && $1 ~ /^[[:space:]]*root[[:space:]]*$/ {
    v = $2; sub(/[[:space:]]*#.*/, "", v); gsub(/^[[:space:]"]+|[[:space:]"]+$/, "", v); print v }' /etc/wsl.conf 2>/dev/null | tail -n1)
root=${root:-/mnt}; root=${root%/}; root=${root:-/}
exec '@DATA_ROOT_WSL@/bin/SwAgent.Shim.exe' --caller wsl --distro "$WSL_DISTRO_NAME" --automount "$root"
