#!/usr/bin/env bash
# Asserts the repository settings docs/release.md prescribes, and lists what is missing. Run it once
# the repository is on GitHub, and again after changing settings.
#
# usage: check-repo-settings.sh [owner/repo]   (default: the repository of the current directory)
# Env:   DEPLOY_ENVIRONMENTS (space separated, default "dev uat prod") are checked for a main-only
#        deployment branch policy; the release environment is always checked.
# Exit:  0 when everything is in place, 1 when something is missing.
set -uo pipefail

repo="${1:-$(gh repo view --json nameWithOwner --jq .nameWithOwner)}"
deploy_envs="${DEPLOY_ENVIRONMENTS:-dev uat prod}"
missing=0

problem() {
  echo "MISSING  $1"
  missing=1
}
ok() { echo "ok       $1"; }

env_json() { # environment
  gh api "repos/${repo}/environments/$1" 2> /dev/null
}

policies() { # environment -> "type:name" lines
  gh api "repos/${repo}/environments/$1/deployment-branch-policies" --jq '.branch_policies[] | "\(.type // "branch"):\(.name)"' 2> /dev/null
}

check_policy_on() { # environment
  local env="$1" json
  if ! json="$(env_json "$env")"; then
    problem "environment '$env' does not exist"
    return 1
  fi
  if [[ "$(jq -r '.deployment_branch_policy.custom_branch_policies // false' <<< "$json")" != true ]]; then
    problem "environment '$env' has no custom deployment branch policy (it can be deployed from any branch)"
    return 1
  fi
  ok "environment '$env' restricts deployments to named refs"
}

for env in $deploy_envs; do
  if check_policy_on "$env"; then
    list="$(policies "$env")"
    if [[ "$list" != "branch:main" ]]; then
      problem "environment '$env' should allow exactly the branch main (has: ${list//$'\n'/, })"
    else
      ok "environment '$env' allows only main"
    fi
  fi
done

if check_policy_on release; then
  list="$(policies release)"
  grep -qx 'branch:main' <<< "$list" || problem "environment 'release' should allow the branch main"
  grep -qx 'tag:v\*' <<< "$list" || problem "environment 'release' should allow the tag pattern v*"
  grep -qx 'branch:main' <<< "$list" && grep -qx 'tag:v\*' <<< "$list" && ok "environment 'release' allows main and v* tags"
  reviewers="$(env_json release | jq -r '[.protection_rules[]? | select(.type == "required_reviewers")] | length')"
  if [[ "${reviewers:-0}" -lt 1 ]]; then
    problem "environment 'release' has no required reviewers"
  else
    ok "environment 'release' requires reviewers"
  fi
fi

rulesets="$(gh api "repos/${repo}/rulesets" --jq '.[] | select(.target == "tag" and .enforcement == "active") | .id' 2> /dev/null || true)"
found=0
for id in $rulesets; do
  detail="$(gh api "repos/${repo}/rulesets/${id}" 2> /dev/null || true)"
  [[ -n "$detail" ]] || continue
  if jq -e '
    ([.conditions.ref_name.include[]?] | any(. == "refs/tags/v*"))
    and ([.rules[].type] as $t | (["update", "deletion", "non_fast_forward"] | all(. as $r | $t | index($r))))' <<< "$detail" > /dev/null; then
    found=1
  fi
done
if [[ "$found" -eq 1 ]]; then
  ok "an active tag ruleset protects refs/tags/v* from update, deletion and non-fast-forward"
else
  problem "no active tag ruleset covers refs/tags/v* with update, deletion and non_fast_forward"
fi

exit "$missing"
