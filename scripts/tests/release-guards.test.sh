#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
cp "$here/fake-gh" "$work/bin/gh"
cp "$here/fake-docker" "$work/bin/docker"
export FAKE_GH_LOG="$work/gh.log"

bind() { # env assignments...
  : > "$FAKE_GH_LOG"
  rm -f "$FAKE_GH_LOG.state"
  out="$(env PATH="$work/bin:$PATH" VERSION=1.2.3 SHA=aaaa REPO=o/drive "$@" bash "$here/../bind-release-version.sh" 2>&1)"
  code=$?
  calls="$(cat "$FAKE_GH_LOG")"
}

bind FAKE_GH_TAG_SHA=
assert_eq "bind: new version exits 0" 0 "$code"
assert_contains "bind: tag created at the commit" "$calls" "repos/o/drive/git/refs -f ref=refs/tags/v1.2.3 -f sha=aaaa"
assert_not_contains "bind: never asks the commits endpoint" "$calls" "/commits/"

bind FAKE_GH_TAG_SHA=aaaa
assert_eq "bind: same commit exits 0" 0 "$code"
assert_not_contains "bind: same commit creates nothing" "$calls" "git/refs"

bind FAKE_GH_TAG_SHA=bbbb
assert_eq "bind: tag on another commit exits 1" 1 "$code"
assert_contains "bind: says why" "$out" "cut a new version"
assert_not_contains "bind: never moves the tag" "$calls" "git/refs"

bind FAKE_GH_TAG_SHA=tagobj FAKE_GH_TAG_TYPE=tag FAKE_GH_TAG_OBJECT=aaaa
assert_eq "bind: annotated tag on this commit exits 0" 0 "$code"
assert_contains "bind: annotated tag is followed" "$calls" "git/tags/tagobj"

bind FAKE_GH_TAG_SHA=tagobj FAKE_GH_TAG_TYPE=tag FAKE_GH_TAG_OBJECT=bbbb
assert_eq "bind: annotated tag on another commit exits 1" 1 "$code"

bind FAKE_GH_TAG_SHA= FAKE_GH_ERROR=1
assert_eq "bind: a 403 on lookup exits 1" 1 "$code"
assert_not_contains "bind: a 403 on lookup creates nothing" "$calls" "git/refs"

bind FAKE_GH_TAG_SHA= FAKE_GH_CREATE=empty
assert_eq "bind: 409 on create exits 1" 1 "$code"

bind FAKE_GH_TAG_SHA= FAKE_GH_CREATE=exists
assert_eq "bind: 422 on create with no ref afterwards exits 1" 1 "$code"

# Two runs race: the create answers 422 because the other run's tag appeared in between.
bind FAKE_GH_TAG_SHA= FAKE_GH_CREATE=race FAKE_GH_RACE_SHA=aaaa
assert_eq "bind: lost race to a run for this commit exits 0" 0 "$code"
assert_eq "bind: lost race re-reads the tag" 2 "$(grep -c 'git/ref/tags' <<< "$calls")"

bind FAKE_GH_TAG_SHA= FAKE_GH_CREATE=race FAKE_GH_RACE_SHA=bbbb
assert_eq "bind: lost race to a run for another commit exits 1" 1 "$code"
assert_contains "bind: lost race says why" "$out" "cut a new version"

digest() { # mode
  out="$(env PATH="$work/bin:$PATH" FAKE_DOCKER_MODE="$1" bash "$here/../image-digest.sh" ghcr.io/o/x:1.0.0 2> /dev/null)"
  code=$?
}
digest ok
assert_eq "digest: found exits 0" 0 "$code"
assert_eq "digest: prints it" "sha256:$(printf 'a%.0s' {1..64})" "$out"
digest missing
assert_eq "digest: missing exits 3" 3 "$code"
digest error
assert_eq "digest: other failure exits 1" 1 "$code"

finish
