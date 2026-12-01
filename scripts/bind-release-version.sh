#!/usr/bin/env bash
# Binds a release version to exactly one commit: the tag v<version> must not exist, or must already
# point at this commit. A dispatched release creates the tag up front, so every later artifact of the
# version (images, DMG, cask) provably comes from that commit. An existing tag is never moved.
#
# Env: VERSION, SHA, REPO (owner/name), GH_TOKEN
set -euo pipefail

: "${VERSION:?VERSION is required}"
: "${SHA:?SHA is required}"
: "${REPO:?REPO is required}"

tag="v${VERSION}"
err="$(mktemp)"
trap 'rm -f -- "$err"' EXIT

if existing="$(gh api "repos/${REPO}/commits/${tag}" --jq .sha 2> "$err")"; then
  if [[ "$existing" == "$SHA" ]]; then
    echo "bind: ${tag} already points at ${SHA}"
    exit 0
  fi
  echo "bind: ${tag} points at ${existing}, not ${SHA}. A version belongs to one commit; cut a new version." >&2
  exit 1
fi

# Only a missing tag is acceptable here. Any other failure (auth, rate limit) must not fall through
# to creating a tag.
if ! grep -qE 'HTTP 404|Not Found' "$err"; then
  cat "$err" >&2
  echo "bind: could not look up ${tag}" >&2
  exit 1
fi

gh api -X POST "repos/${REPO}/git/refs" -f "ref=refs/tags/${tag}" -f "sha=${SHA}" --silent
echo "bind: created ${tag} at ${SHA}"
