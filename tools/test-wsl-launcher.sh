#!/bin/sh
# Checks the WSL launcher template (src/SwAgent.Shim/wsl/sw-agent-shim.sh, SPEC/01 §11) in WSL:
# for each /etc/wsl.conf below it must pass the right --automount root, and a data root with a
# space and a single quote must survive the documented escaping. The template is instantiated in
# a scratch folder with the config path pointed at a fixture and the shim replaced by a stand-in
# that prints its arguments. Pass a generated deny-check.sh to run the same guard checks on it.
# Run from anywhere: sh tools/test-wsl-launcher.sh [generated-deny-check.sh]
set -eu

here=$(CDPATH= cd -- "$(dirname "$0")" && pwd) # CDPATH would make cd print the folder too
template="$here/../src/SwAgent.Shim/wsl/sw-agent-shim.sh"
if [ "$#" -gt 1 ]; then
  echo 'usage: test-wsl-launcher.sh [generated-deny-check.sh]' >&2
  exit 2
fi
hook_template=${1:-"$here/../src/SwAgent.Shim/wsl/sw-agent-deny-check.sh"}
[ -f "$hook_template" ] || { echo "No deny-check.sh at $hook_template" >&2; exit 2; }
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT INT TERM

for t in "$template" "$hook_template"; do
  if grep -q "$(printf '\r')" "$t"; then
    echo "FAIL: $t has CR line endings" >&2
    exit 1
  fi
  if [ "$(head -c 3 "$t" | od -An -tx1 | tr -d ' ')" = "efbbbf" ]; then
    echo "FAIL: $t starts with a BOM" >&2
    exit 1
  fi
done

# A data root with a space and a single quote, escaped as the installer must escape it.
data_root="$scratch/Data Root's"
mkdir -p "$data_root/bin"
# The stand-in shim: prints its arguments, or (STUB_MODE) plays the --deny-check answers.
cat > "$data_root/bin/SwAgent.Shim.exe" <<'EOF'
#!/bin/sh
case "${STUB_MODE:-args}" in
  args) for a in "$@"; do printf '%s\n' "$a"; done ;;
  deny) printf '%s' "$*" > "$STUB_ARGS"; cat > "$STUB_SEEN"; printf 'DENY-FROM-SHIM\n' ;;
  allow) cat > /dev/null ;;
  block) cat > /dev/null; echo "blocked by the shim" >&2; exit 2 ;;
  crash) exit 134 ;;
esac
EOF
chmod +x "$data_root/bin/SwAgent.Shim.exe"
escaped=$(printf '%s' "$data_root" | sed "s/'/'\\\\''/g")
# The same, made literal for a sed replacement (\, & and the | delimiter escaped).
sed_escaped=$(printf '%s' "$escaped" | sed 's/[\\&|]/\\&/g')

failures=0
check() { # name, wsl.conf content (printf format; "-" for no file), expected root[, launcher arguments]
  conf="$scratch/wsl.conf"
  rm -f "$conf"
  [ "$2" = "-" ] || printf "$2" > "$conf"
  launcher="$scratch/sw-agent-shim"
  sed -e "s|/etc/wsl.conf|$conf|" -e "s|@DATA_ROOT_WSL@|$sed_escaped|" "$template" > "$launcher"
  extra=${4:-}
  # shellcheck disable=SC2086 # $extra is split on purpose: it holds whole words.
  got=$(WSL_DISTRO_NAME="Test Distro" sh "$launcher" $extra | tr '\n' ' ')
  want="--caller wsl --distro Test Distro --automount $3 ${extra:+$extra }"
  if [ "$got" = "$want" ]; then
    echo "ok   $1"
  else
    echo "FAIL $1: got [$got], want [$want]" >&2
    failures=$((failures + 1))
  fi
}

check "no wsl.conf"                  "-"                                              /mnt
check "no automount section"         "[boot]\nsystemd=true\n"                         /mnt
check "root elsewhere is ignored"    "[boot]\nroot = /nope/\n[automount]\nenabled=true\n" /mnt
check "root with trailing slash"     "[automount]\nroot = /windir/\n"                 /windir
check "quoted, commented, indented"  "[automount]\n  root = \"/x/\"  # drives\n"       /x
check "section name in any case"     "[AutoMount]\nRoot=/c2\n"                        /mnt
check "key in lower case"            "[AutoMount]\nroot=/c2\n"                        /c2
check "CRLF config"                  "[automount]\r\nroot=/crlf/\r\n"                 /crlf
check "last root wins"               "[automount]\nroot=/a\nroot=/b\n"                 /b
check "root is /"                    "[automount]\nroot = /\n"                         /
check "launcher arguments follow"    "-"                                              /mnt "--instance smoke"
# A stub wslpath that answers -w / with $1 (or fails, for "-").
stubs="$scratch/stubs"
mkdir -p "$stubs"
stub_wslpath() {
  if [ "$1" = "-" ]; then
    printf '#!/bin/sh\nexit 1\n' > "$stubs/wslpath"
  else
    printf '#!/bin/sh\n[ "$1 $2" = "-w /" ] || exit 1\nprintf "%%s\\n" '"'%s'"'\n' "$1" > "$stubs/wslpath"
  fi
  chmod +x "$stubs/wslpath"
}

# The Codex guard goes straight to the shim, with the distro's root so the shim can read its scripts.
stub_wslpath '\\wsl.localhost\Test\'
if [ "$(PATH="$stubs:$PATH" sh "$launcher" --codex-deny-check | tr '\n' ' ')" = '--codex-deny-check --wsl-root \\wsl.localhost\Test\ ' ]; then
  echo 'ok   Codex guard switch goes straight to the shim with the WSL root'
else
  echo 'FAIL Codex guard switch did not reach the shim with the WSL root' >&2
  failures=$((failures + 1))
fi
stub_wslpath -
if [ "$(PATH="$stubs:$PATH" sh "$launcher" --codex-deny-check | tr '\n' ' ')" = '--codex-deny-check --wsl-root  ' ]; then
  echo 'ok   Codex guard without wslpath passes an empty WSL root'
else
  echo 'FAIL Codex guard without wslpath did not pass an empty WSL root' >&2
  failures=$((failures + 1))
fi

# The distro when the client gives no WSL_DISTRO_NAME: from wslpath -w /, stubbed here.
check_distro() { # name, WSL_DISTRO_NAME, what the stub wslpath -w / prints, expected distro
  stub_wslpath "$3"
  launcher="$scratch/sw-agent-shim"
  sed -e "s|/etc/wsl.conf|$scratch/none.conf|" -e "s|@DATA_ROOT_WSL@|$sed_escaped|" "$template" > "$launcher"
  got=$(PATH="$stubs:$PATH" WSL_DISTRO_NAME="$2" sh "$launcher" | sed -n '4p')
  if [ "$got" = "$4" ]; then
    echo "ok   $1"
  else
    echo "FAIL $1: got distro [$got], want [$4]" >&2
    failures=$((failures + 1))
  fi
}

check_distro "distro from WSL_DISTRO_NAME"   "Ubuntu"  '\\wsl.localhost\Other\'    Ubuntu
check_distro "distro from wsl.localhost"     ""        '\\wsl.localhost\Ubuntu-24.04\' Ubuntu-24.04
check_distro "distro from wsl\$"             ""        '\\wsl$\Debian\'             Debian
check_distro "no distro to be found"         ""        'C:\'                         ""

# The WSL deny check (sw-agent-deny-check.sh): the shim's answer passes through; when the shim
# cannot run, the name check still denies SolidWorks paths, and file tools that change a data root's
# settings.json (the user's safety mode, SPEC/11).
deny_json='{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"SolidWorks files (.sldprt, .sldasm, .slddrw) are opaque binaries, so SW-Agent denies file tools on them. To check that a file exists or to list files, use Glob, or ls / Test-Path in the shell. For its references use sw_references (or Kit.Read.References, whose rows say whether each file Exists); for features, properties or geometry use sw_feature_tree or sw_query with Kit.Read; to change it use the sw_* write tools."}}'
check_hook() { # name, stub mode ("missing": no shim at all), input, stdout, exit, stderr part, optional hook mode, optional shim arguments
  root_for_hook=$sed_escaped
  [ "$2" = "missing" ] && root_for_hook="$scratch/no such data root"
  hook="$scratch/deny-check.sh"
  sed -e "s|^shim=.*|shim='$root_for_hook/bin/SwAgent.Shim.exe'|" "$hook_template" > "$hook"
  rm -f "$scratch/seen" "$scratch/args"
  out=$(printf '%s' "$3" | PATH="$stubs:$PATH" STUB_MODE="$2" STUB_SEEN="$scratch/seen" STUB_ARGS="$scratch/args" sh "$hook" ${7:+"$7"} 2> "$scratch/err") && code=0 || code=$?
  ok=1
  [ "$out" = "$4" ] || ok=0
  [ "$code" = "$5" ] || ok=0
  [ -z "$6" ] || grep -qF -- "$6" "$scratch/err" || ok=0
  if [ "$2" = "deny" ]; then
    [ "$(cat "$scratch/seen")" = "$3" ] || ok=0
    [ "$(cat "$scratch/args")" = "${8:-${7:---deny-check}}" ] || ok=0
  fi
  if [ "$ok" = 1 ]; then
    echo "ok   $1"
  else
    echo "FAIL $1: got exit $code, stdout [$out], stderr [$(cat "$scratch/err")]" >&2
    failures=$((failures + 1))
  fi
}

sw_read='{"tool_name":"Read","tool_input":{"file_path":"C:\\w\\PART.SLDPRT"}}'
md_read='{"tool_name":"Read","tool_input":{"file_path":"/home/u/notes.md"}}'
check_hook "hook: the shim's denial passes through"  deny    "$sw_read" "DENY-FROM-SHIM" 0 ""
check_hook "hook: the shim's allowance passes through" allow "$sw_read" "" 0 ""
check_hook "hook: the shim's block passes through"   block   "$md_read" "" 2 "blocked by the shim"
check_hook "hook: shim crashed, extension denied"    crash   "$sw_read" "$deny_json" 0 "names only"
check_hook "hook: no shim, extension denied"         missing "$sw_read" "$deny_json" 0 "names only"
check_hook "hook: no shim, other file allowed"       missing "$md_read" "" 0 "names only"
check_hook "hook: no shim, Grep path"                missing '{"tool_name":"Grep","tool_input":{"pattern":"x","path": "/mnt/c/a.sldasm."}}' "$deny_json" 0 ""
check_hook "hook: no shim, notebook stream"          missing '{"tool_name":"NotebookEdit","tool_input":{"notebook_path":"x.slddrw::$DATA"}}' "$deny_json" 0 ""
check_hook "hook: no shim, trailing separator"       missing '{"tool_name":"Write","tool_input":{"file_path":"C:\\w\\a.sldprt\\"}}' "$deny_json" 0 ""
check_hook "hook: no shim, content mentions only"    missing '{"tool_name":"Write","tool_input":{"file_path":"notes.md","content":"see x.sldprt"}}' "" 0 ""
check_hook "hook: no shim, other extension"          missing '{"tool_name":"Read","tool_input":{"file_path":"a.sldprt.bak"}}' "" 0 ""
check_hook "hook: no shim, Grep without a path"      missing '{"tool_name":"Grep","tool_input":{"pattern":"sldprt"}}' "" 0 ""
settings_json=$(sed -n "s/^settings_deny='\(.*\)'$/\1/p" "$hook_template" | sed "s/'\"'\"'/'/g")
[ -n "$settings_json" ] || { echo "FAIL: no settings_deny line in $hook_template" >&2; failures=$((failures + 1)); }
check_hook "hook: no shim, settings.json Write denied" missing '{"tool_name":"Write","tool_input":{"file_path":"/mnt/c/Users/u/AppData/Local/SwAgentData/settings.json","content":"{}"}}' "$settings_json" 0 ""
check_hook "hook: no shim, test instance Edit denied" missing '{"tool_name":"Edit","tool_input":{"file_path":"C:\\Users\\u\\AppData\\Local\\SwAgentData-e2e\\Settings.json"}}' "$settings_json" 0 ""
check_hook "hook: no shim, settings.json Read allowed" missing '{"tool_name":"Read","tool_input":{"file_path":"/mnt/c/Users/u/AppData/Local/SwAgentData/settings.json"}}' "" 0 ""
check_hook "hook: no shim, other settings.json allowed" missing '{"tool_name":"Write","tool_input":{"file_path":"/home/u/app/settings.json"}}' "" 0 ""
shell='{"tool_name":"Bash","tool_input":{"command":"echo inert"}}'
stub_wslpath '\\wsl.localhost\Test\'
check_hook "shell warning: uses the advisory argument and the WSL root" deny "$shell" "DENY-FROM-SHIM" 0 "" --shell-warning '--shell-warning --wsl-root \\wsl.localhost\Test\'
stub_wslpath -
check_hook "shell warning: no wslpath gives an empty WSL root" deny "$shell" "DENY-FROM-SHIM" 0 "" --shell-warning '--shell-warning --wsl-root '
check_hook "shell warning: an unavailable shim allows the command" missing "$shell" "" 0 "" --shell-warning
check_hook "shell warning: shim failure allows the command" block "$shell" "" 0 "" --shell-warning

# The dev install's WSL helper (tools/dev-install-wsl.sh) installs the launcher into a scratch
# HOME, and never replaces a file there that is not an SW-Agent launcher.
helper="$here/dev-install-wsl.sh"
home="$scratch/home"
mkdir -p "$home/.local/bin"
filled="$scratch/filled-launcher"
sed -e "s|@DATA_ROOT_WSL@|$sed_escaped|" "$template" > "$filled"
check_helper() { # name, expected exit, command and arguments...
  name=$1
  want=$2
  shift 2
  HOME="$home" sh "$helper" "$@" > "$scratch/out" 2> "$scratch/err" && code=0 || code=$?
  if [ "$code" = "$want" ]; then
    echo "ok   $name"
  else
    echo "FAIL $name: got exit $code, stdout [$(cat "$scratch/out")], stderr [$(cat "$scratch/err")]" >&2
    failures=$((failures + 1))
  fi
}
expect() { # name, condition...
  name=$1
  shift
  if "$@"; then echo "ok   $name"; else echo "FAIL $name" >&2; failures=$((failures + 1)); fi
}
check_helper "helper: no launcher yet passes the check"      0 check-launcher sw-agent-shim
check_helper "helper: installs a new launcher"               0 install-launcher "$filled" sw-agent-shim
expect       "helper: the launcher is the filled template, mode 755" \
  sh -c 'cmp -s "$1" "$2" && [ "$(stat -c %a "$2")" = 755 ]' sh "$filled" "$home/.local/bin/sw-agent-shim"
check_helper "helper: its own launcher passes the check"     0 check-launcher sw-agent-shim
printf '# changed\n' >> "$filled"
check_helper "helper: replaces its own launcher"             0 install-launcher "$filled" sw-agent-shim
expect       "helper: the replaced launcher is the new one"  cmp -s "$filled" "$home/.local/bin/sw-agent-shim"
printf '#!/bin/sh\necho mine\n' > "$home/.local/bin/sw-agent-shim-other"
check_helper "helper: a foreign file fails the check"        1 check-launcher sw-agent-shim-other
check_helper "helper: refuses to replace a foreign file"     1 install-launcher "$filled" sw-agent-shim-other
expect       "helper: the foreign file is untouched" \
  sh -c '[ "$(cat "$1")" = "$(printf "#!/bin/sh\necho mine")" ]' sh "$home/.local/bin/sw-agent-shim-other"
check_helper "helper: refuses a name with a slash"           1 install-launcher "$filled" ../sw-agent-shim

if [ "$failures" -ne 0 ]; then
  echo "$failures check(s) failed" >&2
  exit 1
fi
echo "all launcher checks passed"
