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

# Every Key Vault secret is read inside that one step and nowhere else.
vault_pattern='secrets\.(CLOUDFLARE_TUNNEL_TOKEN|JWT_SIGNING_KEY_[A-Z]+|REFRESH_DERIVATION_KEY_[A-Z]+|BOOTSTRAP_ADMIN_[A-Z]+)'
in_file="$(grep -cE "$vault_pattern" "$deploy")"
in_step="$(grep -cE "$vault_pattern" <<< "$secrets_step")"
assert_eq "deploy: Key Vault secrets are read only in the set_secrets step" "$in_file" "$in_step"
assert_eq "deploy: all seven Key Vault secrets are in that step" 7 "$in_step"
assert_not_contains "deploy: the called workflow does not inherit every secret" "$(cat "$main" "$release")" "secrets: inherit"

# --- No parameters file named by a variable ---------------------------------------------------------------
assert_not_contains "deploy: no BICEP_PARAMETERS_FILE in the workflow" "$(cat "$deploy")" "BICEP_PARAMETERS_FILE"
assert_not_contains "deploy: no BICEP_PARAMETERS_FILE in the argument script" "$(cat "$here/../deploy-args.sh")" "BICEP_PARAMETERS_FILE"

params_step="$(step_of "$deploy" "Write the non-secret parameters")"
assert_contains "deploy: the parameters file is private" "$params_step" "umask 077"
assert_contains "deploy: environmentName is the input" "$params_step" '--arg environment_name "${INPUT_ENVIRONMENT}"'
assert_contains "deploy: sqlAdminObjectId is a secret" "$params_step" 'SQL_ADMIN_OBJECT_ID: ${{ secrets.SQL_ADMIN_OBJECT_ID }}'
assert_contains "deploy: sqlAdminLogin is a secret" "$params_step" 'SQL_ADMIN_LOGIN: ${{ secrets.SQL_ADMIN_LOGIN }}'
assert_contains "deploy: cloudflaredImageDigest is a variable" "$params_step" 'CLOUDFLARED_IMAGE_DIGEST: ${{ vars.CLOUDFLARED_IMAGE_DIGEST }}'
cleanup_step="$(step_of "$deploy" "Remove parameter files")"
assert_contains "deploy: the parameters file is removed even after a failure" "$cleanup_step" "if: always()"
assert_contains "deploy: the cleanup removes the parameters file" "$cleanup_step" "bicep-params.json"
assert_contains "deploy: the argument script reads the temp file" "$(cat "$here/../deploy-args.sh")" '@${RUNNER_TEMP}/bicep-params.json'

# --- The guard and the source check -----------------------------------------------------------------------
job_if="$(awk '/^    if: >-/{f=1; next} f && /^    [a-z]/{exit} f{print}' "$deploy")"
assert_contains "deploy: runs from the default branch" "$job_if" "github.event.repository.default_branch"
assert_contains "deploy: a tag ref is only for a release" "$job_if" "inputs.source == 'release' && startsWith(github.ref, 'refs/tags/v')"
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
assert_contains "main: one dev deployment at a time" "$(block_of "$main" "concurrency:")" "group: deploy-dev"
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

finish
