#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
cp "$here/fake-gh-packages" "$work/bin/gh"
export FAKE_GH_LOG="$work/gh.log"
export FAKE_PKG_VERSIONS="$work/versions.json"

sha_of() { printf '%040x' "$1"; }

# A real sha is hex, so build the fixtures with printf rather than jq arithmetic.
build_fixture() { # count, extra json array
  local n="$1" extra="${2:-[]}" i entries="[]"
  for ((i = 1; i <= n; i++)); do
    entries="$(jq -c --argjson id $((1000 + i)) --arg tag "main-$(sha_of "$i")" --arg at "$(printf '2026-01-01T%02d:%02d:00Z' $((i / 60)) $((i % 60)))" \
      '. + [{id: $id, created_at: $at, metadata: {container: {tags: [$tag]}}}]' <<< "$entries")"
  done
  jq -c --argjson extra "$extra" '. + $extra' <<< "$entries" > "$FAKE_PKG_VERSIONS"
}

prune() { # env assignments...
  : > "$FAKE_GH_LOG"
  out="$(env -u KEEP -u KEEP_TAGS PATH="$work/bin:$PATH" OWNER=o "$@" bash "$here/../prune-main-images.sh" drive-api 2>&1)"
  code=$?
  calls="$(cat "$FAKE_GH_LOG")"
  deleted="$(grep -c 'DELETE' <<< "$calls" || true)"
}

# 25 main builds: the 5 oldest go, the newest 20 stay.
build_fixture 25
prune
assert_eq "25 builds: exit 0" 0 "$code"
assert_eq "25 builds: 5 deleted" 5 "$deleted"
for id in 1001 1002 1003 1004 1005; do
  assert_contains "25 builds: oldest ${id} deleted" "$calls" "DELETE users/o/packages/container/drive-api/versions/${id}"
done
assert_not_contains "25 builds: the 6th oldest stays" "$calls" "versions/1006"
assert_not_contains "25 builds: the newest stays" "$calls" "versions/1025"

build_fixture 20
prune
assert_eq "exactly 20: exit 0" 0 "$code"
assert_eq "exactly 20: nothing deleted" 0 "$deleted"

build_fixture 3
prune
assert_eq "fewer than 20: exit 0" 0 "$code"
assert_eq "fewer than 20: nothing deleted" 0 "$deleted"
assert_contains "fewer than 20: says so" "$out" "nothing to delete"

echo '[]' > "$FAKE_PKG_VERSIONS"
prune
assert_eq "no versions at all: exit 0" 0 "$code"
assert_eq "no versions at all: nothing deleted" 0 "$deleted"

# Release tags, latest, mixed tags and untagged versions are never candidates, however old.
extra='[
  {"id":1,"created_at":"2020-01-01T00:00:00Z","metadata":{"container":{"tags":["1.2.3","latest"]}}},
  {"id":2,"created_at":"2020-01-02T00:00:00Z","metadata":{"container":{"tags":["latest"]}}},
  {"id":3,"created_at":"2020-01-03T00:00:00Z","metadata":{"container":{"tags":["0.0.2"]}}},
  {"id":4,"created_at":"2020-01-04T00:00:00Z","metadata":{"container":{"tags":[]}}},
  {"id":5,"created_at":"2020-01-05T00:00:00Z","metadata":{"container":{}}},
  {"id":6,"created_at":"2020-01-06T00:00:00Z","metadata":{"container":{"tags":["main-0000000000000000000000000000000000000001","1.0.0"]}}},
  {"id":7,"created_at":"2020-01-07T00:00:00Z","metadata":{"container":{"tags":["main-abc"]}}},
  {"id":8,"created_at":"2020-01-08T00:00:00Z","metadata":{"container":{"tags":["main"]}}}
]'
build_fixture 22 "$extra"
prune
assert_eq "mixed package: exit 0" 0 "$code"
assert_eq "mixed package: only the 2 oldest main builds deleted" 2 "$deleted"
assert_contains "mixed package: oldest main build deleted" "$calls" "versions/1001"
assert_contains "mixed package: second oldest main build deleted" "$calls" "versions/1002"
for id in 1 2 3 4 5 6 7 8; do
  if grep -qFx "api -X DELETE users/o/packages/container/drive-api/versions/${id}" <<< "$calls"; then
    fail "mixed package: version ${id} untouched"
  else
    pass "mixed package: version ${id} untouched"
  fi
done

# Older than the cutoff by age, not by position in the listing: the API does not promise an order.
jq -c 'reverse' "$FAKE_PKG_VERSIONS" > "$work/rev.json"
cp "$work/rev.json" "$FAKE_PKG_VERSIONS"
prune
assert_eq "listing in reverse order: same 2 deleted" 2 "$deleted"
assert_contains "listing in reverse order: oldest deleted" "$calls" "versions/1001"

# KEEP changes the cutoff.
build_fixture 12
prune KEEP=10
assert_eq "KEEP=10: 2 deleted" 2 "$deleted"
prune KEEP=0
assert_eq "KEEP=0: refused" 64 "$code"
assert_eq "KEEP=0: nothing deleted" 0 "$deleted"
prune KEEP=abc
assert_eq "KEEP not a number: refused" 64 "$code"

# A build the deployment just used survives however old it is.
build_fixture 25
prune "KEEP_TAGS=main-$(sha_of 1) main-$(sha_of 3)"
assert_eq "kept tags: exit 0" 0 "$code"
assert_eq "kept tags: 3 deleted instead of 5" 3 "$deleted"
assert_not_contains "kept tags: the oldest is kept" "$calls" "versions/1001"
assert_contains "kept tags: the second oldest goes" "$calls" "versions/1002"
assert_not_contains "kept tags: the third is kept" "$calls" "versions/1003"
prune "KEEP_TAGS=main-$(sha_of 25)"
assert_eq "kept tag inside the newest 20: still 5 deleted" 5 "$deleted"
prune "KEEP_TAGS=main-$(sha_of 999)"
assert_eq "kept tag that matches nothing: 5 deleted" 5 "$deleted"
# shellcheck disable=SC2016 # the command substitution is meant to stay literal
for bad in 'x;rm' '-bad' 'a/b' 'main-$(id)'; do
  prune "KEEP_TAGS=ok $bad"
  assert_eq "malformed KEEP_TAGS entry '${bad}': refused" 64 "$code"
  assert_eq "malformed KEEP_TAGS entry '${bad}': nothing deleted" 0 "$deleted"
done

# Organization-owned packages use the organization endpoints.
build_fixture 21
prune FAKE_PKG_OWNER_TYPE=Organization
assert_eq "organization: exit 0" 0 "$code"
assert_contains "organization: lists through the orgs endpoint" "$calls" "orgs/o/packages/container/drive-api/versions"
assert_contains "organization: deletes through the orgs endpoint" "$calls" "DELETE orgs/o/packages/container/drive-api/versions/1001"
prune FAKE_PKG_OWNER_TYPE=Bot
assert_eq "unknown owner type: exit 1" 1 "$code"
assert_eq "unknown owner type: nothing deleted" 0 "$deleted"

# A failed delete stops the run with a failure.
build_fixture 22
prune FAKE_PKG_FAIL_DELETE=1001
assert_eq "failed delete: exit 1" 1 "$code"

# Bad input.
out="$(env -u KEEP -u KEEP_TAGS PATH="$work/bin:$PATH" OWNER=o bash "$here/../prune-main-images.sh" 'drive-api/../x' 2>&1)"
assert_eq "package name with a slash: refused" 64 "$?"
out="$(env -u KEEP -u KEEP_TAGS PATH="$work/bin:$PATH" OWNER=O bash "$here/../prune-main-images.sh" drive-api 2>&1)"
assert_eq "owner with capitals: refused" 64 "$?"
out="$(env -u OWNER -u KEEP -u KEEP_TAGS PATH="$work/bin:$PATH" bash "$here/../prune-main-images.sh" drive-api 2>&1)"
assert_eq "no owner: refused" 1 "$?"

finish
