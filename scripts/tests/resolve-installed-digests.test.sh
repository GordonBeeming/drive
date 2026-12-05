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

run() { # env assignments...
  : > "$work/calls.log"
  out="$(env PATH="$work/bin:$PATH" FAKE_AZ_LOG="$work/calls.log" RESOURCE_GROUP=rg-drive-dev API_APP_NAME=ca-drive-api-dev \
    SWEEP_JOB_NAME=job-drive-sweep-dev API_DIGEST="$new_api" MIGRATOR_DIGEST="$new_mig" "$@" bash "$script" 2> "$work/err.txt")"
  code=$?
  err="$(cat "$work/err.txt")"
  calls="$(cat "$work/calls.log")"
}
api_at() { echo "ghcr.io/o/drive-api@$1"; }
mig_at() { echo "ghcr.io/o/drive-migrator@$1"; }

run FAKE_AZ_API_IMAGE=NOTFOUND FAKE_AZ_SWEEP_IMAGE=NOTFOUND
assert_eq "first deployment: exit 0" 0 "$code"
assert_contains "first deployment: uses the new api digest" "$out" "KEEP_API_DIGEST=$new_api"
assert_contains "first deployment: uses the new migrator digest" "$out" "KEEP_MIGRATOR_DIGEST=$new_mig"

run FAKE_AZ_API_IMAGE="$(api_at "$old_api")" FAKE_AZ_SWEEP_IMAGE="$(mig_at "$old_mig")"
assert_eq "installed digests: exit 0" 0 "$code"
assert_contains "installed digests: keeps the running api digest" "$out" "KEEP_API_DIGEST=$old_api"
assert_contains "installed digests: keeps the sweep job's digest" "$out" "KEEP_MIGRATOR_DIGEST=$old_mig"
assert_contains "installed digests: looks the API up by name" "$calls" "containerapp show --resource-group rg-drive-dev --name ca-drive-api-dev"
assert_contains "installed digests: looks the sweep job up by name" "$calls" "containerapp job show --resource-group rg-drive-dev --name job-drive-sweep-dev"

# A failed or deleted deployment record must change nothing: the answer comes from the resources, so
# the script never reads a deployment at all. Reading one is what blocked every deploy after a failed
# one, and treating a missing one as a first deployment rolled the API before the migration.
assert_not_contains "no dependence on deployment records" "$calls" "deployment"

# A first deployment that failed after creating the jobs but before the API.
run FAKE_AZ_API_IMAGE=NOTFOUND FAKE_AZ_SWEEP_IMAGE="$(mig_at "$old_mig")"
assert_eq "API missing, sweep job present: exit 0" 0 "$code"
assert_contains "API missing, sweep job present: new api digest" "$out" "KEEP_API_DIGEST=$new_api"
assert_contains "API missing, sweep job present: keeps the sweep job's digest" "$out" "KEEP_MIGRATOR_DIGEST=$old_mig"

# A first deployment that failed after creating the API but before the jobs.
run FAKE_AZ_API_IMAGE="$(api_at "$old_api")" FAKE_AZ_SWEEP_IMAGE=NOTFOUND
assert_eq "API present, sweep job missing: exit 0" 0 "$code"
assert_contains "API present, sweep job missing: keeps the running api digest" "$out" "KEEP_API_DIGEST=$old_api"
assert_contains "API present, sweep job missing: new migrator digest" "$out" "KEEP_MIGRATOR_DIGEST=$new_mig"

run FAKE_AZ_API_IMAGE="ghcr.io/o/drive-api:1.0.0" FAKE_AZ_SWEEP_IMAGE="$(mig_at "$old_mig")"
assert_eq "tag-form api image: fails closed" 1 "$code"
assert_eq "tag-form api image: prints no digest" "" "$out"
assert_contains "tag-form api image: says how to fix it" "$err" "not a digest reference"

run FAKE_AZ_API_IMAGE="$(api_at "$old_api")" FAKE_AZ_SWEEP_IMAGE="ghcr.io/o/drive-migrator:1.0.0"
assert_eq "tag-form sweep image: fails closed" 1 "$code"

# Only "not found" means missing. Any other failure must not read as a first deployment.
run FAKE_AZ_API_IMAGE=FAIL FAKE_AZ_SWEEP_IMAGE="$(mig_at "$old_mig")"
assert_eq "api lookup fails: fails closed" 1 "$code"
assert_eq "api lookup fails: prints no digest" "" "$out"

run FAKE_AZ_API_IMAGE="$(api_at "$old_api")" FAKE_AZ_SWEEP_IMAGE=FAIL
assert_eq "sweep lookup fails: fails closed" 1 "$code"
assert_eq "sweep lookup fails: prints no digest" "" "$out"

run FAKE_AZ_API_IMAGE="" FAKE_AZ_SWEEP_IMAGE="$(mig_at "$old_mig")"
assert_eq "empty image: fails closed" 1 "$code"

finish
