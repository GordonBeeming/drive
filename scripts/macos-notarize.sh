#!/usr/bin/env bash
# Submits a zip or dmg to Apple's notary service, waits, and fails with the notary log unless the
# status is Accepted (notarytool's own exit code is not reliable for an Invalid result).
#
# usage: macos-notarize.sh <file>
# Env:   SIGNING_KEYCHAIN and NOTARY_PROFILE (from macos-store-notary-credentials.sh); no password is
#        ever passed to notarytool here.
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <file.zip|file.dmg>" >&2
  exit 64
fi
file="$1"
: "${SIGNING_KEYCHAIN:?SIGNING_KEYCHAIN is required (run macos-import-certificate.sh first)}"

creds=(--keychain-profile "${NOTARY_PROFILE:-drive-notary}" --keychain "$SIGNING_KEYCHAIN")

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
