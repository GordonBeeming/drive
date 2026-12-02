#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
script="$here/../resolve-installed-digests.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
cp "$here/fake-az" "$work/bin/az"

new_api="sha256:$(printf '1%.0s' {1..64})"
new_mig="sha256:$(printf '2%.0s' {1..64})"
old_api="sha256:$(printf 'a%.0s' {1..64})"
old_mig="sha256:$(printf 'b%.0s' {1..64})"
outputs='{"resourceGroupName":{"value":"rg"},"apiAppName":{"value":"api"},"sweepJobName":{"value":"sweep"}}'

run() { # env assignments...
  : > "$work/calls.log"
  out="$(env PATH="$work/bin:$PATH" FAKE_AZ_LOG="$work/calls.log" INPUT_ENVIRONMENT=dev \
    API_DIGEST="$new_api" MIGRATOR_DIGEST="$new_mig" "$@" bash "$script" 2> "$work/err.txt")"
  code=$?
  err="$(cat "$work/err.txt")"
}

run FAKE_AZ_DEPLOY_OUTPUTS=NOTFOUND
assert_eq "first deployment: exit 0" 0 "$code"
assert_contains "first deployment: uses the new api digest" "$out" "KEEP_API_DIGEST=$new_api"
assert_contains "first deployment: uses the new migrator digest" "$out" "KEEP_MIGRATOR_DIGEST=$new_mig"

run FAKE_AZ_DEPLOY_OUTPUTS="$outputs" FAKE_AZ_API_IMAGE="ghcr.io/o/drive-api@$old_api" FAKE_AZ_SWEEP_IMAGE="ghcr.io/o/drive-migrator@$old_mig"
assert_eq "installed digests: exit 0" 0 "$code"
assert_contains "installed digests: keeps the running api digest" "$out" "KEEP_API_DIGEST=$old_api"
assert_contains "installed digests: keeps the sweep job's digest" "$out" "KEEP_MIGRATOR_DIGEST=$old_mig"

run FAKE_AZ_DEPLOY_OUTPUTS="$outputs" FAKE_AZ_API_IMAGE="ghcr.io/o/drive-api:1.0.0" FAKE_AZ_SWEEP_IMAGE="ghcr.io/o/drive-migrator@$old_mig"
assert_eq "tag-form api image: fails closed" 1 "$code"
assert_eq "tag-form api image: prints no digest" "" "$out"
assert_contains "tag-form api image: says how to fix it" "$err" "not a digest reference"

run FAKE_AZ_DEPLOY_OUTPUTS="$outputs" FAKE_AZ_API_IMAGE="ghcr.io/o/drive-api@$old_api" FAKE_AZ_SWEEP_IMAGE="ghcr.io/o/drive-migrator:1.0.0"
assert_eq "tag-form sweep image: fails closed" 1 "$code"

run FAKE_AZ_DEPLOY_OUTPUTS="$outputs" FAKE_AZ_API_IMAGE=FAIL FAKE_AZ_SWEEP_IMAGE="ghcr.io/o/drive-migrator@$old_mig"
assert_eq "api lookup fails: fails closed" 1 "$code"

run FAKE_AZ_DEPLOY_OUTPUTS="$outputs" FAKE_AZ_API_IMAGE="ghcr.io/o/drive-api@$old_api" FAKE_AZ_SWEEP_IMAGE=FAIL
assert_eq "sweep lookup fails: fails closed" 1 "$code"

run FAKE_AZ_DEPLOY_OUTPUTS="$outputs" FAKE_AZ_API_IMAGE="" FAKE_AZ_SWEEP_IMAGE="ghcr.io/o/drive-migrator@$old_mig"
assert_eq "empty image: fails closed" 1 "$code"

run FAKE_AZ_DEPLOY_OUTPUTS=ERROR
assert_eq "deployment lookup fails for another reason: fails closed" 1 "$code"
assert_eq "deployment lookup fails for another reason: prints no digest" "" "$out"

run FAKE_AZ_DEPLOY_OUTPUTS='{"resourceGroupName":{"value":"rg"}}'
assert_eq "outputs missing names: fails closed" 1 "$code"

finish
