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
#   ensure-launcher <file> <name> <legacy-file> <receipt-base>
#                                    upgrade a launcher only with matching prior ownership
#   remove-launcher <name> <legacy-file> <receipt-base>
#                                    remove a launcher only when its exact ownership can be verified
#   locate-claude                    print the path of Claude Code's claude command (exit 3 when
#                                    there is none)
#   claude <args>...                 run that claude with <args>; its output and exit code pass
#                                    through
#
#   locate-codex / codex <args>...  find or run the distro's Codex CLI
#   discover-clients                list the available SW-Agent client targets
#
# --codex-home sets CODEX_HOME for codex (a scratch home for tests).
# --config-dir sets CLAUDE_CONFIG_DIR for claude (a scratch configuration for tests).
# Keep it LF, UTF-8 without a BOM; plain POSIX sh.
set -u

die() { printf 'dev-install-wsl: %s\n' "$*" >&2; exit 1; }

if [ "${1:-}" = "--workspace" ]; then
  [ $# -ge 2 ] || die "--workspace needs a folder"
  cd -- "$2" || die "cannot enter $2"
  shift 2
fi

if [ "${1:-}" = "--codex-home" ]; then
  [ $# -ge 2 ] || die "--codex-home needs a folder"
  case $2 in /*) ;; *) die "--codex-home must be an absolute WSL path" ;; esac
  CODEX_HOME=$2
  export CODEX_HOME
  shift 2
fi

if [ "${1:-}" = "--config-dir" ]; then
  [ $# -ge 2 ] || die "--config-dir needs a folder"
  CLAUDE_CONFIG_DIR=$2
  export CLAUDE_CONFIG_DIR
  shift 2
fi

# The first line of a shell's output that is an executable file: what 'command -v' printed,
# whatever the shell's startup files printed around it.
first_executable() {
  while IFS= read -r line; do
    case $line in
      /*) [ -f "$line" ] && [ -x "$line" ] && { printf '%s\n' "$line"; return 0; } ;;
    esac
  done
  return 1
}

# Find the CLI in the user's login shell, then an
# interactive one (Ubuntu's .bashrc returns early in a non-interactive shell, which is where nvm and
# many installers put their PATH lines), the same with bash, then the usual install folders.
locate_cli() {
  cli=$1
  user_shell=$(getent passwd "$(id -un)" 2>/dev/null | cut -d: -f7)
  for sh_path in "$user_shell" /bin/bash; do
    [ -n "$sh_path" ] && [ -x "$sh_path" ] || continue
    for mode in -lc -ic; do
      found=$("$sh_path" "$mode" "command -v $cli" </dev/null 2>/dev/null | first_executable) && {
        printf '%s\n' "$found"
        return 0
      }
    done
  done
  for candidate in "$HOME/.local/bin/$cli" "$HOME/.$cli/local/$cli" "$HOME/.npm-global/bin/$cli" \
                   "$HOME"/.nvm/versions/node/*/bin/"$cli" "/usr/local/bin/$cli" "/usr/bin/$cli"; do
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
    [ ! -L "$target" ] && [ -f "$target" ] && grep -q "^# SW-Agent's WSL launcher" "$target" 2>/dev/null ||
      die "$target exists and is not an SW-Agent launcher; move it away and run the install again"
  fi
  return 0
}

hash_file() { sha256sum -- "$1" | cut -d' ' -f1; }

command=${1:-}
[ $# -gt 0 ] && shift
case $command in
  check-launcher)
    [ $# -eq 1 ] || die "check-launcher takes <name>"
    check_launcher "$1"
    ;;
  install-launcher|ensure-launcher)
    expected=2
    [ "$command" = ensure-launcher ] && expected=4
    [ $# -eq "$expected" ] || die "invalid arguments for $command"
    source_file=$1
    check_launcher "$2"
    [ -f "$source_file" ] || die "no launcher at $source_file"
    bin_dir="$HOME/.local/bin"
    target="$bin_dir/$2"
    mkdir -p "$bin_dir" || die "cannot create $bin_dir"

    if [ "$command" = ensure-launcher ]; then
      # A receipt is scoped to this Windows data root, WSL distro and user ID.
      receipt="$4.$(id -u).sha256"
      if [ -e "$receipt" ] || [ -L "$receipt" ]; then
        [ ! -L "$receipt" ] && [ -f "$receipt" ] || die "$receipt is not a regular file"
      fi
      replace_launcher=yes
      hash=$(hash_file "$source_file")
      [ -n "$hash" ] || die "cannot hash $source_file"
      current=
      if [ -f "$target" ]; then
        if cmp -s "$source_file" "$target"; then
          if [ -x "$target" ]; then
            if [ -f "$receipt" ] && grep -qxF "$hash" "$receipt"; then exit 0; fi
            replace_launcher=no
          fi
        else
          # Earlier dev installers record the exact launcher source in their cache.
          current=$(hash_file "$target")
          if [ -z "$current" ] || { ! { [ -f "$receipt" ] && grep -qxF "$current" "$receipt"; } && ! { [ -f "$3" ] && cmp -s "$3" "$target"; }; }; then
            die "$target differs from this installation's launcher"
          fi
        fi
      fi
      marker=$(mktemp "$receipt.new.XXXXXXXX") || die "cannot stage $receipt"
      # Record both owned versions before changing the launcher. An interruption can
      # leave either one in place, and a later removal can recognize both.
      if ! { printf '%s\n' "$hash"; [ -z "$current" ] || printf '%s\n' "$current"; } > "$marker" ||
         ! mv -fT "$marker" "$receipt"; then
        rm -f "$marker"
        die "cannot stage $receipt"
      fi
      [ "$replace_launcher" = yes ] || exit 0
    fi

    temp=$(mktemp "$bin_dir/.$2.new.XXXXXXXX") || die "cannot stage $target"
    if ! { cp "$source_file" "$temp" && chmod 755 "$temp" && mv -fT "$temp" "$target"; }; then
      rm -f "$temp"
      die "cannot write $target"
    fi
    printf '%s\n' "$target"
    ;;
  remove-launcher)
    [ $# -eq 3 ] || die "remove-launcher takes <name> <legacy-file> <receipt-base>"
    case $1 in */*|""|.*) die "not a launcher name: $1" ;; esac
    target="$HOME/.local/bin/$1"
    receipt="$3.$(id -u).sha256"
    clear_receipt() {
      if [ ! -L "$receipt" ] && [ -f "$receipt" ]; then rm -- "$receipt" || die "cannot remove $receipt"; fi
    }
    if [ ! -e "$target" ] && [ ! -L "$target" ]; then clear_receipt; exit 0; fi
    if [ -L "$target" ] || [ ! -f "$target" ] || [ "$(stat -c %a -- "$target")" != 755 ]; then
      printf '%s\n' 'Kept the WSL launcher because it was modified or its ownership could not be verified.'
      exit 0
    fi
    current=$(hash_file "$target")
    if [ -n "$current" ] && { { [ ! -L "$receipt" ] && [ -f "$receipt" ] && grep -qxF "$current" "$receipt"; } ||
        { [ ! -L "$2" ] && [ -f "$2" ] && cmp -s "$2" "$target"; }; }; then
      rm -- "$target" || die "cannot remove $target"
      printf '%s\n' 'Removed the unused WSL launcher.'
      clear_receipt
    else
      printf '%s\n' 'Kept the WSL launcher because it was modified or its ownership could not be verified.'
    fi
    ;;
  init-codex-test-home)
    case ${CODEX_HOME:-} in /*) ;; *) die 'init-codex-test-home requires an absolute --codex-home' ;; esac
    marker="$CODEX_HOME/.sw-agent-codex-test"
    [ ! -f "$marker" ] || exit 0
    mkdir -p "$CODEX_HOME" || die "cannot create $CODEX_HOME"
    [ -z "$(ls -A "$CODEX_HOME")" ] || die "Codex test home '$CODEX_HOME' must be empty or an existing SW-Agent Codex test home"
    (set -C; : > "$marker") || die "cannot mark $CODEX_HOME as an SW-Agent Codex test home"
    ;;
  locate-claude|locate-codex)
    cli=${command#locate-}
    locate_cli "$cli" || { printf 'dev-install-wsl: no %s command found for %s\n' "$cli" "$(id -un)" >&2; exit 3; }
    ;;
  discover-clients)
    if locate_cli claude >/dev/null; then printf 'Claude\n'; fi
    if locate_cli codex >/dev/null; then printf 'Codex\n'; fi
    ;;
  claude|codex)
    exe=$(locate_cli "$command") || { printf 'dev-install-wsl: no %s command found for %s\n' "$command" "$(id -un)" >&2; exit 3; }
    # An nvm or npm install runs on the node beside it.
    PATH="$(dirname "$exe"):$PATH"
    export PATH
    exec "$exe" "$@"
    ;;
  *)
    die "usage: dev-install-wsl.sh [--config-dir <dir> | --codex-home <dir>] init-codex-test-home | check-launcher <name> | install-launcher <file> <name> | ensure-launcher <file> <name> <legacy-file> <receipt-base> | discover-clients | locate-claude | locate-codex | claude <args>... | codex <args>..."
    ;;
esac
