#!/usr/bin/env bash
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
source "$here/lib.sh"
script="$here/../deploy-migrate-and-roll.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
cp "$here/fake-az" "$work/bin/az"

run() { # statuses [extra env assignments...]; sets $out, $code, $calls
  local statuses="$1"
  shift
  : > "$work/calls.log"
  rm -f "$work/calls.log.count"
  out="$(env PATH="$work/bin:$PATH" FAKE_AZ_LOG="$work/calls.log" FAKE_AZ_JOB_STATUSES="$statuses" \
    RESOURCE_GROUP=rg-drive MIGRATE_JOB_NAME=migrate SWEEP_JOB_NAME=sweep API_APP_NAME=api \
    MIGRATOR_IMAGE=ghcr.io/o/drive-migrator:1.2.3 API_IMAGE=ghcr.io/o/drive-api:1.2.3 \
    LOG_ANALYTICS_WORKSPACE_ID=00000000-0000-0000-0000-000000000000 \
    POLL_INTERVAL_SECONDS=1 MIGRATE_TIMEOUT_SECONDS=3 HEALTH_TIMEOUT_SECONDS=3 \
    LOG_QUERY_ATTEMPTS=1 LOG_QUERY_DELAY_SECONDS=0 \
    "$@" bash "$script" 2>&1)"
  code=$?
  calls="$(cat "$work/calls.log")"
}

run "Running Running Succeeded"
assert_eq "success: exit 0" 0 "$code"
assert_contains "success: migrator image set on the job" "$calls" "containerapp job update --resource-group rg-drive --name migrate --image ghcr.io/o/drive-migrator:1.2.3"
assert_contains "success: sweep moved to the new image" "$calls" "containerapp job update --resource-group rg-drive --name sweep --image ghcr.io/o/drive-migrator:1.2.3"
assert_contains "success: API rolled" "$calls" "containerapp update --resource-group rg-drive --name api --image ghcr.io/o/drive-api:1.2.3"
assert_contains "success: waited for the revision" "$calls" "containerapp revision show"
assert_contains "success: cutover started with its own argument" "$calls" "containerapp job start --resource-group rg-drive --name migrate --args cutover --query name"
starts="$(grep 'containerapp job start' <<< "$calls")"
assert_eq "success: the job is started twice, migrate then cutover" 2 "$(wc -l <<< "$starts" | tr -d ' ')"
assert_not_contains "success: the first start is the plain migrate" "$(head -1 <<< "$starts")" "--args"
roll_line="$(grep -n 'containerapp update' <<< "$calls" | head -1 | cut -d: -f1)"
health_line="$(grep -n 'containerapp revision show' <<< "$calls" | tail -1 | cut -d: -f1)"
cutover_line="$(grep -n -- '--args cutover' <<< "$calls" | head -1 | cut -d: -f1)"
assert_eq "success: the cutover comes after the roll and the health wait" 1 "$(( roll_line < health_line && health_line < cutover_line ? 1 : 0 ))"
assert_contains "success: says it is done" "$out" "deploy: done"

run "Succeeded" REVISION_SUFFIX=d123x1
assert_contains "suffix: forces a new revision" "$calls" "--image ghcr.io/o/drive-api:1.2.3 --revision-suffix d123x1"
run "Succeeded" "REVISION_SUFFIX=Bad Suffix"
assert_eq "suffix: bad value exits 64" 64 "$code"

run "Running Failed" FAKE_AZ_LOG_ROWS=$'2026-01-01T00:00:00Z\tMigration blew up'
assert_eq "failure: exit 1" 1 "$code"
assert_not_contains "failure: API not rolled" "$calls" "containerapp update"
assert_not_contains "failure: sweep not moved" "$calls" "--name sweep"
assert_not_contains "failure: API not inspected" "$calls" "containerapp revision show"
assert_contains "failure: logs queried" "$calls" "monitor log-analytics query"
assert_contains "failure: console table queried" "$calls" "ContainerAppConsoleLogs | where JobName == 'migrate' and ContainerGroupName startswith 'migrate-exec-1'"
assert_contains "failure: system table queried" "$calls" "ContainerAppSystemLogs | where JobName == 'migrate'"
assert_not_contains "failure: no custom-log tables" "$calls" "_CL"
assert_contains "failure: log lines printed" "$out" "Migration blew up"

run "Running" 
assert_eq "timeout: exit 2" 2 "$code"
assert_not_contains "timeout: API not rolled" "$calls" "containerapp update"
assert_not_contains "timeout: sweep not moved" "$calls" "--name sweep"
assert_contains "timeout: says so" "$out" "giving up"

run "Succeeded" FAKE_AZ_REVISION_STATE="Provisioned\tFailed\tNone"
assert_eq "bad revision: exit 1" 1 "$code"
assert_not_contains "bad revision: no cutover" "$calls" "--args cutover"

run "Succeeded" FAKE_AZ_REVISION_STATE="Provisioned\tRunning\tUnhealthy"
assert_eq "never healthy: exit 1 after the timeout" 1 "$code"
assert_not_contains "never healthy: no cutover" "$calls" "--args cutover"

run "Succeeded Failed" FAKE_AZ_LOG_ROWS=$'2026-01-01T00:00:00Z\tCutover refused'
assert_eq "cutover failed: exit 3" 3 "$code"
assert_contains "cutover failed: the API had been rolled" "$calls" "containerapp update --resource-group rg-drive --name api"
assert_contains "cutover failed: logs queried" "$out" "Cutover refused"
assert_contains "cutover failed: says the system keeps working" "$out" "serving on the expanded schema"

run "Succeeded Running"
assert_eq "cutover timed out: exit 3" 3 "$code"
assert_contains "cutover timed out: says so" "$out" "giving up"

run "Failed"
assert_eq "migrate failed: exit 1" 1 "$code"
assert_not_contains "migrate failed: no cutover" "$calls" "--args cutover"

run "Succeeded" "MIGRATE_JOB_NAME=x'; drop"
assert_eq "bad job name: exit 64" 64 "$code"
assert_eq "bad job name: no az calls" "" "$calls"

finish
