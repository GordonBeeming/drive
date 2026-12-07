#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
sha="$(printf 'a1%.0s' {1..20})"

source_of() { # environment source reference
  : > "$work/output"
  out="$(env REPOSITORY=o/drive DEFAULT_BRANCH=main GITHUB_OUTPUT="$work/output" bash "$here/../deploy-source.sh" "$@" 2>&1)"
  code=$?
  written="$(cat "$work/output")"
}

source_of prod release 1.2.3
assert_eq "release to prod: exit 0" 0 "$code"
assert_contains "release to prod: image tag is the version" "$written" "image_tag=1.2.3"
assert_contains "release to prod: no commit yet, the caller resolves the tag" "$written" $'commit=\n'
assert_contains "release to prod: signed by release.yml" "$written" "signer_workflow=o/drive/.github/workflows/release.yml"
assert_contains "release to prod: from the tag or the default branch" "$written" "source_refs=refs/tags/v1.2.3 refs/heads/main"

source_of dev main "$sha"
assert_eq "main to dev: exit 0" 0 "$code"
assert_contains "main to dev: image tag carries the commit" "$written" "image_tag=main-${sha}"
assert_contains "main to dev: the commit is passed on" "$written" "commit=${sha}"
assert_contains "main to dev: signed by main.yml" "$written" "signer_workflow=o/drive/.github/workflows/main.yml"
assert_contains "main to dev: from the default branch only" "$written" "source_refs=refs/heads/main"
assert_not_contains "main to dev: a tag is not a source ref" "$written" "refs/tags"

source_of dev release 1.2.3
assert_eq "release to dev: refused" 1 "$code"
assert_contains "release to dev: says why" "$out" "a release goes to prod only"
assert_eq "release to dev: writes no output" "" "$written"

source_of prod main "$sha"
assert_eq "main to prod: refused" 1 "$code"
assert_contains "main to prod: says why" "$out" "goes to dev only"
assert_eq "main to prod: writes no output" "" "$written"

source_of uat release 1.2.3
assert_eq "unknown environment (release): refused" 1 "$code"
assert_contains "unknown environment: named" "$out" "unknown environment 'uat'"
source_of uat main "$sha"
assert_eq "unknown environment (main): refused" 1 "$code"
source_of "" release 1.2.3
assert_eq "empty environment: refused" 1 "$code"
source_of "dev prod" main "$sha"
assert_eq "environment with a space: refused" 1 "$code"

source_of prod bogus 1.2.3
assert_eq "unknown source: refused" 1 "$code"
assert_contains "unknown source: named" "$out" "unknown source 'bogus'"

for bad in v1.2.3 1.2 1.2.3.4 1.2.3-rc1 '' ' 1.2.3' '1.2.3 ' $'1.2.3\n' '1.2.x'; do
  source_of prod release "$bad"
  assert_eq "bad version '${bad//$'\n'/\\n}': refused" 1 "$code"
  assert_eq "bad version '${bad//$'\n'/\\n}': writes no output" "" "$written"
done

for bad in abc1234 "${sha:0:39}" "${sha}0" "$(tr a-f A-F <<< "$sha")" main "${sha:0:39}g" '' $'x\n'"${sha}"; do
  source_of dev main "$bad"
  assert_eq "bad commit '${bad//$'\n'/\\n}': refused" 1 "$code"
  assert_eq "bad commit '${bad//$'\n'/\\n}': writes no output" "" "$written"
done

# A version is not a commit and a commit is not a version.
source_of dev main 1.2.3
assert_eq "a version given as the main commit: refused" 1 "$code"
source_of prod release "$sha"
assert_eq "a commit given as the release version: refused" 1 "$code"

out="$(env -u GITHUB_OUTPUT REPOSITORY=o/drive DEFAULT_BRANCH=main bash "$here/../deploy-source.sh" dev main 2>&1)"
assert_eq "too few arguments: usage error" 64 "$?"
out="$(env -u REPOSITORY -u GITHUB_OUTPUT DEFAULT_BRANCH=main bash "$here/../deploy-source.sh" prod release 1.2.3 2>&1)"
assert_eq "no repository: refused" 1 "$?"
out="$(env -u DEFAULT_BRANCH -u GITHUB_OUTPUT REPOSITORY=o/drive bash "$here/../deploy-source.sh" prod release 1.2.3 2>&1)"
assert_eq "no default branch: refused" 1 "$?"

# A non-default branch name flows through to the source refs.
: > "$work/output"
env REPOSITORY=o/drive DEFAULT_BRANCH=trunk GITHUB_OUTPUT="$work/output" bash "$here/../deploy-source.sh" prod release 2.0.0 > /dev/null
assert_contains "default branch is not hard coded" "$(cat "$work/output")" "source_refs=refs/tags/v2.0.0 refs/heads/trunk"

finish
