#!/usr/bin/env bash
# Runs publish-cask.sh against a local bare repository standing in for the tap.
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
source "$here/lib.sh"
script="$here/../publish-cask.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

git init --quiet --bare --initial-branch=main "$work/tap.git"
git clone --quiet "$work/tap.git" "$work/seed" 2> /dev/null
git -C "$work/seed" -c user.name=t -c user.email=t@example.com -c commit.gpgsign=false commit --quiet --allow-empty -m init
git -C "$work/seed" push --quiet origin HEAD:main

echo 'cask "drive" do end' > "$work/drive.rb"
# An empty global config mimics a CI runner, where no signing key is configured.
common=(GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null HOMEBREW_TAP_DEPLOY_KEY=fake-key VERSION=1.2.3 TAP_REMOTE_URL="file://$work/tap.git")

out="$(env "${common[@]}" bash "$script" "$work/drive.rb" 2>&1)"
assert_eq "publish: exit 0" 0 $?
assert_contains "publish: reports the push" "$out" "pushed drive 1.2.3"
shown="$(git -C "$work/tap.git" show main:Casks/drive.rb 2>&1)"
assert_eq "publish: cask landed in the tap" 'cask "drive" do end' "$shown"
assert_eq "publish: commit message" "Update drive to 1.2.3" "$(git -C "$work/tap.git" log --no-show-signature -1 --format=%s main)"

out="$(env "${common[@]}" bash "$script" "$work/drive.rb" 2>&1)"
assert_eq "publish again: exit 0" 0 $?
assert_contains "publish again: is a no-op" "$out" "nothing to push"
assert_eq "publish again: no extra commit" 2 "$(git -C "$work/tap.git" rev-list --count main)"

finish
