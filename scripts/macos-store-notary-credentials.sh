#!/usr/bin/env bash
# Saves the notarization credentials into the throwaway signing keychain as a notarytool profile, so
# the Apple app password is never an argument of a later command.
#
# `notarytool store-credentials` takes the password from a secure prompt when --password is left out.
# That prompt reads the terminal, so it is answered through a pseudo-terminal that `script` provides,
# with the password arriving on stdin instead of on any command line.
#
# Env: APPLE_ID, APPLE_TEAM_ID, APPLE_APP_PASSWORD, SIGNING_KEYCHAIN, NOTARY_PROFILE (default drive-notary)
set -euo pipefail

: "${APPLE_ID:?APPLE_ID is not set for this environment}"
: "${APPLE_TEAM_ID:?APPLE_TEAM_ID is not set for this environment}"
: "${APPLE_APP_PASSWORD:?APPLE_APP_PASSWORD is not set for this environment}"
: "${SIGNING_KEYCHAIN:?SIGNING_KEYCHAIN is required (run macos-import-certificate.sh first)}"
profile="${NOTARY_PROFILE:-drive-notary}"

# The sleep keeps stdin open until notarytool has read the line; `script` ends as soon as stdin closes.
{ printf "%s\n" "$APPLE_APP_PASSWORD"; sleep 2; } |
  script -q /dev/null xcrun notarytool store-credentials "$profile" \
    --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" --keychain "$SIGNING_KEYCHAIN" > /dev/null

# script's exit status is not reliable across macOS versions, so confirm the profile can be used.
xcrun notarytool history --keychain-profile "$profile" --keychain "$SIGNING_KEYCHAIN" --output-format json > /dev/null
echo "notary credentials stored as profile ${profile}"
