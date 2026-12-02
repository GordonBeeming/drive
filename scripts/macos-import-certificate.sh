#!/usr/bin/env bash
# Imports the Developer ID certificate into a throwaway keychain and exports its location and the
# signing identity to later steps. Pair with macos-remove-keychain.sh in an always() step.
#
# Env: CERTIFICATE_BASE64, CERTIFICATE_PASSWORD, RUNNER_TEMP, GITHUB_ENV.
set -euo pipefail

: "${CERTIFICATE_BASE64:?DEVELOPER_ID_CERTIFICATE is not set for this environment}"
: "${CERTIFICATE_PASSWORD:?DEVELOPER_ID_PASSWORD is not set for this environment}"
: "${RUNNER_TEMP:?RUNNER_TEMP is required}"
: "${GITHUB_ENV:?GITHUB_ENV is required}"

umask 077
keychain="$RUNNER_TEMP/drive-signing.keychain-db"
keychain_password="$(openssl rand -hex 24)"
p12="$RUNNER_TEMP/drive-certificate.p12"
trap 'rm -f -- "$p12"' EXIT

printf '%s' "$CERTIFICATE_BASE64" | base64 --decode > "$p12"

security create-keychain -p "$keychain_password" "$keychain"
# Recorded before anything else can fail, so the always() cleanup step removes this keychain even when
# the import below does not succeed.
echo "SIGNING_KEYCHAIN=$keychain" >> "$GITHUB_ENV"
# Long lock timeout so the keychain does not lock mid-notarization.
security set-keychain-settings -lut 21600 "$keychain"
security unlock-keychain -p "$keychain_password" "$keychain"
# security accepts the .p12 passphrase only as -P on the command line or through a GUI prompt; it has no
# environment variable or stdin form. This is the one place a secret is an argument. The runner is
# ephemeral and runs one job, so nothing untrusted can inspect processes during this one command.
security import "$p12" -k "$keychain" -P "$CERTIFICATE_PASSWORD" -T /usr/bin/codesign
security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$keychain_password" "$keychain" > /dev/null

identity="$(security find-identity -v -p codesigning "$keychain" | awk '/Developer ID Application/ { print $2; exit }')"
if [[ -z "$identity" ]]; then
  echo "macos-import-certificate: no Developer ID Application identity in the certificate" >&2
  exit 1
fi

echo "SIGNING_IDENTITY=$identity" >> "$GITHUB_ENV"
security find-identity -v -p codesigning "$keychain" | sed 's/^/  /'
