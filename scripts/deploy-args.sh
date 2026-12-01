#!/usr/bin/env bash
# Sourced by deploy.yml. Builds the `args` array shared by `what-if` and `create`.
# Needs AZURE_LOCATION, BICEP_PARAMETERS_FILE, IMAGE_OWNER, KEEP_API_TAG, KEEP_MIGRATOR_TAG, RUNNER_TEMP.
# shellcheck disable=SC2034 # read by the sourcing step
args=(
  --location "${AZURE_LOCATION}"
  --template-file infra/main.bicep
  --parameters "@${BICEP_PARAMETERS_FILE}"
  --parameters "imageOwner=${IMAGE_OWNER}" "apiImageTag=${KEEP_API_TAG}" "migratorImageTag=${KEEP_MIGRATOR_TAG}"
)
# Written by the "Write secret parameters" step, and only when set_secrets was ticked.
if [[ -f "${RUNNER_TEMP}/secret-params.json" ]]; then
  args+=(--parameters "@${RUNNER_TEMP}/secret-params.json")
fi
