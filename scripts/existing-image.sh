#!/usr/bin/env bash
# Decides whether the release may reuse an image that already carries this version's tag, and writes
# `digest=<sha256:...>` (reuse it) or `digest=` (build one) to $GITHUB_OUTPUT.
#
# This run only ever attests bytes it built itself. An existing image is reused only when it already
# verifies for this commit. When the tag holds an image with no attestation at all (a push that failed
# before attesting, or someone pushed the tag), the answer is to build: the new build overwrites the
# tag with this run's bytes, and the old digest can never have been deployed because deploy needs the
# attestation. When attestations exist but do not match this commit, or the lookup itself fails, the
# run stops: it can not tell a repairable gap from a foreign image, so a new version is needed.
#
# The tag is IMAGE_TAG, or VERSION when that is not set. SIGNER_WORKFLOW and SOURCE_REFS, when set, reach
# verify-image-attestation.sh, so the main build checks its own signer rather than the release's.
#
# Env: REGISTRY_IMAGE, REPOSITORY, COMMIT, GH_TOKEN, IMAGE_TAG or VERSION; with VERSION also DEFAULT_BRANCH
#      unless SOURCE_REFS is set
set -euo pipefail

: "${REGISTRY_IMAGE:?REGISTRY_IMAGE is required}"
: "${REPOSITORY:?REPOSITORY is required}"
: "${COMMIT:?COMMIT is required}"
tag="${IMAGE_TAG:-${VERSION:?IMAGE_TAG or VERSION is required}}"
export REPOSITORY COMMIT
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="${GITHUB_OUTPUT:-/dev/stdout}"
err="$(mktemp)"
trap 'rm -f -- "$err"' EXIT

rc=0
digest="$("$here/image-digest.sh" "${REGISTRY_IMAGE}:${tag}")" || rc=$?
case "$rc" in
  0) ;;
  3)
    echo "existing-image: ${REGISTRY_IMAGE}:${tag} does not exist, it will be built"
    echo "digest=" >> "$out"
    exit 0
    ;;
  *) exit 1 ;;
esac

echo "existing-image: ${REGISTRY_IMAGE}:${tag} is at ${digest}"
if "$here/verify-image-attestation.sh" "${REGISTRY_IMAGE}@${digest}"; then
  echo "digest=${digest}" >> "$out"
  exit 0
fi

# Verification failed. Only an explicit "this digest has no attestations" lets the run rebuild.
if ! count="$(gh api "repos/${REPOSITORY}/attestations/${digest}" --jq '.attestations | length' 2> "$err")"; then
  if grep -q 'HTTP 404' "$err"; then
    count=0
  else
    cat "$err" >&2
    echo "existing-image: could not list the attestations of ${digest}; not touching ${tag}" >&2
    exit 1
  fi
fi
if [[ ! "$count" =~ ^[0-9]+$ ]]; then
  echo "existing-image: unexpected attestation count '${count}' for ${digest}" >&2
  exit 1
fi
if [[ "$count" -ne 0 ]]; then
  echo "existing-image: ${digest} has ${count} attestation(s), none for ${COMMIT} from this workflow. Cut a new version instead of re-releasing this one." >&2
  exit 1
fi

echo "existing-image: ${digest} has no attestation, so it was never deployable; this run builds and overwrites ${tag}"
echo "digest=" >> "$out"
