#!/bin/sh
# Run in WSL with a disposable Linux home. No installed launcher or client config is touched.
set -eu
helper="$(dirname -- "$0")/dev-install-wsl.sh"
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
export HOME="$fixture/home"
name=sw-agent-shim-launcher-test
target="$HOME/.local/bin/$name"
first="$fixture/first"
next="$fixture/next"
legacy="$fixture/legacy"
receipts="$fixture/receipt"
receipt="$receipts.$(id -u).sha256"
printf '%s\n' '#!/bin/sh' "# SW-Agent's WSL launcher" 'exit 0' > "$first"
printf '%s\n' '#!/bin/sh' "# SW-Agent's WSL launcher" 'exit 1' > "$next"

ensure() { sh "$helper" ensure-launcher "$1" "$name" "$legacy" "$receipts" >/dev/null; }
remove() { sh "$helper" remove-launcher "$name" "$legacy" "$receipts" >/dev/null; }
absent() { [ ! -e "$target" ] && [ ! -L "$target" ] && [ ! -e "$receipt" ]; }

ensure "$first"
remove
absent
remove
absent

ensure "$first"
printf 'user modification\n' >> "$target"
remove
grep -qx 'user modification' "$target"
[ -f "$receipt" ]
cp "$first" "$target"
chmod 700 "$target"
remove
[ "$(stat -c %a -- "$target")" = 700 ]
rm -- "$target"
ln -s "$first" "$target"
remove
[ -L "$target" ]
rm -- "$target"
printf 'unrelated executable\n' > "$target"
chmod 755 "$target"
remove
grep -qx 'unrelated executable' "$target"
rm -- "$target"
remove
absent

# Interrupted replacement: the receipt was committed for both versions, but the old file remains.
ensure "$first"
ensure "$next"
cp "$first" "$target"
remove
absent

# Earlier dev installs retained the source bytes as their ownership record.
cp "$first" "$legacy"
sh "$helper" install-launcher "$first" "$name" >/dev/null
remove
absent
printf '%s\n' 'Owned, legacy, repeated, interrupted, unrelated and modified WSL launcher cases passed.'
