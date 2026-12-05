#!/usr/bin/env bash
# Commits a rendered cask to the tap repository over SSH with a write deploy key.
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: HOMEBREW_TAP_DEPLOY_KEY=... VERSION=... $0 <rendered-cask.rb>" >&2
  exit 64
fi

cask_file="$1"
: "${HOMEBREW_TAP_DEPLOY_KEY:?HOMEBREW_TAP_DEPLOY_KEY is required}"
: "${VERSION:?VERSION is required}"
TAP_REPO="${TAP_REPO:-GordonBeeming/homebrew-tap}"
# Tests point this at a local bare repository.
TAP_REMOTE_URL="${TAP_REMOTE_URL:-git@github.com:${TAP_REPO}.git}"

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
known_hosts="${KNOWN_HOSTS_FILE:-$here/../packaging/github-known-hosts}"

[[ -f "$cask_file" ]] || { echo "publish-cask: $cask_file not found" >&2; exit 66; }
[[ -f "$known_hosts" ]] || { echo "publish-cask: $known_hosts not found" >&2; exit 66; }

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

umask 077
key="$work/deploy_key"
# OpenSSH refuses a private key without a trailing newline, and secrets are often stored without one.
printf '%s\n' "$HOMEBREW_TAP_DEPLOY_KEY" > "$key"

# StrictHostKeyChecking=yes against GitHub's published host keys, never a blind ssh-keyscan.
export GIT_SSH_COMMAND="ssh -i $key -o IdentitiesOnly=yes -o BatchMode=yes -o StrictHostKeyChecking=yes -o UserKnownHostsFile=$known_hosts"
export GIT_TERMINAL_PROMPT=0

for attempt in 1 2 3; do
  rm -rf -- "$work/tap"
  git clone --quiet --depth 1 "$TAP_REMOTE_URL" "$work/tap"

  mkdir -p "$work/tap/Casks"
  cp "$cask_file" "$work/tap/Casks/drive.rb"

  git -C "$work/tap" config user.name "github-actions[bot]"
  git -C "$work/tap" config user.email "41898282+github-actions[bot]@users.noreply.github.com"
  git -C "$work/tap" add Casks/drive.rb

  if git -C "$work/tap" diff --cached --quiet; then
    echo "publish-cask: tap already has this cask, nothing to push"
    exit 0
  fi

  git -C "$work/tap" commit --quiet -m "Update drive to ${VERSION}"

  if git -C "$work/tap" push --quiet origin HEAD; then
    echo "publish-cask: pushed drive ${VERSION} to ${TAP_REPO}"
    exit 0
  fi

  echo "publish-cask: push attempt $attempt failed, retrying against a fresh clone" >&2
  sleep $((attempt * 3))
done

echo "publish-cask: giving up after 3 attempts" >&2
exit 1
