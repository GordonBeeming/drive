#!/usr/bin/env bash
# Creates the database users, migrates the database in two stages around the API roll, and rolls the API
# only in between.
#
#   0. grant: makes the API and ops identities database users with their roles. It runs as the SQL
#      server's admin identity and nothing else does. A failed grant stops here, before any migration.
#   1. migrate: the stage that is safe while the old API still runs (expand and backfill).
#   2. Move the sweep job, roll the API, wait until the new revision is healthy and the old one is gone.
#   3. cutover: the stage that is only safe once no old writer is left.
#
# The grant and migrate jobs run inside the VNet, so the runner never touches SQL: every call here is an ARM
# call. The API is never touched unless the migrate execution ends in Succeeded. A failed cutover
# leaves a working system (the new API serves against the expanded schema) and is reported on its own.
#
# The images are digest references (name@sha256:...), never tags.
#
# Nothing is started while an earlier execution of the grant, migrate or cutover job is still running: a run that
# gave up on a timeout leaves its execution going, and the next run, once the concurrency group is free,
# would otherwise start a second migration beside it. The script waits up to MIGRATE_TIMEOUT_SECONDS for
# those to end.
#
# Exit codes: 0 done, 1 migration failed, API unhealthy, or the running executions could not be listed,
#             2 migration timed out, 3 cutover failed or timed out (the API is already rolled and serving),
#             4 an earlier execution was still running after the wait (nothing was started or changed),
#             5 the grant failed (nothing after it was started; the migration and the API were not touched),
#             6 the grant timed out (its execution is left running; nothing after it was started),
#             64 bad usage.
set -euo pipefail

: "${RESOURCE_GROUP:?RESOURCE_GROUP is required}"
: "${GRANT_JOB_NAME:?GRANT_JOB_NAME is required}"
: "${MIGRATE_JOB_NAME:?MIGRATE_JOB_NAME is required}"
: "${CUTOVER_JOB_NAME:?CUTOVER_JOB_NAME is required}"
: "${SWEEP_JOB_NAME:?SWEEP_JOB_NAME is required}"
: "${API_APP_NAME:?API_APP_NAME is required}"
: "${MIGRATOR_IMAGE:?MIGRATOR_IMAGE is required}"
: "${API_IMAGE:?API_IMAGE is required}"
LOG_ANALYTICS_WORKSPACE_ID="${LOG_ANALYTICS_WORKSPACE_ID:-}"
# A new revision suffix forces a new revision even when the image is unchanged. That matters on the first
# deployment, where Bicep already created the API on this image before the schema existed.
REVISION_SUFFIX="${REVISION_SUFFIX:-}"
MIGRATE_TIMEOUT_SECONDS="${MIGRATE_TIMEOUT_SECONDS:-900}"
HEALTH_TIMEOUT_SECONDS="${HEALTH_TIMEOUT_SECONDS:-600}"
POLL_INTERVAL_SECONDS="${POLL_INTERVAL_SECONDS:-10}"
LOG_QUERY_ATTEMPTS="${LOG_QUERY_ATTEMPTS:-4}"
LOG_QUERY_DELAY_SECONDS="${LOG_QUERY_DELAY_SECONDS:-30}"

# These names end up inside a KQL string, so refuse anything that isn't a plain resource name.
name_pattern='^[A-Za-z0-9][A-Za-z0-9._-]*$'
for pair in "RESOURCE_GROUP=$RESOURCE_GROUP" "GRANT_JOB_NAME=$GRANT_JOB_NAME" "MIGRATE_JOB_NAME=$MIGRATE_JOB_NAME" "CUTOVER_JOB_NAME=$CUTOVER_JOB_NAME" "SWEEP_JOB_NAME=$SWEEP_JOB_NAME" "API_APP_NAME=$API_APP_NAME"; do
  if [[ ! "${pair#*=}" =~ $name_pattern ]]; then
    echo "deploy: ${pair%%=*} is not a plain resource name" >&2
    exit 64
  fi
done
if [[ -n "$REVISION_SUFFIX" && ! "$REVISION_SUFFIX" =~ ^[a-z0-9][a-z0-9-]{0,19}$ ]]; then
  echo "deploy: REVISION_SUFFIX must be 1-20 lowercase letters, digits or dashes" >&2
  exit 64
fi
if [[ -n "$LOG_ANALYTICS_WORKSPACE_ID" && ! "$LOG_ANALYTICS_WORKSPACE_ID" =~ ^[0-9a-fA-F-]{36}$ ]]; then
  echo "deploy: LOG_ANALYTICS_WORKSPACE_ID must be the workspace customer id (a GUID)" >&2
  exit 64
fi

summary() {
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
    printf '%s\n' "$*" >> "$GITHUB_STEP_SUMMARY"
  fi
}

print_job_logs() {
  local job="$1" execution="$2"
  if [[ -z "$LOG_ANALYTICS_WORKSPACE_ID" ]]; then
    echo "deploy: LOG_ANALYTICS_WORKSPACE_ID is not set, cannot fetch the job logs" >&2
    return 0
  fi

  local console_query system_query attempt rows
  # The environment sends logs through a diagnostic setting, so the tables are ContainerAppConsoleLogs
  # and ContainerAppSystemLogs. Job pods are named after their execution, so ContainerGroupName (console)
  # and ReplicaName (system) start with it. System events that name no replica are kept for the job.
  console_query="ContainerAppConsoleLogs | where JobName == '${job}' and ContainerGroupName startswith '${execution}' | order by TimeGenerated asc | project TimeGenerated, Log"
  system_query="ContainerAppSystemLogs | where JobName == '${job}' and (ReplicaName startswith '${execution}' or isempty(ReplicaName)) | order by TimeGenerated desc | take 50 | order by TimeGenerated asc | project TimeGenerated, Reason, Log"

  # Ingestion into Log Analytics trails the container by a minute or more, so an empty result is retried.
  for ((attempt = 1; attempt <= LOG_QUERY_ATTEMPTS; attempt++)); do
    rows="$(az monitor log-analytics query --workspace "$LOG_ANALYTICS_WORKSPACE_ID" \
      --analytics-query "$console_query" --query '[].[TimeGenerated, Log]' -o tsv 2>&1)" || rows=""
    if [[ -n "$rows" ]]; then
      echo "::group::${job} console logs"
      printf '%s\n' "$rows"
      echo "::endgroup::"
      summary $'\n```\n'"$rows"$'\n```'
      break
    fi
    if ((attempt < LOG_QUERY_ATTEMPTS)); then
      echo "deploy: no console log rows yet (attempt $attempt/$LOG_QUERY_ATTEMPTS), waiting ${LOG_QUERY_DELAY_SECONDS}s"
      sleep "$LOG_QUERY_DELAY_SECONDS"
    else
      echo "deploy: no console log rows found for execution $execution" >&2
    fi
  done

  rows="$(az monitor log-analytics query --workspace "$LOG_ANALYTICS_WORKSPACE_ID" \
    --analytics-query "$system_query" --query '[].[TimeGenerated, Reason, Log]' -o tsv 2>&1)" || rows=""
  if [[ -n "$rows" ]]; then
    echo "::group::${job} system logs"
    printf '%s\n' "$rows"
    echo "::endgroup::"
  fi
}

# Points a job at the migrator image, starts it, and waits for the execution to end.
# Returns 0 when it succeeded, 1 when it ended any other way, 2 when it did not end in time.
# The execution name is left in $execution.
run_job() { # job name, label
  local job="$1" label="$2" status deadline
  execution=""
  last_status=""
  # This runs inside `|| rc=$?`, where set -e is off, so every call is checked by hand.
  echo "deploy: pointing job $job at $MIGRATOR_IMAGE"
  if ! az containerapp job update \
    --resource-group "$RESOURCE_GROUP" --name "$job" \
    --image "$MIGRATOR_IMAGE" --only-show-errors --output none; then
    last_status="could not update the $label job"
    return 1
  fi

  if ! execution="$(az containerapp job start \
    --resource-group "$RESOURCE_GROUP" --name "$job" \
    --query name --output tsv)"; then
    execution=""
    last_status="could not start the $label job"
    return 1
  fi
  if [[ -z "$execution" ]]; then
    echo "deploy: the $label job start returned no execution name" >&2
    return 1
  fi
  echo "deploy: started $label execution $execution"

  deadline=$((SECONDS + MIGRATE_TIMEOUT_SECONDS))
  while :; do
    if ! status="$(az containerapp job execution show \
      --resource-group "$RESOURCE_GROUP" --name "$job" \
      --job-execution-name "$execution" \
      --query properties.status --output tsv)"; then
      last_status="could not read the $label execution"
      return 1
    fi
    echo "deploy: $label execution $execution is $status"

    case "$status" in
      Succeeded) return 0 ;;
      Failed | Stopped | Degraded | Cancelled)
        last_status="$status"
        return 1
        ;;
    esac

    if ((SECONDS >= deadline)); then
      last_status="$status"
      return 2
    fi
    sleep "$POLL_INTERVAL_SECONDS"
  done
}

# Prints the names of executions of a job that have not reached an end state. A failed list is an error,
# never "none running": the answer decides whether a second migration may start.
running_executions() { # job -> names on stdout
  az containerapp job execution list \
    --resource-group "$RESOURCE_GROUP" --name "$1" \
    --query "[?!contains(['Succeeded','Failed','Stopped','Degraded','Cancelled'], properties.status)].name" \
    --output tsv
}

deadline=$((SECONDS + MIGRATE_TIMEOUT_SECONDS))
while :; do
  busy=""
  for job in "$GRANT_JOB_NAME" "$MIGRATE_JOB_NAME" "$CUTOVER_JOB_NAME"; do
    if ! names="$(running_executions "$job")"; then
      echo "deploy: could not list the executions of $job, so it is not known whether one is still running. Nothing was started." >&2
      summary "Could not list the executions of \`$job\`. Nothing was started and the API was not touched."
      exit 1
    fi
    [[ -z "$names" ]] || busy+="${busy:+ }$job: ${names//$'\n'/, }"
  done
  [[ -z "$busy" ]] && break
  echo "deploy: an earlier execution is still running (${busy}), waiting"
  if ((SECONDS >= deadline)); then
    echo "deploy: still running after ${MIGRATE_TIMEOUT_SECONDS}s (${busy}). Nothing was started and the API was not touched; run the deployment again once it has ended." >&2
    summary "An earlier execution was still running after ${MIGRATE_TIMEOUT_SECONDS}s (${busy}). Nothing was started and the API was not touched."
    exit 4
  fi
  sleep "$POLL_INTERVAL_SECONDS"
done

execution=""
last_status=""
rc=0
run_job "$GRANT_JOB_NAME" grant || rc=$?
case "$rc" in
  0) ;;
  1)
    echo "deploy: grant ended as ${last_status:-failed}, nothing after it will run" >&2
    summary "Grant execution \`${execution:-none}\` ended as **${last_status:-failed}**. The migration and the API were not touched."
    [[ -z "$execution" ]] || print_job_logs "$GRANT_JOB_NAME" "$execution"
    exit 5
    ;;
  *)
    echo "deploy: grant still $last_status after ${MIGRATE_TIMEOUT_SECONDS}s, giving up. Nothing after it will run." >&2
    echo "deploy: execution $execution is left running; check it before deploying again." >&2
    summary "Grant execution \`$execution\` timed out (last status **$last_status**). The migration and the API were not touched."
    exit 6
    ;;
esac
summary "Grant execution \`$execution\` succeeded."

execution=""
last_status=""
rc=0
run_job "$MIGRATE_JOB_NAME" migration || rc=$?
case "$rc" in
  0) ;;
  1)
    echo "deploy: migration ended as ${last_status:-failed}, the API will not be rolled" >&2
    summary "Migration execution \`$execution\` ended as **${last_status:-failed}**. The API was not rolled."
    [[ -z "$execution" ]] || print_job_logs "$MIGRATE_JOB_NAME" "$execution"
    exit 1
    ;;
  *)
    echo "deploy: migration still $last_status after ${MIGRATE_TIMEOUT_SECONDS}s, giving up. The API will not be rolled." >&2
    echo "deploy: execution $execution is left running; check it before deploying again." >&2
    summary "Migration execution \`$execution\` timed out (last status **$last_status**). The API was not rolled."
    exit 2
    ;;
esac

summary "Migration execution \`$execution\` succeeded."

# The nightly sweep runs the same image and must not keep running old retention code against the
# migrated schema. It moves only here, after success; the next Bicep run is given this job's image
# (not the migrate job's) as the one to keep, so a failed migration never drags the sweep forward.
echo "deploy: pointing sweep job $SWEEP_JOB_NAME at $MIGRATOR_IMAGE"
az containerapp job update \
  --resource-group "$RESOURCE_GROUP" --name "$SWEEP_JOB_NAME" \
  --image "$MIGRATOR_IMAGE" --only-show-errors --output none

echo "deploy: rolling $API_APP_NAME to $API_IMAGE"
suffix_args=()
if [[ -n "$REVISION_SUFFIX" ]]; then
  suffix_args=(--revision-suffix "$REVISION_SUFFIX")
fi
az containerapp update \
  --resource-group "$RESOURCE_GROUP" --name "$API_APP_NAME" \
  --image "$API_IMAGE" ${suffix_args[@]+"${suffix_args[@]}"} --only-show-errors --output none

revision="$(az containerapp show \
  --resource-group "$RESOURCE_GROUP" --name "$API_APP_NAME" \
  --query properties.latestRevisionName --output tsv)"
if [[ -z "$revision" ]]; then
  echo "deploy: could not read the latest revision of $API_APP_NAME" >&2
  exit 1
fi

deadline=$((SECONDS + HEALTH_TIMEOUT_SECONDS))
while :; do
  # az prints a flat list as one value per line in tsv, so the three states are joined into one line here.
  state="$(az containerapp revision show \
    --resource-group "$RESOURCE_GROUP" --name "$API_APP_NAME" --revision "$revision" \
    --query '[properties.provisioningState, properties.runningState, properties.healthState]' --output tsv \
    | tr '\t\n' '  ' | sed -e 's/  */ /g' -e 's/^ //' -e 's/ $//')"
  echo "deploy: revision $revision (provisioning running health): $state"

  case "$state" in
    "Provisioned Running Healthy")
      summary "API revision \`$revision\` is healthy on \`$API_IMAGE\`."
      break
      ;;
    Failed* | *" Failed "*)
      # Unhealthy is not terminal: probes report it while the container is still starting, so only the timeout ends that case.
      # Single-revision mode keeps the previous revision serving until the new one is ready.
      echo "deploy: revision $revision did not come up ($state)" >&2
      summary "API revision \`$revision\` failed ($state). The previous revision keeps serving."
      exit 1
      ;;
  esac

  if ((SECONDS >= deadline)); then
    echo "deploy: revision $revision not healthy after ${HEALTH_TIMEOUT_SECONDS}s ($state)" >&2
    summary "API revision \`$revision\` was not healthy after ${HEALTH_TIMEOUT_SECONDS}s."
    exit 1
  fi
  sleep "$POLL_INTERVAL_SECONDS"
done

# Single-revision mode keeps the old revision serving until the new one is ready and then deactivates
# it. The cutover must not run while an old writer can still be active, so wait for that to finish.
deadline=$((SECONDS + HEALTH_TIMEOUT_SECONDS))
while :; do
  others="$(az containerapp revision list \
    --resource-group "$RESOURCE_GROUP" --name "$API_APP_NAME" \
    --query "[?properties.active && name != '$revision'].name" --output tsv)"
  if [[ -z "$others" ]]; then
    break
  fi
  echo "deploy: waiting for the old revision(s) to stop: ${others//$'\n'/ }"
  if ((SECONDS >= deadline)); then
    echo "deploy: old revision(s) still active after ${HEALTH_TIMEOUT_SECONDS}s; not running the cutover" >&2
    summary "The old API revision was still active after ${HEALTH_TIMEOUT_SECONDS}s, so the cutover did not run. The new revision is serving; run the cutover job by hand once the old one has stopped."
    exit 3
  fi
  sleep "$POLL_INTERVAL_SECONDS"
done

rc=0
run_job "$CUTOVER_JOB_NAME" cutover || rc=$?
if [[ "$rc" -ne 0 ]]; then
  echo "deploy: the cutover did not complete (${last_status:-no status}). The new API is serving against the expanded schema; run the cutover job again after fixing the cause." >&2
  summary "Cutover execution \`${execution:-none}\` did not complete (**${last_status:-no status}**). The new API revision is serving and the system works; the cutover can be run again."
  [[ -z "$execution" ]] || print_job_logs "$CUTOVER_JOB_NAME" "$execution"
  exit 3
fi
summary "Cutover execution \`$execution\` succeeded."
echo "deploy: done"
