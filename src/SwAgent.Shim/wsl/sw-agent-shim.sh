#!/bin/sh
# SW-Agent's WSL launcher (SPEC/01 §11, DESIGN.md §6.1), installed as ~/.local/bin/sw-agent-shim.
# The WSL plugin's MCP server runs it; it runs the Windows shim through WSL interop and states the
# caller: this distro, and its automount root ([automount] root in /etc/wsl.conf, default /mnt).
# exec, so stdio passes straight through and the shim's exit is the server's exit. Arguments given
# to the launcher follow the caller's (the dev install's test instances add --instance <name>).
#
# This is a template. The dev install (and later the installer) writes it with the placeholder in
# the exec line below replaced by the data root's WSL path (wslpath -u), with each ' in that path written as '\'' (the
# path sits in single quotes, so nothing in it is expanded). Keep it LF, UTF-8 without a BOM.
# tools/test-wsl-launcher.sh checks it.
shim='@DATA_ROOT_WSL@/bin/SwAgent.Shim.exe'
if [ "$#" -eq 1 ] && [ "$1" = --codex-deny-check ]; then
  # The distro's Windows path of / (empty if wslpath fails), for the shell hook's script reads.
  exec "$shim" --codex-deny-check --wsl-root "$(wslpath -w / 2>/dev/null)"
fi
root=$(awk -F= '
  /^[[:space:]]*\[/ { sec = tolower($0); next }
  sec ~ /\[automount\]/ && $1 ~ /^[[:space:]]*root[[:space:]]*$/ {
    v = $2; sub(/[[:space:]]*#.*/, "", v); gsub(/^[[:space:]"]+|[[:space:]"]+$/, "", v); print v }' /etc/wsl.conf 2>/dev/null | tail -n1)
root=${root:-/mnt}; root=${root%/}; root=${root:-/}
# The distro: $WSL_DISTRO_NAME, or when a client starts this without it, the distro in this
# distro's Windows path of / (\\wsl.localhost\<distro>\ or \\wsl$\<distro>\).
distro=${WSL_DISTRO_NAME:-}
if [ -z "$distro" ]; then
  distro=$(wslpath -w / 2>/dev/null | sed -n -e 's|^\\\\wsl\.localhost\\\([^\\]*\).*|\1|p' -e 's|^\\\\wsl\$\\\([^\\]*\).*|\1|p' | head -n1)
fi
exec "$shim" --caller wsl --distro "$distro" --automount "$root" "$@"
