#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
script="$here/../check-repo-settings.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
cp "$here/fake-gh-fixtures" "$work/bin/gh"
export FIXTURES="$work/fx"

policy_env() { # name, "type:name"...
  local name="$1"
  shift
  local list="[]" entry
  for entry in "$@"; do
    list="$(jq -c --arg t "${entry%%:*}" --arg n "${entry#*:}" '. + [{type: $t, name: $n}]' <<< "$list")"
  done
  echo '{"deployment_branch_policy":{"custom_branch_policies":true},"protection_rules":[]}' > "$FIXTURES/environments_${name}.json"
  jq -n --argjson l "$list" '{branch_policies: $l}' > "$FIXTURES/environments_${name}_deployment-branch-policies.json"
}

good_fixtures() {
  rm -rf "$FIXTURES"
  mkdir -p "$FIXTURES"
  policy_env dev branch:main
  policy_env prod branch:main 'tag:v*'
  policy_env release branch:main 'tag:v*'
  echo '{"deployment_branch_policy":{"custom_branch_policies":true},"protection_rules":[{"type":"required_reviewers"}]}' > "$FIXTURES/environments_release.json"
  echo '[{"id":7,"target":"tag","enforcement":"active"}]' > "$FIXTURES/rulesets.json"
  echo '{"conditions":{"ref_name":{"include":["refs/tags/v*"],"exclude":[]}},"bypass_actors":[],"rules":[{"type":"update"},{"type":"deletion"},{"type":"non_fast_forward"}]}' > "$FIXTURES/rulesets_7.json"
  echo '{"default_branch":"main"}' > "$FIXTURES/repos_o_drive.json"
  echo '[{"type":"pull_request","ruleset_id":9}]' > "$FIXTURES/rules_branches_main.json"
  echo '{"bypass_actors":[]}' > "$FIXTURES/rulesets_9.json"
}

tag_ruleset() { # json
  echo "$1" > "$FIXTURES/rulesets_7.json"
}

check() {
  out="$(env PATH="$work/bin:$PATH" "$@" bash "$script" o/drive 2>&1)"
  code=$?
}

good_fixtures
check
assert_eq "all in place: exit 0" 0 "$code"
assert_not_contains "all in place: nothing missing" "$out" "MISSING"

good_fixtures
rm "$FIXTURES/environments_prod.json"
check
assert_eq "missing environment: exit 1" 1 "$code"
assert_contains "missing environment: named" "$out" "environment 'prod' does not exist"

good_fixtures
echo '{"deployment_branch_policy":null,"protection_rules":[]}' > "$FIXTURES/environments_dev.json"
check
assert_eq "no branch policy: exit 1" 1 "$code"
assert_contains "no branch policy: named" "$out" "environment 'dev' has no custom deployment branch policy"

good_fixtures
policy_env dev branch:main branch:feature
check
assert_contains "extra allowed branch: named" "$out" "environment 'dev' should allow exactly the branch main"

good_fixtures
policy_env dev branch:main 'tag:v*'
check
assert_eq "dev that takes tags: exit 1" 1 "$code"
assert_contains "dev that takes tags: named" "$out" "environment 'dev' should allow exactly the branch main (has:"

good_fixtures
policy_env prod branch:main
check
assert_eq "prod without the tag pattern: exit 1" 1 "$code"
assert_contains "prod without the tag pattern: named" "$out" "environment 'prod' should allow exactly the branch main and the tag pattern v*"

good_fixtures
policy_env prod branch:main 'tag:v*' branch:feature
check
assert_eq "prod with an extra branch: exit 1" 1 "$code"

good_fixtures
policy_env prod 'tag:v*' branch:main
check
assert_eq "prod's allowed refs in any order: exit 0" 0 "$code"

good_fixtures
rm "$FIXTURES/environments_dev.json"
check DEPLOY_ENVIRONMENTS=prod
assert_eq "only the listed environments are checked: exit 0" 0 "$code"
check
assert_contains "dev is checked by default" "$out" "environment 'dev' does not exist"
assert_not_contains "uat is not an environment any more" "$out" "'uat'"

good_fixtures
policy_env release branch:main
echo '{"deployment_branch_policy":{"custom_branch_policies":true},"protection_rules":[]}' > "$FIXTURES/environments_release.json"
check
assert_contains "release without tag pattern: named" "$out" "tag pattern v*"
assert_contains "release without reviewers: named" "$out" "no required reviewers"

good_fixtures
rm "$FIXTURES/rulesets.json"
check
assert_contains "no ruleset: named" "$out" "no active tag ruleset"

good_fixtures
tag_ruleset '{"conditions":{"ref_name":{"include":["refs/tags/v*"],"exclude":[]}},"bypass_actors":[],"rules":[{"type":"update"}]}'
check
assert_contains "ruleset missing rules: named" "$out" "no active tag ruleset"
assert_contains "ruleset missing rules: says which" "$out" "lacks the deletion rule"

good_fixtures
policy_env release branch:main branch:feature 'tag:v*'
check
assert_eq "release with an extra branch: exit 1" 1 "$code"
assert_contains "release with an extra branch: named" "$out" "environment 'release' should allow exactly"

good_fixtures
policy_env release branch:main 'tag:v*' 'tag:*'
check
assert_eq "release with an extra tag pattern: exit 1" 1 "$code"

good_fixtures
tag_ruleset '{"conditions":{"ref_name":{"include":["refs/tags/v*"],"exclude":["refs/tags/v0.*"]}},"bypass_actors":[],"rules":[{"type":"update"},{"type":"deletion"},{"type":"non_fast_forward"}]}'
check
assert_eq "tag ruleset with an exclusion: exit 1" 1 "$code"
assert_contains "tag ruleset with an exclusion: named" "$out" "excludes refs/tags/v0.*"

good_fixtures
tag_ruleset '{"conditions":{"ref_name":{"include":["refs/tags/v*","refs/tags/x*"],"exclude":[]}},"bypass_actors":[],"rules":[{"type":"update"},{"type":"deletion"},{"type":"non_fast_forward"}]}'
check
assert_eq "tag ruleset covering more than v*: exit 1" 1 "$code"

good_fixtures
tag_ruleset '{"conditions":{"ref_name":{"include":["refs/tags/v*"],"exclude":[]}},"bypass_actors":[{"actor_type":"RepositoryRole","actor_id":5,"bypass_mode":"always"}],"rules":[{"type":"update"},{"type":"deletion"},{"type":"non_fast_forward"}]}'
check
assert_eq "tag ruleset with a bypass actor: exit 1" 1 "$code"
assert_contains "tag ruleset with a bypass actor: lists it" "$out" "RepositoryRole:5:always"
check ALLOW_TAG_RULESET_BYPASS=1
assert_eq "tag ruleset with an allowed bypass actor: exit 0" 0 "$code"
assert_contains "tag ruleset with an allowed bypass actor: still lists it" "$out" "RepositoryRole:5:always"

good_fixtures
echo '[]' > "$FIXTURES/rules_branches_main.json"
check
assert_eq "default branch without a pull request rule: exit 1" 1 "$code"
assert_contains "default branch without a pull request rule: named" "$out" "default branch main does not require pull requests"

good_fixtures
echo '[]' > "$FIXTURES/rules_branches_main.json"
echo '{"required_pull_request_reviews":{"required_approving_review_count":1}}' > "$FIXTURES/branches_main_protection.json"
check
assert_eq "default branch with classic protection: exit 0" 0 "$code"

good_fixtures
echo '{"bypass_actors":[{"actor_type":"OrganizationAdmin","actor_id":1,"bypass_mode":"always"}]}' > "$FIXTURES/rulesets_9.json"
check
assert_eq "default branch ruleset with a bypass actor: exit 0" 0 "$code"
assert_contains "default branch ruleset with a bypass actor: lists it" "$out" "OrganizationAdmin:1:always"

good_fixtures
rm "$FIXTURES/repos_o_drive.json"
check
assert_eq "default branch unreadable: exit 1" 1 "$code"

finish
