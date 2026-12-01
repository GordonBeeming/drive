#!/usr/bin/env bash
# Submits a zip or dmg to Apple's notary service, waits, and fails with the notary log unless the
# status is Accepted (notarytool's own exit code is not reliable for an Invalid result).
#
# usage: macos-notarize.sh <file>
# Env:   APPLE_ID, APPLE_TEAM_ID, APPLE_APP_PASSWORD
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <file.zip|file.dmg>" >&2
  exit 64
fi
file="$1"
: "${APPLE_ID:?APPLE_ID is not set for this environment}"
: "${APPLE_TEAM_ID:?APPLE_TEAM_ID is not set for this environment}"
: "${APPLE_APP_PASSWORD:?APPLE_APP_PASSWORD is not set for this environment}"

creds=(--apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" --password "$APPLE_APP_PASSWORD")

rc=0
result="$(xcrun notarytool submit "$file" "${creds[@]}" --wait --timeout 45m --output-format json)" || rc=$?

status="$(jq -r '.status // empty' <<< "$result" 2> /dev/null || true)"
id="$(jq -r '.id // empty' <<< "$result" 2> /dev/null || true)"
echo "notarize: $file submission ${id:-unknown} status ${status:-unknown}"

if [[ "$status" != "Accepted" ]]; then
  [[ -n "$id" ]] && xcrun notarytool log "$id" "${creds[@]}" >&2 || true
  echo "notarize: not accepted (exit $rc)" >&2
  exit 1
fi
