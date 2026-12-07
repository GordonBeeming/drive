#!/usr/bin/env bash
# Verifies that an image digest carries a provenance attestation signed by one of this repository's
# workflows, built from one given commit, on a ref that workflow can legitimately run from.
#
# By default that is the release workflow, which runs from the tag (pushed release) or from the default
# branch (dispatched release), so the attestation's source ref must be one of those two. The main build
# passes its own signer and the default branch only. A tag on a commit that edited the workflow, or a run
# of the workflow from any other branch, fails even when the signature is valid.
#
# usage: verify-image-attestation.sh <registry/name@sha256:digest>
# Env:   REPOSITORY (owner/name), COMMIT, GH_TOKEN
#        SIGNER_WORKFLOW  workflow that must have signed it (default: release.yml of REPOSITORY)
#        SOURCE_REFS      space separated refs the signing run may have used (default: refs/tags/v$VERSION
#                         and refs/heads/$DEFAULT_BRANCH; VERSION and DEFAULT_BRANCH are only required
#                         when SOURCE_REFS is not set)
# Exit:  0 verified, 1 not verified (the output of each attempt is printed)
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <registry/name@sha256:digest>" >&2
  exit 64
fi
: "${REPOSITORY:?REPOSITORY is required}"
: "${COMMIT:?COMMIT is required}"

signer_workflow="${SIGNER_WORKFLOW:-${REPOSITORY}/.github/workflows/release.yml}"
source_refs="${SOURCE_REFS:-}"
if [[ -z "$source_refs" ]]; then
  : "${VERSION:?VERSION is required when SOURCE_REFS is not set}"
  : "${DEFAULT_BRANCH:?DEFAULT_BRANCH is required when SOURCE_REFS is not set}"
  source_refs="refs/tags/v${VERSION} refs/heads/${DEFAULT_BRANCH}"
fi

read -r -a refs <<< "$source_refs"
for ref in "${refs[@]}"; do
  if out="$(gh attestation verify "oci://$1" --repo "$REPOSITORY" \
    --signer-workflow "$signer_workflow" \
    --source-digest "$COMMIT" --source-ref "$ref" 2>&1)"; then
    echo "verify-image-attestation: $1 was built from ${COMMIT} on ${ref} by ${signer_workflow}"
    exit 0
  fi
  printf 'verify-image-attestation: not verified for %s:\n%s\n' "$ref" "$out" >&2
done
exit 1
