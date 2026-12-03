#!/usr/bin/env bash
# Renders packaging/drive.rb.in to the given output path.
# Every value is checked against a strict pattern first because it is substituted into Ruby source.
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: VERSION=... SHA256=... BUNDLE_ID=... REPO=... $0 <output.rb>" >&2
  exit 64
fi

out="$1"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
template="${CASK_TEMPLATE:-$here/../packaging/drive.rb.in}"

: "${VERSION:?VERSION is required}"
: "${SHA256:?SHA256 is required}"
: "${BUNDLE_ID:?BUNDLE_ID is required}"
: "${REPO:?REPO is required (owner/name)}"
MIN_MACOS="${MIN_MACOS:-sequoia}"

check() {
  local name="$1" value="$2" pattern="$3"
  if [[ ! "$value" =~ $pattern ]]; then
    echo "render-cask: $name has an unexpected shape: '$value'" >&2
    exit 65
  fi
}

check VERSION "$VERSION" '^[0-9]+\.[0-9]+\.[0-9]+$'
check SHA256 "$SHA256" '^[0-9a-f]{64}$'
check BUNDLE_ID "$BUNDLE_ID" '^[A-Za-z0-9.-]+$'
check REPO "$REPO" '^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$'
check MIN_MACOS "$MIN_MACOS" '^[a-z]+$'

[[ -f "$template" ]] || { echo "render-cask: template not found: $template" >&2; exit 66; }

sed \
  -e "s|@@VERSION@@|$VERSION|g" \
  -e "s|@@SHA256@@|$SHA256|g" \
  -e "s|@@BUNDLE_ID@@|$BUNDLE_ID|g" \
  -e "s|@@REPO@@|$REPO|g" \
  -e "s|@@MIN_MACOS@@|$MIN_MACOS|g" \
  "$template" > "$out"

if grep -q '@@' "$out"; then
  echo "render-cask: unreplaced placeholder left in $out" >&2
  exit 67
fi
