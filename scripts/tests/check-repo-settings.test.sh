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
  for e in dev uat prod; do policy_env "$e" branch:main; done
  policy_env release branch:main 'tag:v*'
  echo '{"deployment_branch_policy":{"custom_branch_policies":true},"protection_rules":[{"type":"required_reviewers"}]}' > "$FIXTURES/environments_release.json"
  echo '[{"id":7,"target":"tag","enforcement":"active"}]' > "$FIXTURES/rulesets.json"
  echo '{"conditions":{"ref_name":{"include":["refs/tags/v*"]}},"rules":[{"type":"update"},{"type":"deletion"},{"type":"non_fast_forward"}]}' > "$FIXTURES/rulesets_7.json"
}

check() {
  out="$(env PATH="$work/bin:$PATH" bash "$script" o/drive 2>&1)"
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
echo '{"deployment_branch_policy":null,"protection_rules":[]}' > "$FIXTURES/environments_uat.json"
check
assert_eq "no branch policy: exit 1" 1 "$code"
assert_contains "no branch policy: named" "$out" "environment 'uat' has no custom deployment branch policy"

good_fixtures
policy_env dev branch:main branch:feature
check
assert_contains "extra allowed branch: named" "$out" "environment 'dev' should allow exactly the branch main"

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
echo '{"conditions":{"ref_name":{"include":["refs/tags/v*"]}},"rules":[{"type":"update"}]}' > "$FIXTURES/rulesets_7.json"
check
assert_contains "ruleset missing rules: named" "$out" "no active tag ruleset"

finish
