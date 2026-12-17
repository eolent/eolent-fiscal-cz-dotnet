#!/usr/bin/env bash
# Checks the copy of the hub's fiscal-cz conformance material under tests/Eolent.FiscalCz.Core.Tests/Hub.
#   integrity: the copy equals the hub's files at the commit in Hub/HUB_REF (nobody edited it by hand). Always fails on a difference.
#   behind:    the hub's main has changed conformance/fiscal-cz since HUB_REF. A warning in "integrity" mode, a failure in "strict" mode.
# Usage: scripts/check-hub-drift.sh [integrity|strict]     HUB_REMOTE overrides the hub's address (a path or URL).
set -euo pipefail
mode="${1:-integrity}"
remote="${HUB_REMOTE:-https://github.com/eolent/eolent.git}"
root="$(cd "$(dirname "$0")/.." && pwd)"
hub_copy="$root/tests/Eolent.FiscalCz.Core.Tests/Hub"
ref="$(tr -d '[:space:]' < "$hub_copy/HUB_REF")"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

git clone --quiet --filter=blob:none --no-checkout "$remote" "$work/hub"
mkdir "$work/pinned"
git -C "$work/hub" archive "$ref" conformance/fiscal-cz | tar -x -C "$work/pinned"
pinned="$work/pinned/conformance/fiscal-cz"

status=0
for item in vectors fixtures pki lib fake-authority README.md; do
  if ! diff -r "$pinned/$item" "$hub_copy/$item" > "$work/diff.txt"; then
    echo "::error::The copy of $item differs from the hub at $ref. Run scripts/sync-hub.sh instead of editing it."
    head -20 "$work/diff.txt"
    status=1
  fi
done

head_ref="$(git -C "$work/hub" rev-parse HEAD)"
if ! git -C "$work/hub" diff --quiet "$ref" "$head_ref" -- conformance/fiscal-cz; then
  message="The hub's conformance/fiscal-cz changed after $ref (hub is at $head_ref). Run scripts/sync-hub.sh and the tests."
  if [ "$mode" = "strict" ]; then
    echo "::error::$message"
    status=1
  else
    echo "::warning::$message"
  fi
fi
[ "$status" -eq 0 ] && echo "The copy of the hub material is intact and pinned at $ref."
exit "$status"
