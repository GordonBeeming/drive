#!/usr/bin/env bash
# Binds a release version to exactly one commit: the tag v<version> must not exist, or must already
# point at this commit. A dispatched release creates the tag up front, so every later artifact of the
# version (images, DMG, cask) provably comes from that commit. An existing tag is never moved.
#
# GitHub documents these answers (docs.github.com/en/rest/git/refs):
#   GET  git/ref/tags/<tag>   200 found, 404 no such ref, 409 empty repository
#   POST git/refs             201 created, 409 empty repository, 422 validation failed (including a ref
#                             that already exists, as when two runs race)
# The commits/<tag> lookup is not used: for a missing tag it answers 422, not 404.
#
# Env: VERSION, SHA, REPO (owner/name), GH_TOKEN
set -euo pipefail

: "${VERSION:?VERSION is required}"
: "${SHA:?SHA is required}"
: "${REPO:?REPO is required}"

tag="v${VERSION}"
err="$(mktemp)"
trap 'rm -f -- "$err"' EXIT

# Prints the commit the tag points at, or nothing when there is no such tag. Any other failure exits.
tag_commit() {
  local ref type sha
  if ! ref="$(gh api "repos/${REPO}/git/ref/tags/${tag}" --jq '[.object.type, .object.sha] | @tsv' 2> "$err")"; then
    if grep -q 'HTTP 404' "$err"; then
      return 0
    fi
    cat "$err" >&2
    echo "bind: could not look up ${tag}" >&2
    exit 1
  fi
  type="${ref%%$'\t'*}"
  sha="${ref##*$'\t'}"
  # An annotated tag points at a tag object; follow it to the commit.
  if [[ "$type" == tag ]]; then
    if ! sha="$(gh api "repos/${REPO}/git/tags/${sha}" --jq .object.sha 2> "$err")"; then
      cat "$err" >&2
      echo "bind: could not resolve the annotated tag ${tag}" >&2
      exit 1
    fi
  fi
  printf '%s' "$sha"
}

check() { # existing commit
  if [[ "$1" == "$SHA" ]]; then
    echo "bind: ${tag} points at ${SHA}"
    return 0
  fi
  echo "bind: ${tag} points at ${1}, not ${SHA}. A version belongs to one commit; cut a new version." >&2
  exit 1
}

existing="$(tag_commit)"
if [[ -n "$existing" ]]; then
  check "$existing"
  exit 0
fi

if gh api -X POST "repos/${REPO}/git/refs" -f "ref=refs/tags/${tag}" -f "sha=${SHA}" --silent 2> "$err"; then
  echo "bind: created ${tag} at ${SHA}"
  exit 0
fi

# 422 also means the tag appeared between the lookup and the create. Accept that only if it points here.
if grep -q 'HTTP 422' "$err"; then
  raced="$(tag_commit)"
  if [[ -n "$raced" ]]; then
    check "$raced"
    exit 0
  fi
fi
cat "$err" >&2
echo "bind: could not create ${tag}" >&2
exit 1
