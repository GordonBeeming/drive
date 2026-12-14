#!/usr/bin/env bash
# Prints the names of the resources the deploy scripts act on, as NAME=value lines for $GITHUB_ENV.
#
# The names are a function of the environment name alone, so they never need reading back from an
# earlier deployment: a deployment that failed leaves no outputs to read, and deleting its record must
# not change what the scripts think exists. This file is the one copy of the rule outside Bicep, and
# scripts/tests/resource-names.test.sh fails when a pattern here stops matching the template.
#
#   rg-drive-<env>                  infra/main.bicep
#   ca-drive-api-<env>              infra/modules/api-app.bicep
#   job-drive-grant-<env>           infra/modules/jobs.bicep
#   job-drive-migrate-<env>         infra/modules/jobs.bicep
#   job-drive-cutover-<env>         infra/modules/jobs.bicep
#   job-drive-sweep-<env>           infra/modules/jobs.bicep
#   log-drive-<env>                 infra/modules/monitoring.bicep
#
# usage: resource-names.sh <environmentName>   (the value of the Bicep parameter, 2 to 8 lowercase letters or digits)
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <environmentName>" >&2
  exit 64
fi
env_name="$1"
if [[ ! "$env_name" =~ ^[a-z0-9]{2,8}$ ]]; then
  echo "resource-names: environmentName must be 2 to 8 lowercase letters or digits, got '${env_name}'" >&2
  exit 64
fi

echo "RESOURCE_GROUP=rg-drive-${env_name}"
echo "API_APP_NAME=ca-drive-api-${env_name}"
echo "GRANT_JOB_NAME=job-drive-grant-${env_name}"
echo "MIGRATE_JOB_NAME=job-drive-migrate-${env_name}"
echo "CUTOVER_JOB_NAME=job-drive-cutover-${env_name}"
echo "SWEEP_JOB_NAME=job-drive-sweep-${env_name}"
echo "LOG_ANALYTICS_WORKSPACE_NAME=log-drive-${env_name}"
