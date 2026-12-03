#!/usr/bin/env bash
# Works out which image digests are installed now, so the Bicep deployment can be told to keep them and
# only the rollout script moves anything. Prints KEEP_API_DIGEST=... and KEEP_MIGRATOR_DIGEST=... lines.
#
# Fails closed. Only a deployment that has never run (no deployment record) may fall back to the new
# digests; any other doubt (a lookup that fails, a name missing from the outputs, an image that is
# not a digest reference) stops the deploy, because substituting the new digest would let Bicep roll the
# API before the migration.
#
# The migrator digest is read from the sweep job, not the migrate job: the rollout script moves the
# migrate job first and the sweep job only after the migration succeeded.
#
# Env: INPUT_ENVIRONMENT, API_DIGEST, MIGRATOR_DIGEST (the new, verified digests)
set -euo pipefail

: "${INPUT_ENVIRONMENT:?INPUT_ENVIRONMENT is required}"
: "${API_DIGEST:?API_DIGEST is required}"
: "${MIGRATOR_DIGEST:?MIGRATOR_DIGEST is required}"

err="$(mktemp)"
trap 'rm -f -- "$err"' EXIT

die() {
  echo "resolve-installed-digests: $*" >&2
  exit 1
}

if ! outputs="$(az deployment sub show --name "drive-${INPUT_ENVIRONMENT}" --query properties.outputs --output json 2> "$err")"; then
  if grep -qE 'DeploymentNotFound|could not be found' "$err"; then
    echo "resolve-installed-digests: no earlier deployment, this is the first one" >&2
    echo "KEEP_API_DIGEST=${API_DIGEST}"
    echo "KEEP_MIGRATOR_DIGEST=${MIGRATOR_DIGEST}"
    exit 0
  fi
  cat "$err" >&2
  die "could not read the previous deployment, refusing to guess what is installed"
fi

rg="$(jq -r '.resourceGroupName.value // empty' <<< "$outputs")"
api="$(jq -r '.apiAppName.value // empty' <<< "$outputs")"
sweep="$(jq -r '.sweepJobName.value // empty' <<< "$outputs")"
[[ -n "$rg" && -n "$api" && -n "$sweep" ]] || die "the previous deployment's outputs lack resourceGroupName, apiAppName or sweepJobName"

digest_of() { # what, image
  if [[ ! "$2" =~ @(sha256:[0-9a-f]{64})$ ]]; then
    die "$1 runs '${2:-<unreadable>}', which is not a digest reference. Pin it once by hand (az containerapp update / az containerapp job update with --image name@sha256:...) and run the deploy again."
  fi
  printf '%s' "${BASH_REMATCH[1]}"
}

image="$(az containerapp show --resource-group "$rg" --name "$api" \
  --query 'properties.template.containers[0].image' --output tsv 2> "$err")" || { cat "$err" >&2; die "could not read the API app $api"; }
api_kept="$(digest_of "the API app" "$image")"

image="$(az containerapp job show --resource-group "$rg" --name "$sweep" \
  --query 'properties.template.containers[0].image' --output tsv 2> "$err")" || { cat "$err" >&2; die "could not read the sweep job $sweep"; }
migrator_kept="$(digest_of "the sweep job" "$image")"

echo "KEEP_API_DIGEST=${api_kept}"
echo "KEEP_MIGRATOR_DIGEST=${migrator_kept}"
