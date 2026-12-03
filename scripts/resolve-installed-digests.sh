#!/usr/bin/env bash
# Works out which image digests are installed now, so the Bicep deployment can be told to keep them and
# only the rollout script moves anything. Prints KEEP_API_DIGEST=... and KEEP_MIGRATOR_DIGEST=... lines.
#
# The resources are looked up by their deterministic names (resource-names.sh), never through the last
# deployment record: a failed deployment has no outputs, and a deleted record must not read as "first
# deployment". "First deployment" means the API app does not exist, and nothing else.
#
# Fails closed. When the API app exists, its image and the sweep job's image must read back as digest
# references, and a lookup that fails for any reason other than "not found" stops the deploy, because
# substituting the new digest would let Bicep roll the API before the migration.
#
# - API app missing: nothing is serving, so the new digests are safe. A sweep job that does exist (an
#   earlier deployment failed part way) still keeps its own digest.
# - API app present, sweep job missing (an earlier deployment failed part way): the sweep job is
#   created by this deployment on the new migrator image, the same as on a first deployment.
#
# The migrator digest is read from the sweep job, not the migrate job: the rollout script moves the
# migrate job first and the sweep job only after the migration succeeded.
#
# Env: RESOURCE_GROUP, API_APP_NAME, SWEEP_JOB_NAME, API_DIGEST, MIGRATOR_DIGEST (the new, verified digests)
set -euo pipefail

: "${RESOURCE_GROUP:?RESOURCE_GROUP is required}"
: "${API_APP_NAME:?API_APP_NAME is required}"
: "${SWEEP_JOB_NAME:?SWEEP_JOB_NAME is required}"
: "${API_DIGEST:?API_DIGEST is required}"
: "${MIGRATOR_DIGEST:?MIGRATOR_DIGEST is required}"

err="$(mktemp)"
trap 'rm -f -- "$err"' EXIT

die() {
  echo "resolve-installed-digests: $*" >&2
  exit 1
}

# Prints the image of a resource, or nothing when it does not exist. Any other failure stops the deploy.
image_of() { # kind (app|job), name
  local image sub=()
  [[ "$1" == job ]] && sub=(job)
  if image="$(az containerapp ${sub[@]+"${sub[@]}"} show --resource-group "$RESOURCE_GROUP" --name "$2" \
    --query 'properties.template.containers[0].image' --output tsv 2> "$err")"; then
    [[ -n "$image" ]] || die "$1 $2 exists but reports no image, refusing to guess what is installed"
    printf '%s' "$image"
    return 0
  fi
  if grep -qE 'ResourceNotFound|ResourceGroupNotFound|could not be found|was not found' "$err"; then
    return 0
  fi
  cat "$err" >&2
  die "could not read the $1 $2, refusing to guess what is installed"
}

digest_of() { # what, image
  if [[ ! "$2" =~ @(sha256:[0-9a-f]{64})$ ]]; then
    die "$1 runs '$2', which is not a digest reference. Pin it once by hand (az containerapp update / az containerapp job update with --image name@sha256:...) and run the deploy again."
  fi
  printf '%s' "${BASH_REMATCH[1]}"
}

api_image="$(image_of app "$API_APP_NAME")"
sweep_image="$(image_of job "$SWEEP_JOB_NAME")"

if [[ -z "$api_image" ]]; then
  echo "resolve-installed-digests: ${API_APP_NAME} does not exist, so this is a first deployment" >&2
  api_kept="$API_DIGEST"
else
  api_kept="$(digest_of "the API app" "$api_image")"
fi

if [[ -z "$sweep_image" ]]; then
  echo "resolve-installed-digests: ${SWEEP_JOB_NAME} does not exist, it will be created on the new migrator image" >&2
  migrator_kept="$MIGRATOR_DIGEST"
else
  migrator_kept="$(digest_of "the sweep job" "$sweep_image")"
fi

echo "KEEP_API_DIGEST=${api_kept}"
echo "KEEP_MIGRATOR_DIGEST=${migrator_kept}"
