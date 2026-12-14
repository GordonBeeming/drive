#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
# shellcheck disable=SC2016 # the workflow text being matched contains literal ${{ }} and ${VAR}
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
dir="$here/../../.github/workflows"
deploy="$dir/deploy.yml"
main="$dir/main.yml"
release="$dir/release.yml"

# The lines of one block: from the line equal to $2 up to, not including, the next line indented no deeper
# than it was.
block_of() { # file header-line
  awk -v header="$2" '
    function indent(s) { match(s, /^ */); return RLENGTH }
    found && NF && indent($0) <= level { exit }
    $0 == header { found = 1; level = indent($0) }
    found { print }' "$1"
}

# A step is "      - name: <name>"; it runs until the next step.
step_of() { # file step-name
  awk -v name="$2" '
    /^      - / { inside = ($0 == "      - name: " name) }
    inside { print }' "$1"
}

# --- Nothing a called run can send secrets through -------------------------------------------------------
call_block="$(block_of "$deploy" "  workflow_call:")"
dispatch_block="$(block_of "$deploy" "  workflow_dispatch:")"
assert_contains "deploy: workflow_call exists" "$call_block" "workflow_call:"
assert_contains "deploy: workflow_call takes the environment" "$call_block" "environment:"
assert_contains "deploy: workflow_call takes the source" "$call_block" "source:"
assert_contains "deploy: workflow_call takes a version" "$call_block" "version:"
assert_contains "deploy: workflow_call takes a commit" "$call_block" "commit:"
assert_not_contains "deploy: workflow_call has no set_secrets input" "$call_block" "set_secrets"
assert_contains "deploy: workflow_dispatch keeps set_secrets" "$dispatch_block" "set_secrets:"
assert_not_contains "deploy: no secrets are passed down through workflow_call" "$call_block" "secrets:"

secrets_step="$(step_of "$deploy" "Write secret parameters")"
assert_contains "deploy: the secret step exists" "$secrets_step" "Write secret parameters"
if_line="$(grep -E '^        if:' <<< "$secrets_step")"
assert_contains "deploy: the secret step only runs for a manual run" "$if_line" "github.event_name == 'workflow_dispatch'"
assert_contains "deploy: the secret step needs set_secrets" "$if_line" "inputs.set_secrets"
assert_contains "deploy: the secret step never runs in a called workflow" "$if_line" "github.workflow == 'Deploy'"

# Every Key Vault secret is read inside that one step and nowhere else.
vault_pattern='secrets\.(CLOUDFLARE_TUNNEL_TOKEN|JWT_SIGNING_KEY_[A-Z]+|REFRESH_DERIVATION_KEY_[A-Z]+|BOOTSTRAP_ADMIN_[A-Z]+)'
in_file="$(grep -cE "$vault_pattern" "$deploy")"
in_step="$(grep -cE "$vault_pattern" <<< "$secrets_step")"
assert_eq "deploy: Key Vault secrets are read only in the set_secrets step" "$in_file" "$in_step"
assert_eq "deploy: all seven Key Vault secrets are in that step" 7 "$in_step"
# Without this the called job reads its environment's secrets as empty, and the deployment stops at the
# first one it needs. Writing Key Vault secrets stays shut by the set_secrets step's own condition above.
assert_contains "main: the dev deployment hands its secrets on" "$(block_of "$main" "  deploy:")" "secrets: inherit"
assert_contains "release: the prod deployment hands its secrets on" "$(block_of "$release" "  deploy-prod:")" "secrets: inherit"

# --- No parameters file named by a variable ---------------------------------------------------------------
assert_not_contains "deploy: no BICEP_PARAMETERS_FILE in the workflow" "$(cat "$deploy")" "BICEP_PARAMETERS_FILE"
assert_not_contains "deploy: no BICEP_PARAMETERS_FILE in the argument script" "$(cat "$here/../deploy-args.sh")" "BICEP_PARAMETERS_FILE"

params_step="$(step_of "$deploy" "Write the non-secret parameters")"
assert_contains "deploy: environmentName is the input" "$params_step" 'ENVIRONMENT_NAME: ${{ inputs.environment }}'
assert_contains "deploy: sqlAdminObjectId is a secret" "$params_step" 'SQL_ADMIN_OBJECT_ID: ${{ secrets.SQL_ADMIN_OBJECT_ID }}'
assert_contains "deploy: sqlAdminLogin is a secret" "$params_step" 'SQL_ADMIN_LOGIN: ${{ secrets.SQL_ADMIN_LOGIN }}'
assert_contains "deploy: cloudflaredImageDigest is a variable" "$params_step" 'CLOUDFLARED_IMAGE_DIGEST: ${{ vars.CLOUDFLARED_IMAGE_DIGEST }}'
cleanup_step="$(step_of "$deploy" "Remove parameter files")"
assert_contains "deploy: the parameters file is removed even after a failure" "$cleanup_step" "if: always()"
assert_contains "deploy: the cleanup removes the parameters file" "$cleanup_step" "bicep-params.json"
assert_contains "deploy: the argument script reads the temp file" "$(cat "$here/../deploy-args.sh")" '@${RUNNER_TEMP}/bicep-params.json'

# --- The guard and the source check -----------------------------------------------------------------------
job_if="$(grep -E '^    if:' "$deploy")"
assert_contains "deploy: runs from the default branch" "$job_if" "github.ref == format('refs/heads/{0}', github.event.repository.default_branch)"
assert_not_contains "deploy: no tag ref may deploy" "$job_if" "refs/tags"
assert_not_contains "deploy: the guard is the default branch alone" "$job_if" "||"
source_step="$(step_of "$deploy" "Check what may be deployed here")"
assert_contains "deploy: the pairing is checked by deploy-source.sh" "$source_step" 'scripts/deploy-source.sh "${INPUT_ENVIRONMENT}" "${INPUT_SOURCE}" "${INPUT_REFERENCE}"'
checkout_pos="$(grep -n 'actions/checkout' "$deploy" | head -1 | cut -d: -f1)"
source_pos="$(grep -n 'scripts/deploy-source.sh' "$deploy" | head -1 | cut -d: -f1)"
first_secret_pos="$(grep -n '\${{ secrets\.' "$deploy" | head -1 | cut -d: -f1)"
assert_eq "deploy: nothing but the checkout runs before the source check" "true" "$([[ "$checkout_pos" -lt "$source_pos" && "$source_pos" -lt "$first_secret_pos" ]] && echo true || echo false)"

# Inputs reach the shell through env, never through the script text.
run_text() { # file -> every line of every run: block
  awk '
    function indent(s) { match(s, /^ */); return RLENGTH }
    inrun && NF && indent($0) <= level { inrun = 0 }
    inrun { print }
    /^ +run:/ { level = indent($0); inrun = 1; line = $0; sub(/^ +run:[ |>-]*/, "", line); print line }' "$1"
}
for file in "$deploy" "$main" "$release"; do
  text="$(run_text "$file")"
  assert_contains "$(basename "$file"): the run text was found" "$text" "set -euo pipefail"
  assert_not_contains "$(basename "$file"): no expression is interpolated into run text" "$text" '${{'
done

# --- The callers ------------------------------------------------------------------------------------------
dev_call="$(block_of "$main" "  deploy:")"
assert_contains "main: deploys through deploy.yml" "$dev_call" "uses: ./.github/workflows/deploy.yml"
assert_contains "main: deploys to dev" "$dev_call" "environment: dev"
assert_contains "main: deploys a main build" "$dev_call" "source: main"
assert_contains "main: deploys the tested commit" "$dev_call" 'commit: ${{ github.event.workflow_run.head_sha }}'
assert_not_contains "main: never asks for secrets to be written" "$dev_call" "set_secrets"
assert_contains "main: only after CI succeeded" "$(cat "$main")" "github.event.workflow_run.conclusion == 'success'"
assert_contains "main: only for a push" "$(cat "$main")" "github.event.workflow_run.event == 'push'"
main_group="$(block_of "$main" "concurrency:")"
assert_contains "main: one dev deployment at a time" "$main_group" "'deploy-dev'"
assert_contains "main: only a successful CI run joins the group" "$main_group" "github.event.workflow_run.conclusion == 'success'"
assert_contains "main: only a push joins the group" "$main_group" "github.event.workflow_run.event == 'push'"
assert_contains "main: only this repository joins the group" "$main_group" "github.event.workflow_run.head_repository.full_name == github.repository"
assert_contains "main: only the current commit joins the group" "$main_group" "github.event.workflow_run.head_sha == github.sha"
assert_contains "main: every other run gets a group of its own" "$main_group" "format('main-skipped-{0}', github.run_id)"
assert_contains "main: a running deployment is never cancelled" "$(block_of "$main" "concurrency:")" "cancel-in-progress: false"
main_checkouts="$(grep -c 'actions/checkout' "$main")"
main_pinned_checkouts="$(grep -A2 'actions/checkout' "$main" | grep -c 'ref: ${{ github.event.workflow_run.head_sha }}')"
assert_eq "main: every checkout is of the tested commit" "$main_checkouts" "$main_pinned_checkouts"
attest_if="$(grep -B2 'actions/attest-build-provenance' "$main" | grep -E '^\s+- if:')"
assert_contains "main: attestation runs only after this run's own build" "$attest_if" "steps.build.outcome == 'success'"
assert_not_contains "main: attestation does not take an existing digest" "$(grep -A3 'actions/attest-build-provenance' "$main")" "steps.existing.outputs.digest"
assert_not_contains "main: never publishes latest" "$(cat "$main")" ":latest"

prod_call="$(block_of "$release" "  deploy-prod:")"
assert_contains "release: deploy-prod waits for the images" "$prod_call" "images"
assert_contains "release: deploy-prod waits for the GitHub release" "$prod_call" "release"
assert_contains "release: deploy-prod waits for the cask" "$prod_call" "cask"
assert_contains "release: deploys through deploy.yml" "$prod_call" "uses: ./.github/workflows/deploy.yml"
assert_contains "release: deploys to prod" "$prod_call" "environment: prod"
assert_contains "release: deploys a release" "$prod_call" "source: release"
assert_contains "release: deploys the version just released" "$prod_call" 'version: ${{ needs.version.outputs.version }}'
assert_contains "release: prod deployments queue, never cancel" "$prod_call" "group: deploy-prod"
assert_contains "release: a running prod deployment is never cancelled" "$prod_call" "cancel-in-progress: false"
assert_not_contains "release: never asks for secrets to be written" "$prod_call" "set_secrets"
assert_contains "release: a tag-pushed release skips prod" "$prod_call" "if: github.ref == format('refs/heads/{0}', github.event.repository.default_branch)"

prune_job="$(block_of "$main" "  prune:")"
assert_contains "main: prune waits for the images" "$prune_job" "images"
assert_contains "main: prune waits for a successful deployment" "$prune_job" "needs: [gate, images, deploy]"
assert_contains "main: prune never deletes the build it deployed" "$prune_job" 'export KEEP_TAGS="main-${DEPLOYED_SHA}"'
assert_contains "main: the deployed sha is the tested commit" "$prune_job" 'DEPLOYED_SHA: ${{ github.event.workflow_run.head_sha }}'

params_run="$(step_of "$deploy" "Write the non-secret parameters")"
assert_contains "deploy: the parameters come from the tested script" "$params_run" 'run: scripts/write-deploy-params.sh "${RUNNER_TEMP}/bicep-params.json"'
for name in ENVIRONMENT_NAME SQL_ADMIN_OBJECT_ID SQL_ADMIN_LOGIN CLOUDFLARED_IMAGE_DIGEST SQL_ADMIN_PRINCIPAL_TYPE SQL_DATABASE_SKU ENABLE_DEFENDER_FOR_STORAGE ADDITIONAL_TRUSTED_PROXY_CIDRS ALERT_EMAIL; do
  assert_contains "deploy: $name reaches the parameters script" "$params_run" "          ${name}: "
done
assert_contains "deploy: the alert email is a secret" "$params_run" 'ALERT_EMAIL: ${{ secrets.ALERT_EMAIL }}'
assert_contains "deploy: the trusted proxy ranges are a variable" "$params_run" 'ADDITIONAL_TRUSTED_PROXY_CIDRS: ${{ vars.ADDITIONAL_TRUSTED_PROXY_CIDRS }}'

# --- The tunnel route -------------------------------------------------------------------------------------
route_step="$(step_of "$deploy" "Route the public hostname through the tunnel")"
assert_contains "deploy: the route step exists" "$route_step" "Route the public hostname through the tunnel"
assert_contains "deploy: the Cloudflare token is a secret" "$route_step" 'CLOUDFLARE_API_TOKEN: ${{ secrets.CLOUDFLARE_API_TOKEN }}'
assert_contains "deploy: the tunnel name defaults to drive-<environment>" "$route_step" \
  "TUNNEL_NAME: \${{ vars.CLOUDFLARE_TUNNEL_NAME || format('drive-{0}', inputs.environment) }}"
assert_contains "deploy: a missing token fails and names the secret" "$route_step" 'The CLOUDFLARE_API_TOKEN secret is not set'
assert_contains "deploy: the internal FQDN is read from the deployment's outputs" "$route_step" \
  'az deployment sub show --name "drive-${INPUT_ENVIRONMENT}"'
assert_contains "deploy: it reads the apiInternalFqdn output" "$route_step" 'properties.outputs.apiInternalFqdn.value'
assert_contains "deploy: it runs the tested script" "$route_step" 'scripts/ensure-tunnel-route.sh'
assert_not_contains "deploy: the route step has no condition that could skip it" "$route_step" "if:"
infra_pos="$(grep -n 'name: Deploy infrastructure' "$deploy" | cut -d: -f1)"
route_pos="$(grep -n 'name: Route the public hostname through the tunnel' "$deploy" | cut -d: -f1)"
roll_pos="$(grep -n 'name: Migrate, then roll the API' "$deploy" | cut -d: -f1)"
assert_eq "deploy: the route is set after the infrastructure and before the rollout" "true" \
  "$([[ "$infra_pos" -lt "$route_pos" && "$route_pos" -lt "$roll_pos" ]] && echo true || echo false)"
assert_eq "deploy: the Cloudflare token is read in this step only" 1 "$(grep -c 'secrets\.CLOUDFLARE_API_TOKEN' "$deploy")"
assert_eq "deploy: the tunnel name variable is read in this step only" 1 "$(grep -c 'vars\.CLOUDFLARE_TUNNEL_NAME' "$deploy")"

finish
