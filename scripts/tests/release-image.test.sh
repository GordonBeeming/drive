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
existing_digest="sha256:$(printf 'a%.0s' {1..64})"

existing() { # env assignments...
  : > "$FAKE_GH_LOG"
  : > "$work/output"
  out="$(env PATH="$work/bin:$PATH" GITHUB_OUTPUT="$work/output" REGISTRY_IMAGE=ghcr.io/o/drive-api VERSION=1.2.3 \
    REPOSITORY=o/drive COMMIT=cccc DEFAULT_BRANCH=main "$@" bash "$here/../existing-image.sh" 2>&1)"
  code=$?
  calls="$(cat "$FAKE_GH_LOG")"
  written="$(cat "$work/output")"
}

existing FAKE_DOCKER_MODE=missing
assert_eq "existing: no image exits 0" 0 "$code"
assert_eq "existing: no image builds" "digest=" "$written"

existing FAKE_DOCKER_MODE=error
assert_eq "existing: registry failure stops the run" 1 "$code"
assert_eq "existing: registry failure writes nothing" "" "$written"

existing FAKE_GH_VERIFY_REF=refs/tags/v1.2.3
assert_eq "existing: attested for this commit exits 0" 0 "$code"
assert_eq "existing: attested image is reused" "digest=$existing_digest" "$written"
assert_not_contains "existing: attested image needs no attestation lookup" "$calls" "attestations/"

existing FAKE_GH_VERIFY_REF=refs/heads/main
assert_eq "existing: a dispatched release's attestation is accepted" "digest=$existing_digest" "$written"

# The repair path: nothing attests this digest, so it was never deployable and this run builds over it.
existing FAKE_GH_VERIFY_MSG="no attestations found" FAKE_GH_ATTESTATIONS=0
assert_eq "existing: unattested image exits 0" 0 "$code"
assert_eq "existing: unattested image is rebuilt, not reused" "digest=" "$written"

existing FAKE_GH_VERIFY_MSG="no attestations found" FAKE_GH_ATTESTATIONS=404
assert_eq "existing: a 404 from the attestation list means none" "digest=" "$written"

# An image somebody else's workflow or an earlier commit attested must not be certified for this commit.
existing FAKE_GH_VERIFY_MSG="policy mismatch: source digest" FAKE_GH_ATTESTATIONS=2
assert_eq "existing: attested for another commit stops the run" 1 "$code"
assert_eq "existing: attested for another commit writes no output" "" "$written"
assert_contains "existing: attested for another commit asks for a new version" "$out" "Cut a new version"

# A failed verify that is not a clear "none" (network, auth) must not read as a missing attestation.
existing FAKE_GH_VERIFY_MSG="Error: dial tcp: i/o timeout" FAKE_GH_ATTESTATIONS=ERROR
assert_eq "existing: a failing lookup stops the run" 1 "$code"
assert_eq "existing: a failing lookup writes no output" "" "$written"

# The main build looks for its own tag and signer; an image the release workflow signed does not count.
main_sha="$(printf 'b%.0s' {1..40})"
main_signer=o/drive/.github/workflows/main.yml
existing FAKE_GH_VERIFY_REF=refs/heads/main FAKE_GH_VERIFY_SIGNER="$main_signer" \
  IMAGE_TAG="main-${main_sha}" SIGNER_WORKFLOW="$main_signer" SOURCE_REFS=refs/heads/main
assert_eq "existing: a main build attested by main.yml exits 0" 0 "$code"
assert_eq "existing: a main build attested by main.yml is reused" "digest=$existing_digest" "$written"
existing FAKE_GH_VERIFY_REF=refs/heads/main FAKE_GH_VERIFY_SIGNER=o/drive/.github/workflows/release.yml \
  FAKE_GH_VERIFY_MSG="no matching signer" FAKE_GH_ATTESTATIONS=1 \
  IMAGE_TAG="main-${main_sha}" SIGNER_WORKFLOW="$main_signer" SOURCE_REFS=refs/heads/main
assert_eq "existing: a main build signed by release.yml stops the run" 1 "$code"
existing FAKE_DOCKER_MODE=missing IMAGE_TAG="main-${main_sha}" SIGNER_WORKFLOW="$main_signer" SOURCE_REFS=refs/heads/main
assert_eq "existing: a main tag that does not exist is built" "digest=" "$written"
assert_contains "existing: the message names the main tag" "$out" "drive-api:main-${main_sha}"

# The workflow must not attest a digest it did not build.
workflow="$here/../../.github/workflows/release.yml"
attest_if="$(grep -B2 'actions/attest-build-provenance' "$workflow" | grep -E '^\s+- if:')"
assert_contains "workflow: attestation runs only after this run's own build" "$attest_if" "steps.build.outcome == 'success'"
assert_not_contains "workflow: attestation does not take an existing digest" "$(grep -A3 'actions/attest-build-provenance' "$workflow")" "steps.existing.outputs.digest"

verify() { # env assignments...
  : > "$FAKE_GH_LOG"
  out="$(env PATH="$work/bin:$PATH" REPOSITORY=o/drive COMMIT=cccc VERSION=1.2.3 DEFAULT_BRANCH=main "$@" \
    bash "$here/../verify-image-attestation.sh" "ghcr.io/o/drive-api@$existing_digest" 2>&1)"
  code=$?
  calls="$(cat "$FAKE_GH_LOG")"
}

verify FAKE_GH_VERIFY_REF=refs/tags/v1.2.3
assert_eq "verify: tag ref accepted" 0 "$code"
assert_contains "verify: pins the commit" "$calls" "--source-digest cccc"
assert_contains "verify: pins the signer workflow" "$calls" "--signer-workflow o/drive/.github/workflows/release.yml"
verify FAKE_GH_VERIFY_REF=refs/heads/main
assert_eq "verify: default branch ref accepted" 0 "$code"
verify FAKE_GH_VERIFY_REF=refs/heads/attacker
assert_eq "verify: an attestation from another branch is refused" 1 "$code"
verify FAKE_GH_VERIFY_REF=refs/tags/v9.9.9
assert_eq "verify: an attestation from another version's tag is refused" 1 "$code"

# The main build's own signer and ref list.
verify FAKE_GH_VERIFY_REF=refs/heads/main FAKE_GH_VERIFY_SIGNER="$main_signer" \
  SIGNER_WORKFLOW="$main_signer" SOURCE_REFS=refs/heads/main VERSION= DEFAULT_BRANCH=
assert_eq "verify: a main build signed by main.yml is accepted" 0 "$code"
assert_contains "verify: the main signer is passed to gh" "$calls" "--signer-workflow ${main_signer}"
assert_contains "verify: the main source ref is passed to gh" "$calls" "--source-ref refs/heads/main"
verify FAKE_GH_VERIFY_REF=refs/heads/main FAKE_GH_VERIFY_SIGNER=o/drive/.github/workflows/release.yml \
  SIGNER_WORKFLOW="$main_signer" SOURCE_REFS=refs/heads/main
assert_eq "verify: an attestation from the wrong signer workflow is refused" 1 "$code"
verify FAKE_GH_VERIFY_REF=refs/tags/v1.2.3 FAKE_GH_VERIFY_SIGNER="$main_signer" \
  SIGNER_WORKFLOW="$main_signer" SOURCE_REFS=refs/heads/main
assert_eq "verify: a main attestation made on a tag is refused" 1 "$code"
verify FAKE_GH_VERIFY_REF=refs/heads/attacker FAKE_GH_VERIFY_SIGNER="$main_signer" \
  SIGNER_WORKFLOW="$main_signer" SOURCE_REFS=refs/heads/main
assert_eq "verify: a main attestation made on another branch is refused" 1 "$code"
verify FAKE_GH_VERIFY_REF=refs/heads/main FAKE_GH_VERIFY_SIGNER="$main_signer"
assert_eq "verify: the release default does not accept the main signer" 1 "$code"
verify FAKE_GH_VERIFY_REF=refs/tags/v2.0.0 SOURCE_REFS="refs/tags/v2.0.0 refs/heads/main"
assert_eq "verify: an explicit ref list replaces the default" 0 "$code"
verify VERSION= FAKE_GH_VERIFY_REF=refs/heads/main
assert_eq "verify: the release default needs a version" 1 "$code"

branch() { # env assignments...
  out="$(env PATH="$work/bin:$PATH" SHA=cccc REPO=o/drive DEFAULT_BRANCH=main "$@" bash "$here/../require-default-branch.sh" 2>&1)"
  code=$?
}
branch FAKE_GH_COMPARE=behind
assert_eq "branch: ancestor of main exits 0" 0 "$code"
branch FAKE_GH_COMPARE=identical
assert_eq "branch: tip of main exits 0" 0 "$code"
branch FAKE_GH_COMPARE=ahead
assert_eq "branch: ahead of main exits 1" 1 "$code"
branch FAKE_GH_COMPARE=diverged
assert_eq "branch: diverged from main exits 1" 1 "$code"
assert_contains "branch: says which commit" "$out" "cccc"
branch FAKE_GH_COMPARE=ERROR
assert_eq "branch: a failed call exits 1" 1 "$code"

finish
