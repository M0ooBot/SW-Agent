#!/bin/sh
# Checks launcher ownership without touching the real distro home.
set -eu
helper="$(cd -- "$(dirname -- "$0")" && pwd)/dev-install-wsl.sh"
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
export HOME="$scratch/home"
mkdir -p "$HOME/.local/bin" "$scratch/owner-a" "$scratch/owner-b"
launcher="$HOME/.local/bin/sw-agent-setup-test"
prior="$scratch/previous.sh"
next="$scratch/next.sh"
printf '#!/bin/sh\n# SW-Agent\047s WSL launcher\necho prior\n' > "$prior"
printf '#!/bin/sh\n# SW-Agent\047s WSL launcher\necho next\n' > "$next"

ensure() {
  sh "$helper" ensure-launcher "$1" sw-agent-setup-test "$scratch/missing" "$scratch/$2/receipt"
}

ensure "$prior" owner-a
[ -x "$launcher" ] && cmp "$prior" "$launcher"

if ensure "$next" owner-b; then echo 'A different data root adopted the launcher' >&2; exit 1; fi
cmp "$prior" "$launcher"

# A launcher swap interrupted just before updating the hash can recover on retry.
receipt="$scratch/owner-a/receipt.$(id -u).sha256"
cp "$receipt" "$scratch/old-hash"
ensure "$next" owner-a
cmp "$next" "$launcher"
cp "$scratch/old-hash" "$receipt"
ensure "$next" owner-a
ensure "$prior" owner-a
cmp "$prior" "$launcher"

printf '# local customization\n' >> "$launcher"
if ensure "$next" owner-a; then echo 'A customized launcher was replaced' >&2; exit 1; fi
grep -q '^# local customization' "$launcher"
rm -- "$launcher"
ln -s "$prior" "$launcher"
if ensure "$next" owner-a; then echo 'A symbolic link was replaced' >&2; exit 1; fi
[ -L "$launcher" ]
rm -- "$launcher"
mkfifo "$launcher"
if ensure "$next" owner-a; then echo 'A FIFO was replaced' >&2; exit 1; fi
[ -p "$launcher" ]
echo 'Launcher ownership, upgrade and refusal checks passed.'
