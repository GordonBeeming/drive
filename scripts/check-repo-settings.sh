#!/usr/bin/env bash
# Asserts the repository settings docs/release.md prescribes, and lists what is missing. Run it once
# the repository is on GitHub, and again after changing settings.
#
# usage: check-repo-settings.sh [owner/repo]   (default: the repository of the current directory)
# Env:   DEPLOY_ENVIRONMENTS (space separated, default "dev prod") are checked for their deployment
#        policy: dev takes main only, prod takes main and v* tags (a pushed release deploys from its tag).
#        The release environment is always checked.
#        ALLOW_TAG_RULESET_BYPASS=1 accepts bypass actors on the tag ruleset (they are still listed).
# Exit:  0 when everything is in place, 1 when something is missing.
set -uo pipefail

repo="${1:-$(gh repo view --json nameWithOwner --jq .nameWithOwner)}"
deploy_envs="${DEPLOY_ENVIRONMENTS:-dev prod}"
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

# prod also takes v* tags because a pushed release deploys from its tag; any other environment is main only.
for env in $deploy_envs; do
  if check_policy_on "$env"; then
    list="$(policies "$env" | sort)"
    if [[ "$env" == prod ]]; then
      if [[ "$list" != $'branch:main\ntag:v*' ]]; then
        problem "environment '$env' should allow exactly the branch main and the tag pattern v* (has: ${list//$'\n'/, })"
      else
        ok "environment '$env' allows exactly main and v* tags"
      fi
    elif [[ "$list" != "branch:main" ]]; then
      problem "environment '$env' should allow exactly the branch main (has: ${list//$'\n'/, })"
    else
      ok "environment '$env' allows only main"
    fi
  fi
done

if check_policy_on release; then
  # Exactly these two: an extra allowed branch or tag pattern lets another ref sign and publish.
  list="$(policies release | sort)"
  if [[ "$list" != $'branch:main\ntag:v*' ]]; then
    problem "environment 'release' should allow exactly the branch main and the tag pattern v* (has: ${list//$'\n'/, })"
  else
    ok "environment 'release' allows exactly main and v* tags"
  fi
  reviewers="$(env_json release | jq -r '[.protection_rules[]? | select(.type == "required_reviewers")] | length')"
  if [[ "${reviewers:-0}" -lt 1 ]]; then
    problem "environment 'release' has no required reviewers"
  else
    ok "environment 'release' requires reviewers"
  fi
fi

# The release workflow trusts that a version tag was cut by someone allowed to, so the ruleset has to
# cover exactly refs/tags/v*, exclude nothing, and let nobody bypass it. ALLOW_TAG_RULESET_BYPASS=1
# accepts bypass actors (for cutting tags by hand) and still lists them.
tag_ruleset_problems() { # ruleset json -> one line per reason it falls short
  jq -r '
    (if ([.conditions.ref_name.include[]?] | sort) == ["refs/tags/v*"] then empty
     else "includes \([.conditions.ref_name.include[]?] | join(", ")) instead of exactly refs/tags/v*" end),
    (if ([.conditions.ref_name.exclude[]?] | length) == 0 then empty
     else "excludes \([.conditions.ref_name.exclude[]?] | join(", "))" end),
    (.rules | map(.type)) as $t
      | (["update", "deletion", "non_fast_forward"][] | select(. as $r | $t | index($r) | not) | "lacks the \(.) rule")' <<< "$1"
}
bypass_of() { # ruleset json -> "type:id:mode" lines
  jq -r '.bypass_actors[]? | "\(.actor_type):\(.actor_id // "-"):\(.bypass_mode // "always")"' <<< "$1"
}

rulesets="$(gh api "repos/${repo}/rulesets" --jq '.[] | select(.target == "tag" and .enforcement == "active") | .id' 2> /dev/null || true)"
found=0
reasons=""
for id in $rulesets; do
  detail="$(gh api "repos/${repo}/rulesets/${id}" 2> /dev/null || true)"
  [[ -n "$detail" ]] || continue
  why="$(tag_ruleset_problems "$detail")"
  bypass="$(bypass_of "$detail")"
  if [[ -n "$bypass" ]]; then
    if [[ "${ALLOW_TAG_RULESET_BYPASS:-0}" == 1 ]]; then
      echo "note     tag ruleset ${id} can be bypassed by: ${bypass//$'\n'/, }"
    else
      why+="${why:+$'\n'}can be bypassed by ${bypass//$'\n'/, }"
    fi
  fi
  if [[ -z "$why" ]]; then
    found=1
  else
    reasons+="ruleset ${id} ${why//$'\n'/; }"$'\n'
  fi
done
if [[ "$found" -eq 1 ]]; then
  ok "an active tag ruleset protects exactly refs/tags/v* from update, deletion and non-fast-forward, with no exclusions or bypass"
else
  problem "no active tag ruleset covers exactly refs/tags/v* with update, deletion and non_fast_forward, no exclusions and no bypass${reasons:+ ($(tr '\n' ' ' <<< "$reasons"))}"
fi

# Everything the workflows treat as reviewed lives on the default branch, so it must require a pull
# request. Either a branch ruleset or classic branch protection satisfies that. Bypass actors on the
# ruleset are listed, because an actor who can push straight to the branch is who the check is about.
empty_json="{}"
default_branch="$(gh api "repos/${repo}" --jq .default_branch 2> /dev/null || true)"
if [[ -z "$default_branch" ]]; then
  problem "could not read the default branch of ${repo}"
else
  rules="$(gh api "repos/${repo}/rules/branches/${default_branch}" 2> /dev/null || true)"
  ruleset_id="$(jq -r '[.[]? | select(.type == "pull_request") | .ruleset_id][0] // empty' <<< "${rules:-[]}" 2> /dev/null || true)"
  classic="$(gh api "repos/${repo}/branches/${default_branch}/protection" --jq '.required_pull_request_reviews | type' 2> /dev/null || true)"
  if [[ -n "$ruleset_id" ]]; then
    ok "the default branch ${default_branch} requires pull requests (ruleset ${ruleset_id})"
    detail="$(gh api "repos/${repo}/rulesets/${ruleset_id}" 2> /dev/null || true)"
    bypass="$(bypass_of "${detail:-$empty_json}")"
    if [[ -n "$bypass" ]]; then
      echo "note     the ${default_branch} ruleset can be bypassed by: ${bypass//$'\n'/, }"
    fi
  elif [[ "$classic" == object ]]; then
    ok "the default branch ${default_branch} requires pull requests (branch protection)"
  else
    problem "the default branch ${default_branch} does not require pull requests (no ruleset with a pull_request rule, no branch protection)"
  fi
fi

exit "$missing"
