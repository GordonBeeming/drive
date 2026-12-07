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
  rm -f "$work"/calls.log.*
  out="$(env PATH="$work/bin:$PATH" FAKE_AZ_LOG="$work/calls.log" FAKE_AZ_JOB_STATUSES="$statuses" \
    RESOURCE_GROUP=rg-drive MIGRATE_JOB_NAME=migrate CUTOVER_JOB_NAME=cutover SWEEP_JOB_NAME=sweep API_APP_NAME=api \
    MIGRATOR_IMAGE=ghcr.io/o/drive-migrator:1.2.3 API_IMAGE=ghcr.io/o/drive-api:1.2.3 \
    LOG_ANALYTICS_WORKSPACE_ID=00000000-0000-0000-0000-000000000000 \
    POLL_INTERVAL_SECONDS=1 MIGRATE_TIMEOUT_SECONDS=3 HEALTH_TIMEOUT_SECONDS=3 \
    LOG_QUERY_ATTEMPTS=1 LOG_QUERY_DELAY_SECONDS=0 \
    "$@" bash "$script" 2>&1)"
  code=$?
  calls="$(cat "$work/calls.log")"
}

# Position of the first call containing a string, so the tests can state the order things happen in.
pos() { grep -n -F -- "$1" <<< "$calls" | head -1 | cut -d: -f1; }
assert_before() { # name first second
  local a b
  a="$(pos "$2")"
  b="$(pos "$3")"
  if [[ -n "$a" && -n "$b" && "$a" -lt "$b" ]]; then pass "$1"; else fail "$1 ('$2' at ${a:-never}, '$3' at ${b:-never})"; fi
}

run "Running Running Succeeded"
assert_eq "success: exit 0" 0 "$code"
assert_contains "success: migrator image set on the job" "$calls" "containerapp job update --resource-group rg-drive --name migrate --image ghcr.io/o/drive-migrator:1.2.3"
assert_contains "success: sweep moved to the new image" "$calls" "containerapp job update --resource-group rg-drive --name sweep --image ghcr.io/o/drive-migrator:1.2.3"
assert_contains "success: API rolled" "$calls" "containerapp update --resource-group rg-drive --name api --image ghcr.io/o/drive-api:1.2.3"
assert_contains "success: waited for the revision" "$calls" "containerapp revision show"
assert_contains "success: cutover job pointed at the new image" "$calls" "containerapp job update --resource-group rg-drive --name cutover --image ghcr.io/o/drive-migrator:1.2.3"
assert_contains "success: cutover job started" "$calls" "containerapp job start --resource-group rg-drive --name cutover"
assert_before "order: migrate runs before the sweep moves" "containerapp job update --resource-group rg-drive --name migrate" "--name sweep"
assert_before "order: sweep moves before the API rolls" "--name sweep" "containerapp update"
assert_before "order: the new revision is healthy before the cutover is touched" "containerapp revision show" "containerapp job update --resource-group rg-drive --name cutover"
assert_before "order: the old revision is gone before the cutover is touched" "containerapp revision list" "containerapp job update --resource-group rg-drive --name cutover"

run "Succeeded" REVISION_SUFFIX=d123x1
assert_contains "suffix: forces a new revision" "$calls" "--image ghcr.io/o/drive-api:1.2.3 --revision-suffix d123x1"
run "Succeeded" "REVISION_SUFFIX=Bad Suffix"
assert_eq "suffix: bad value exits 64" 64 "$code"

run "Running Failed" FAKE_AZ_LOG_ROWS=$'2026-01-01T00:00:00Z\tMigration blew up'
assert_eq "failure: exit 1" 1 "$code"
assert_not_contains "failure: API not rolled" "$calls" "containerapp update"
assert_not_contains "failure: sweep not moved" "$calls" "--name sweep"
assert_not_contains "failure: API not inspected" "$calls" "containerapp revision show"
assert_not_contains "failure: cutover not touched" "$calls" "containerapp job update --resource-group rg-drive --name cutover"
assert_contains "failure: logs queried" "$calls" "monitor log-analytics query"
assert_contains "failure: console table queried" "$calls" "ContainerAppConsoleLogs | where JobName == 'migrate' and ContainerGroupName startswith 'migrate-exec-1'"
assert_contains "failure: system table queried" "$calls" "ContainerAppSystemLogs | where JobName == 'migrate'"
assert_not_contains "failure: no custom-log tables" "$calls" "_CL"
assert_contains "failure: log lines printed" "$out" "Migration blew up"

run "Running" 
assert_eq "timeout: exit 2" 2 "$code"
assert_not_contains "timeout: API not rolled" "$calls" "containerapp update"
assert_not_contains "timeout: sweep not moved" "$calls" "--name sweep"
assert_not_contains "timeout: cutover not touched" "$calls" "containerapp job update --resource-group rg-drive --name cutover"
assert_contains "timeout: says so" "$out" "giving up"

run "Succeeded" FAKE_AZ_REVISION_STATE="Provisioned\tFailed\tNone"
assert_eq "bad revision: exit 1" 1 "$code"
assert_not_contains "bad revision: cutover not touched" "$calls" "containerapp job update --resource-group rg-drive --name cutover"

run "Succeeded" FAKE_AZ_REVISION_STATE="Provisioned\tRunning\tUnhealthy"
assert_eq "never healthy: exit 1 after the timeout" 1 "$code"
assert_not_contains "never healthy: cutover not touched" "$calls" "containerapp job update --resource-group rg-drive --name cutover"

# The cutover is only safe once no old writer is left.
run "Succeeded" FAKE_AZ_OTHER_ACTIVE="api--old\n"
assert_eq "old revision still active: exit 3" 3 "$code"
assert_not_contains "old revision still active: cutover not touched" "$calls" "containerapp job update --resource-group rg-drive --name cutover"
assert_contains "old revision still active: says so" "$out" "old revision(s) still active"

# A failed cutover leaves a working system: the API is rolled, and the failure is reported on its own.
run "Succeeded" FAKE_AZ_CUTOVER_STATUSES="Running Failed" FAKE_AZ_LOG_ROWS=$'2026-01-01T00:00:00Z\tCutover blew up'
assert_eq "cutover failed: exit 3" 3 "$code"
assert_contains "cutover failed: the API was rolled first" "$calls" "containerapp update --resource-group rg-drive --name api"
assert_contains "cutover failed: says the system works" "$out" "serving against the expanded schema"
assert_contains "cutover failed: logs of the cutover job queried" "$calls" "JobName == 'cutover' and ContainerGroupName startswith 'cutover-exec-1'"
assert_contains "cutover failed: log lines printed" "$out" "Cutover blew up"

run "Succeeded" FAKE_AZ_CUTOVER_STATUSES="Running"
assert_eq "cutover timeout: exit 3" 3 "$code"

run "Succeeded" "FAKE_AZ_START_FAILS= cutover "
assert_eq "cutover cannot start: exit 3" 3 "$code"
assert_contains "cutover cannot start: says which step" "$out" "could not start the cutover job"

# An earlier execution that is still running must finish before another migration starts.
run "Succeeded"
assert_contains "idle: both jobs are listed first" "$calls" "containerapp job execution list --resource-group rg-drive --name migrate"
assert_contains "idle: the cutover job is listed too" "$calls" "containerapp job execution list --resource-group rg-drive --name cutover"
assert_before "idle: the list comes before the migrate job is touched" "execution list" "containerapp job update"

run "Succeeded" FAKE_AZ_ACTIVE_MIGRATE="migrate-old-1 migrate-old-1 -"
assert_eq "earlier migration finishes: exit 0" 0 "$code"
assert_contains "earlier migration finishes: waited for it" "$out" "an earlier execution is still running (migrate: migrate-old-1), waiting"
assert_before "earlier migration finishes: the new one starts after the wait" "execution list" "containerapp job start --resource-group rg-drive --name migrate"

run "Succeeded" FAKE_AZ_ACTIVE_CUTOVER="cutover-old-1 -"
assert_eq "earlier cutover finishes: exit 0" 0 "$code"
assert_contains "earlier cutover finishes: waited for it" "$out" "cutover: cutover-old-1"

run "Succeeded" FAKE_AZ_ACTIVE_MIGRATE="migrate-old-1"
assert_eq "earlier migration never finishes: exit 4" 4 "$code"
assert_contains "earlier migration never finishes: says so" "$out" "Nothing was started and the API was not touched"
assert_not_contains "earlier migration never finishes: no job updated" "$calls" "containerapp job update"
assert_not_contains "earlier migration never finishes: no job started" "$calls" "containerapp job start"
assert_not_contains "earlier migration never finishes: API untouched" "$calls" "containerapp update"

run "Succeeded" FAKE_AZ_ACTIVE_CUTOVER="cutover-old-1"
assert_eq "earlier cutover never finishes: exit 4" 4 "$code"
assert_not_contains "earlier cutover never finishes: nothing started" "$calls" "containerapp job start"

run "Succeeded" FAKE_AZ_ACTIVE_MIGRATE=FAIL
assert_eq "list fails: exit 1" 1 "$code"
assert_contains "list fails: says it is not known" "$out" "not known whether one is still running"
assert_not_contains "list fails: nothing started" "$calls" "containerapp job start"
assert_not_contains "list fails: no job updated" "$calls" "containerapp job update"

run "Succeeded" FAKE_AZ_ACTIVE_CUTOVER=FAIL
assert_eq "cutover list fails: exit 1" 1 "$code"
assert_not_contains "cutover list fails: nothing started" "$calls" "containerapp job start"

run "Succeeded" "MIGRATE_JOB_NAME=x'; drop"
assert_eq "bad job name: exit 64" 64 "$code"
assert_eq "bad job name: no az calls" "" "$calls"

finish
