#!/usr/bin/env bash
# Runs the database migration job to completion, rolls the API to the new image, and only once that revision is
# serving and healthy runs the cutover step.
#
# The schema change is staged so the API revision still serving while the job runs keeps working: the job's
# `migrate` verb only adds and fills; the `cutover` verb, started afterwards with an argument override, makes the new
# name key unique and drops the old index, and refuses while an old writer is still creating nodes.
#
# The migrate job runs inside the VNet, so the runner never touches SQL: every call here is an ARM
# call. The API is never touched unless the migrate execution ends in Succeeded.
#
# The images are digest references (name@sha256:...), never tags.
#
# Exit codes: 0 rolled and cut over, 1 migration failed or API unhealthy, 2 timed out, 3 the cutover failed or timed out
# (the API is serving and the schema is expanded, which every revision can use; run the cutover again), 64 bad usage.
set -euo pipefail

: "${RESOURCE_GROUP:?RESOURCE_GROUP is required}"
: "${MIGRATE_JOB_NAME:?MIGRATE_JOB_NAME is required}"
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
for pair in "RESOURCE_GROUP=$RESOURCE_GROUP" "MIGRATE_JOB_NAME=$MIGRATE_JOB_NAME" "SWEEP_JOB_NAME=$SWEEP_JOB_NAME" "API_APP_NAME=$API_APP_NAME"; do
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
  local execution="$1"
  if [[ -z "$LOG_ANALYTICS_WORKSPACE_ID" ]]; then
    echo "deploy: LOG_ANALYTICS_WORKSPACE_ID is not set, cannot fetch the job logs" >&2
    return 0
  fi

  local console_query system_query attempt rows
  # The environment sends logs through a diagnostic setting, so the tables are ContainerAppConsoleLogs
  # and ContainerAppSystemLogs. Job pods are named after their execution, so ContainerGroupName (console)
  # and ReplicaName (system) start with it. System events that name no replica are kept for the job.
  console_query="ContainerAppConsoleLogs | where JobName == '${MIGRATE_JOB_NAME}' and ContainerGroupName startswith '${execution}' | order by TimeGenerated asc | project TimeGenerated, Log"
  system_query="ContainerAppSystemLogs | where JobName == '${MIGRATE_JOB_NAME}' and (ReplicaName startswith '${execution}' or isempty(ReplicaName)) | order by TimeGenerated desc | take 50 | order by TimeGenerated asc | project TimeGenerated, Reason, Log"

  # Ingestion into Log Analytics trails the container by a minute or more, so an empty result is retried.
  for ((attempt = 1; attempt <= LOG_QUERY_ATTEMPTS; attempt++)); do
    rows="$(az monitor log-analytics query --workspace "$LOG_ANALYTICS_WORKSPACE_ID" \
      --analytics-query "$console_query" --query '[].[TimeGenerated, Log]' -o tsv 2>&1)" || rows=""
    if [[ -n "$rows" ]]; then
      echo "::group::migrate job console logs"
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
    echo "::group::migrate job system logs"
    printf '%s\n' "$rows"
    echo "::endgroup::"
  fi
}

# Starts the job (with the given container arguments, if any) and waits for the execution to end.
# Sets $execution; returns 0 on Succeeded, 1 on a failed end state, 2 on a timeout.
run_job_execution() {
  local label="$1"
  shift
  local start_args=("$@")
  execution="$(az containerapp job start \
    --resource-group "$RESOURCE_GROUP" --name "$MIGRATE_JOB_NAME" \
    ${start_args[@]+"${start_args[@]}"} \
    --query name --output tsv)"
  if [[ -z "$execution" ]]; then
    echo "deploy: the $label job start returned no execution name" >&2
    return 1
  fi
  echo "deploy: started $label execution $execution"

  local status="" deadline=$((SECONDS + MIGRATE_TIMEOUT_SECONDS))
  while :; do
    status="$(az containerapp job execution show \
      --resource-group "$RESOURCE_GROUP" --name "$MIGRATE_JOB_NAME" \
      --job-execution-name "$execution" \
      --query properties.status --output tsv)"
    echo "deploy: $label execution $execution is $status"

    case "$status" in
      Succeeded) return 0 ;;
      Failed | Stopped | Degraded | Cancelled)
        echo "deploy: $label ended as $status" >&2
        summary "The $label execution \`$execution\` ended as **$status**."
        print_job_logs "$execution"
        return 1
        ;;
    esac

    if ((SECONDS >= deadline)); then
      echo "deploy: $label still $status after ${MIGRATE_TIMEOUT_SECONDS}s, giving up." >&2
      echo "deploy: execution $execution is left running; check it before deploying again." >&2
      summary "The $label execution \`$execution\` timed out (last status **$status**)."
      return 2
    fi
    sleep "$POLL_INTERVAL_SECONDS"
  done
}

echo "deploy: pointing job $MIGRATE_JOB_NAME at $MIGRATOR_IMAGE"
az containerapp job update \
  --resource-group "$RESOURCE_GROUP" --name "$MIGRATE_JOB_NAME" \
  --image "$MIGRATOR_IMAGE" --only-show-errors --output none

execution=""
migrate_code=0
run_job_execution migration || migrate_code=$?
if ((migrate_code != 0)); then
  echo "deploy: the API will not be rolled" >&2
  summary "The API was not rolled."
  exit "$migrate_code"
fi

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
  state="$(az containerapp revision show \
    --resource-group "$RESOURCE_GROUP" --name "$API_APP_NAME" --revision "$revision" \
    --query '[properties.provisioningState, properties.runningState, properties.healthState]' --output tsv | tr '\t' ' ')"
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

# The revision that writes name keys is serving and the previous one has been replaced, so nothing is left that needs
# the old index. A failure here leaves a working system: the expanded schema suits every revision, and the step can be
# run again.
echo "deploy: running the cutover"
cutover_code=0
run_job_execution cutover --args cutover || cutover_code=$?
if ((cutover_code != 0)); then
  echo "deploy: the cutover did not complete; the API is serving on the expanded schema. Run the cutover again." >&2
  summary "The cutover did not complete. The API is serving and the schema is expanded; run the cutover again."
  exit 3
fi

summary "Cutover execution \`$execution\` succeeded."
echo "deploy: done"
