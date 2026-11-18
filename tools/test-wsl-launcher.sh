#!/bin/sh
# Checks the WSL launcher template (src/SwAgent.Shim/wsl/sw-agent-shim.sh, SPEC/01 §11) in WSL:
# for each /etc/wsl.conf below it must pass the right --automount root, and a data root with a
# space and a single quote must survive the documented escaping. The template is instantiated in
# a scratch folder with the config path pointed at a fixture and the shim replaced by a stand-in
# that prints its arguments. Run from anywhere: sh tools/test-wsl-launcher.sh
set -eu

here=$(cd "$(dirname "$0")" && pwd)
template="$here/../src/SwAgent.Shim/wsl/sw-agent-shim.sh"
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT INT TERM

if grep -q "$(printf '\r')" "$template"; then
  echo "FAIL: the template has CR line endings" >&2
  exit 1
fi
if [ "$(head -c 3 "$template" | od -An -tx1 | tr -d ' ')" = "efbbbf" ]; then
  echo "FAIL: the template starts with a BOM" >&2
  exit 1
fi

# A data root with a space and a single quote, escaped as the installer must escape it.
data_root="$scratch/Data Root's"
mkdir -p "$data_root/bin"
cat > "$data_root/bin/SwAgent.Shim.exe" <<'EOF'
#!/bin/sh
for a in "$@"; do printf '%s\n' "$a"; done
EOF
chmod +x "$data_root/bin/SwAgent.Shim.exe"
escaped=$(printf '%s' "$data_root" | sed "s/'/'\\\\''/g")
# The same, made literal for a sed replacement (\, & and the | delimiter escaped).
sed_escaped=$(printf '%s' "$escaped" | sed 's/[\\&|]/\\&/g')

failures=0
check() { # name, wsl.conf content (printf format; "-" for no file), expected root
  conf="$scratch/wsl.conf"
  rm -f "$conf"
  [ "$2" = "-" ] || printf "$2" > "$conf"
  launcher="$scratch/sw-agent-shim"
  sed -e "s|/etc/wsl.conf|$conf|" -e "s|@DATA_ROOT_WSL@|$sed_escaped|" "$template" > "$launcher"
  got=$(WSL_DISTRO_NAME="Test Distro" sh "$launcher" | tr '\n' ' ')
  want="--caller wsl --distro Test Distro --automount $3 "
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

# The distro when the client gives no WSL_DISTRO_NAME: from wslpath -w /, stubbed here.
stubs="$scratch/stubs"
mkdir -p "$stubs"
check_distro() { # name, WSL_DISTRO_NAME, what the stub wslpath -w / prints, expected distro
  printf '#!/bin/sh\n[ "$1 $2" = "-w /" ] || exit 1\nprintf "%%s\\n" '"'%s'"'\n' "$3" > "$stubs/wslpath"
  chmod +x "$stubs/wslpath"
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

if [ "$failures" -ne 0 ]; then
  echo "$failures check(s) failed" >&2
  exit 1
fi
echo "all launcher checks passed"
