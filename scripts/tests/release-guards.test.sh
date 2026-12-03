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

state() { # env assignments...
  : > "$FAKE_GH_LOG"
  out="$(env PATH="$work/bin:$PATH" IMAGE=ghcr.io/o/drive-api DIGEST="sha256:$(printf 'a%.0s' {1..64})" REPOSITORY=o/drive SHA=aaaa VERSION=1.2.3 \
    "$@" bash "$here/../existing-image-state.sh" 2> "$work/state.err")"
  code=$?
  err="$(cat "$work/state.err")"
}

state FAKE_GH_ATTEST=ok
assert_eq "existing image, attested for this commit: reuse" attested "$out"
assert_eq "existing image, attested for this commit: exit 0" 0 "$code"

state FAKE_GH_ATTEST=other-source FAKE_DOCKER_REVISION=aaaa FAKE_DOCKER_VERSION=1.2.3
assert_eq "existing image attested for another commit: refused" refuse "$out"
assert_eq "existing image attested for another commit: exit 1" 1 "$code"
assert_contains "existing image attested for another commit: says why" "$err" "different commit"

state FAKE_GH_ATTEST=none FAKE_DOCKER_REVISION=aaaa FAKE_DOCKER_VERSION=1.2.3
assert_eq "no attestation, labels name this commit and version: repair" repair "$out"
assert_eq "no attestation, labels name this commit and version: exit 0" 0 "$code"

state FAKE_GH_ATTEST=none FAKE_DOCKER_REVISION=bbbb FAKE_DOCKER_VERSION=1.2.3
assert_eq "no attestation, image built from an earlier commit: refused" refuse "$out"
assert_eq "no attestation, image built from an earlier commit: exit 1" 1 "$code"

state FAKE_GH_ATTEST=none FAKE_DOCKER_REVISION=aaaa FAKE_DOCKER_VERSION=1.2.2
assert_eq "no attestation, labels name another version: refused" refuse "$out"

state FAKE_GH_ATTEST=none FAKE_DOCKER_REVISION= FAKE_DOCKER_VERSION=
assert_eq "no attestation, image carries no labels: refused" refuse "$out"

state FAKE_GH_ATTEST=error FAKE_DOCKER_REVISION=bbbb FAKE_DOCKER_VERSION=1.2.3
assert_eq "verification failing for another reason, wrong labels: refused" refuse "$out"

state FAKE_GH_ATTEST=none FAKE_DOCKER_MODE=error
assert_eq "no attestation, labels unreadable: refused" refuse "$out"

finish
