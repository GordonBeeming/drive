#!/usr/bin/env bash
# Sourced by deploy.yml. Builds the `args` array shared by `what-if` and `create`.
# Needs AZURE_LOCATION, IMAGE_OWNER, KEEP_API_DIGEST, KEEP_MIGRATOR_DIGEST, RUNNER_TEMP.
# shellcheck disable=SC2034 # read by the sourcing step
args=(
  --location "${AZURE_LOCATION}"
  --template-file infra/main.bicep
  --parameters "@${RUNNER_TEMP}/bicep-params.json"
  --parameters "imageOwner=${IMAGE_OWNER}" "apiImageDigest=${KEEP_API_DIGEST}" "migratorImageDigest=${KEEP_MIGRATOR_DIGEST}"
)
# bicep-params.json is written by the "Write the non-secret parameters" step. secret-params.json exists only
# when set_secrets was ticked on a manual run.
if [[ -f "${RUNNER_TEMP}/secret-params.json" ]]; then
  args+=(--parameters "@${RUNNER_TEMP}/secret-params.json")
fi
