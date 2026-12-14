#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
# shellcheck disable=SC2016 # Bicep interpolations are matched literally
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
script="$here/../resource-names.sh"
infra="$here/../../infra"

out="$(bash "$script" dev 2>&1)"
assert_eq "names: exit 0" 0 $?
assert_contains "names: resource group" "$out" "RESOURCE_GROUP=rg-drive-dev"
assert_contains "names: api app" "$out" "API_APP_NAME=ca-drive-api-dev"
assert_contains "names: grant job" "$out" "GRANT_JOB_NAME=job-drive-grant-dev"
assert_contains "names: migrate job" "$out" "MIGRATE_JOB_NAME=job-drive-migrate-dev"
assert_contains "names: cutover job" "$out" "CUTOVER_JOB_NAME=job-drive-cutover-dev"
assert_contains "names: sweep job" "$out" "SWEEP_JOB_NAME=job-drive-sweep-dev"
assert_contains "names: workspace" "$out" "LOG_ANALYTICS_WORKSPACE_NAME=log-drive-dev"

for bad in "" D prod-1 toolongname1 "a b" 'x;y' "dev'"; do
  bash "$script" "$bad" > /dev/null 2>&1
  assert_eq "names: rejects '$bad'" 64 $?
done

# The script is the only copy of the naming rule outside Bicep, so each pattern has to appear in the
# template that creates the resource. A rename in Bicep fails here instead of at the next deploy.
check_template() { # file pattern what
  if grep -qF -- "name: '$2'" "$infra/$1"; then pass "template: $3 is named '$2' in $1"; else fail "template: $3 is not named '$2' in $1"; fi
}
check_template main.bicep 'rg-drive-${environmentName}' "the resource group"
check_template modules/api-app.bicep 'ca-drive-api-${environmentName}' "the API app"
check_template modules/jobs.bicep 'job-drive-grant-${environmentName}' "the grant job"
check_template modules/jobs.bicep 'job-drive-migrate-${environmentName}' "the migrate job"
check_template modules/jobs.bicep 'job-drive-cutover-${environmentName}' "the cutover job"
check_template modules/jobs.bicep 'job-drive-sweep-${environmentName}' "the sweep job"
check_template modules/monitoring.bicep 'log-drive-${environmentName}' "the workspace"

finish
