#!/usr/bin/env bash
# Copies the hub's fiscal-cz conformance material (the vectors, fixtures, test PKI and the fake authority) into the tests,
# and records the hub commit in tests/Eolent.FiscalCz.Core.Tests/Hub/HUB_REF.
# Usage: scripts/sync-hub.sh <path to a checkout of github.com/eolent/eolent>
set -euo pipefail
hub="${1:?usage: sync-hub.sh <path to a checkout of the hub>}"
dest="$(cd "$(dirname "$0")/.." && pwd)/tests/Eolent.FiscalCz.Core.Tests/Hub"
src="$hub/conformance/fiscal-cz"
rm -rf "$dest"
mkdir -p "$dest"
for d in vectors fixtures pki lib fake-authority; do cp -R "$src/$d" "$dest/$d"; done
cp "$src/README.md" "$dest/README.md"
git -C "$hub" rev-parse HEAD > "$dest/HUB_REF"
echo "synced hub $(cat "$dest/HUB_REF")"
