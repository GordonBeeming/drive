#!/usr/bin/env bash
# Sourced by deploy.yml. Builds the `args` array shared by `what-if` and `create`.
# Needs AZURE_LOCATION, BICEP_PARAMETERS_FILE, IMAGE_OWNER, KEEP_API_DIGEST, KEEP_MIGRATOR_DIGEST, RUNNER_TEMP.
# shellcheck disable=SC2034 # read by the sourcing step
args=(
  --location "${AZURE_LOCATION}"
  --template-file infra/main.bicep
  --parameters "@${BICEP_PARAMETERS_FILE}"
  --parameters "imageOwner=${IMAGE_OWNER}" "apiImageDigest=${KEEP_API_DIGEST}" "migratorImageDigest=${KEEP_MIGRATOR_DIGEST}"
)
# Written by the "Write secret parameters" step, and only when set_secrets was ticked.
if [[ -f "${RUNNER_TEMP}/secret-params.json" ]]; then
  args+=(--parameters "@${RUNNER_TEMP}/secret-params.json")
fi
