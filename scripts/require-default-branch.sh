#!/usr/bin/env bash
# Fails unless a commit is on the default branch, so it went through review. Anyone who can push a
# tag could otherwise publish or deploy from a commit whose workflow files they edited.
#
# `compare/<default>...<sha>` says "behind" when the commit is an ancestor of the default branch and
# "identical" when it is the tip. Any other answer, including a failed call, stops the run.
#
# Env: SHA, REPO (owner/name), DEFAULT_BRANCH, GH_TOKEN
set -euo pipefail

: "${SHA:?SHA is required}"
: "${REPO:?REPO is required}"
: "${DEFAULT_BRANCH:?DEFAULT_BRANCH is required}"

err="$(mktemp)"
trap 'rm -f -- "$err"' EXIT

if ! status="$(gh api "repos/${REPO}/compare/${DEFAULT_BRANCH}...${SHA}" --jq .status 2> "$err")"; then
  cat "$err" >&2
  echo "require-default-branch: could not compare ${SHA} with ${DEFAULT_BRANCH}" >&2
  exit 1
fi
if [[ "$status" != behind && "$status" != identical ]]; then
  echo "require-default-branch: commit ${SHA} is not on ${DEFAULT_BRANCH} (compare status: ${status})." >&2
  exit 1
fi
echo "require-default-branch: ${SHA} is on ${DEFAULT_BRANCH} (${status})"
