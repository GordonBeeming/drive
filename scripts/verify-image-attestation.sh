#!/usr/bin/env bash
# Verifies that an image digest carries a provenance attestation signed by this repository's release
# workflow, built from one given commit, on a ref the release can legitimately run from.
#
# The release runs from the tag (pushed release) or from the default branch (dispatched release), so
# the attestation's source ref must be one of those two. A tag on a commit that edited the workflow,
# or a run of the workflow from any other branch, therefore fails even when the signature is valid.
#
# usage: verify-image-attestation.sh <registry/name@sha256:digest>
# Env:   REPOSITORY (owner/name), COMMIT, VERSION, DEFAULT_BRANCH, GH_TOKEN
# Exit:  0 verified, 1 not verified (the output of each attempt is printed)
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <registry/name@sha256:digest>" >&2
  exit 64
fi
: "${REPOSITORY:?REPOSITORY is required}"
: "${COMMIT:?COMMIT is required}"
: "${VERSION:?VERSION is required}"
: "${DEFAULT_BRANCH:?DEFAULT_BRANCH is required}"

for ref in "refs/tags/v${VERSION}" "refs/heads/${DEFAULT_BRANCH}"; do
  if out="$(gh attestation verify "oci://$1" --repo "$REPOSITORY" \
    --signer-workflow "${REPOSITORY}/.github/workflows/release.yml" \
    --source-digest "$COMMIT" --source-ref "$ref" 2>&1)"; then
    echo "verify-image-attestation: $1 was built from ${COMMIT} on ${ref}"
    exit 0
  fi
  printf 'verify-image-attestation: not verified for %s:\n%s\n' "$ref" "$out" >&2
done
exit 1
