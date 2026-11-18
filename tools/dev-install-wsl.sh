#!/bin/sh
# The WSL half of tools/dev-install.ps1 (SPEC/01 §10, DESIGN.md §14.5). The install script copies
# this file into the data root and runs it inside each chosen distro through
#   wsl.exe -d <distro> --exec sh <this file> [--config-dir <dir>] <command> ...
# so that everything it does happens as the distro's own user, with the distro's own paths:
#
#   check-launcher <name>            exit 0 when ~/.local/bin/<name> is missing or an SW-Agent
#                                    launcher, else 1 with the reason (the install's precheck)
#   install-launcher <file> <name>   install <file> (the launcher the install script filled in) as
#                                    ~/.local/bin/<name>, mode 755, replacing only a file that is
#                                    an SW-Agent launcher already
#   locate-claude                    print the path of Claude Code's claude command (exit 3 when
#                                    there is none)
#   claude <args>...                 run that claude with <args>; its output and exit code pass
#                                    through
#
# --config-dir sets CLAUDE_CONFIG_DIR for claude (a scratch configuration for tests).
# Keep it LF, UTF-8 without a BOM; plain POSIX sh.
set -u

die() { printf 'dev-install-wsl: %s\n' "$*" >&2; exit 1; }

if [ "${1:-}" = "--config-dir" ]; then
  [ $# -ge 2 ] || die "--config-dir needs a folder"
  CLAUDE_CONFIG_DIR=$2
  export CLAUDE_CONFIG_DIR
  shift 2
fi

# The first line of a shell's output that is an executable file: what 'command -v claude' printed,
# whatever the shell's startup files printed around it.
first_executable() {
  while IFS= read -r line; do
    case $line in
      /*) [ -f "$line" ] && [ -x "$line" ] && { printf '%s\n' "$line"; return 0; } ;;
    esac
  done
  return 1
}

# Claude Code's claude, found as DESIGN.md §14.5 says: the user's login shell, then an
# interactive one (Ubuntu's .bashrc returns early in a non-interactive shell, which is where nvm and
# many installers put their PATH lines), the same with bash, then the usual install folders.
locate_claude() {
  user_shell=$(getent passwd "$(id -un)" 2>/dev/null | cut -d: -f7)
  for sh_path in "$user_shell" /bin/bash; do
    [ -n "$sh_path" ] && [ -x "$sh_path" ] || continue
    for mode in -lc -ic; do
      found=$("$sh_path" "$mode" 'command -v claude' </dev/null 2>/dev/null | first_executable) && {
        printf '%s\n' "$found"
        return 0
      }
    done
  done
  for candidate in "$HOME/.local/bin/claude" "$HOME/.claude/local/claude" "$HOME/.npm-global/bin/claude" \
                   "$HOME"/.nvm/versions/node/*/bin/claude /usr/local/bin/claude /usr/bin/claude; do
    if [ -f "$candidate" ] && [ -x "$candidate" ]; then
      printf '%s\n' "$candidate"
      return 0
    fi
  done
  return 3
}

# Fails unless ~/.local/bin/<name> is missing or a launcher this install wrote (its template's
# first comment line).
check_launcher() {
  name=$1
  case $name in */*|""|.*) die "not a launcher name: $name" ;; esac
  target="$HOME/.local/bin/$name"
  if [ -e "$target" ] || [ -L "$target" ]; then
    grep -q "^# SW-Agent's WSL launcher" "$target" 2>/dev/null ||
      die "$target exists and is not an SW-Agent launcher; move it away and run the install again"
  fi
  return 0
}

command=${1:-}
[ $# -gt 0 ] && shift
case $command in
  check-launcher)
    [ $# -eq 1 ] || die "check-launcher takes <name>"
    check_launcher "$1"
    ;;
  install-launcher)
    [ $# -eq 2 ] || die "install-launcher takes <file> <name>"
    source_file=$1
    check_launcher "$2"
    [ -f "$source_file" ] || die "no launcher at $source_file"
    bin_dir="$HOME/.local/bin"
    target="$bin_dir/$2"
    mkdir -p "$bin_dir" || die "cannot create $bin_dir"
    temp="$bin_dir/.$2.new.$$"
    cp "$source_file" "$temp" && chmod 755 "$temp" && mv -f "$temp" "$target" || {
      rm -f "$temp"
      die "cannot write $target"
    }
    printf '%s\n' "$target"
    ;;
  locate-claude)
    locate_claude || { printf 'dev-install-wsl: no claude command found for %s\n' "$(id -un)" >&2; exit 3; }
    ;;
  claude)
    claude=$(locate_claude) || { printf 'dev-install-wsl: no claude command found for %s\n' "$(id -un)" >&2; exit 3; }
    # An nvm or npm install runs on the node beside it.
    PATH="$(dirname "$claude"):$PATH"
    export PATH
    exec "$claude" "$@"
    ;;
  *)
    die "usage: dev-install-wsl.sh [--config-dir <dir>] check-launcher <name> | install-launcher <file> <name> | locate-claude | claude <args>..."
    ;;
esac
