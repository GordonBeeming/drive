#!/usr/bin/env bash
# Decides what a release rerun may do with an image that already sits at the version tag.
#
# Prints one word and exits:
#   attested  exit 0  provenance signed by this repository's release workflow names this commit; reuse as is.
#   repair    exit 0  no provenance exists for the image, and the image itself says this build made it for this
#                     commit and version (labels written at push time); attesting it records what already happened.
#   refuse    exit 1  anything else: provenance exists but names another commit, or there is none and the image does
#                     not vouch for this commit. Attesting would certify a digest nobody verified, so it never happens.
#
# Environment: IMAGE (registry/name), DIGEST (sha256:...), REPOSITORY (owner/repo), SHA (the release commit), VERSION.
set -euo pipefail

: "${IMAGE:?IMAGE is required}"
: "${DIGEST:?DIGEST is required}"
: "${REPOSITORY:?REPOSITORY is required}"
: "${SHA:?SHA is required}"
: "${VERSION:?VERSION is required}"

signer="${REPOSITORY}/.github/workflows/release.yml"
subject="oci://${IMAGE}@${DIGEST}"

if gh attestation verify "$subject" --repo "$REPOSITORY" --signer-workflow "$signer" --source-digest "$SHA" > /dev/null 2>&1; then
  echo attested
  exit 0
fi

# Distinguishes "an attestation exists and names something else" from "there is none": the first is never repaired.
if gh attestation verify "$subject" --repo "$REPOSITORY" --signer-workflow "$signer" > /dev/null 2>&1; then
  echo "existing-image-state: ${subject} is attested for a different commit than ${SHA}; refusing to attest it again." >&2
  echo refuse
  exit 1
fi

labels="$(docker buildx imagetools inspect "${IMAGE}@${DIGEST}" --format '{{json .Image}}' 2> /dev/null \
  | jq -r '[.config.Labels["org.opencontainers.image.revision"] // "", .config.Labels["org.opencontainers.image.version"] // ""] | @tsv' 2> /dev/null)" || labels=""
revision="${labels%%$'\t'*}"
version="${labels#*$'\t'}"
if [[ -n "$labels" && "$revision" == "$SHA" && "$version" == "$VERSION" ]]; then
  echo "existing-image-state: no attestation for ${subject}; its labels name commit ${SHA} and version ${VERSION}, so it will be attested." >&2
  echo repair
  exit 0
fi

echo "existing-image-state: no attestation for ${subject} and the image does not say it was built from ${SHA} as ${VERSION} (revision '${revision}', version '${version}'); refusing." >&2
echo refuse
exit 1
