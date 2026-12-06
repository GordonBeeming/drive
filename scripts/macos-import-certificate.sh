#!/usr/bin/env bash
# Imports the Developer ID certificate into a throwaway keychain and exports its location and the
# signing identity to later steps. Pair with macos-remove-keychain.sh in an always() step.
#
# Env: CERTIFICATE_BASE64, CERTIFICATE_PASSWORD, RUNNER_TEMP, GITHUB_ENV; OPENSSL overrides the openssl used for the .p12.
set -euo pipefail

# shellcheck source=macos-keychain-lib.sh
# shellcheck source-path=SCRIPTDIR
source "$(dirname "${BASH_SOURCE[0]}")/macos-keychain-lib.sh"

: "${CERTIFICATE_BASE64:?DEVELOPER_ID_CERTIFICATE is not set for this environment}"
: "${CERTIFICATE_PASSWORD:?DEVELOPER_ID_PASSWORD is not set for this environment}"
: "${RUNNER_TEMP:?RUNNER_TEMP is required}"
: "${GITHUB_ENV:?GITHUB_ENV is required}"

umask 077
keychain="$RUNNER_TEMP/drive-signing.keychain-db"
keychain_password="$(openssl rand -hex 24)"
p12="$RUNNER_TEMP/drive-certificate.p12"
pem="$RUNNER_TEMP/drive-identity.pem"
# The system LibreSSL, on every macOS image, reads both the legacy and the modern .p12 encodings.
openssl_bin="${OPENSSL:-/usr/bin/openssl}"
trap 'rm -f -- "$p12" "$pem"' EXIT

printf '%s' "$CERTIFICATE_BASE64" | base64 --decode > "$p12"

security create-keychain -p "$keychain_password" "$keychain"
# Recorded before anything else can fail, so the always() cleanup step removes this keychain even when
# the import below does not succeed.
echo "SIGNING_KEYCHAIN=$keychain" >> "$GITHUB_ENV"
# Long lock timeout so the keychain does not lock mid-notarization.
security set-keychain-settings -lut 21600 "$keychain"
security unlock-keychain -p "$keychain_password" "$keychain"
# codesign finds the identity through the user search list, so the keychain joins it, after the entries
# already there. The default keychain is left alone; macos-remove-keychain.sh takes this entry back off.
keychain_list_add "$keychain"

# `security import` takes a .p12 passphrase only as -P on its command line (or a GUI prompt), so the
# real one never goes near it. openssl reads it from the environment and writes the key and the
# certificates as one PEM file, which `security import` takes with no passphrase at all. Re-wrapping
# into a .p12 with an empty passphrase does not work: macOS rejects it with "MAC verification failed".
# The PEM holds the unencrypted key, so it is written 0600 and removed on exit, like the .p12 itself.
"$openssl_bin" pkcs12 -in "$p12" -passin env:CERTIFICATE_PASSWORD -nodes -out "$pem" 2> /dev/null ||
  {
    echo "macos-import-certificate: could not read the .p12 (wrong password or not a PKCS#12 file)" >&2
    exit 1
  }
security import "$pem" -k "$keychain" -T /usr/bin/codesign
security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$keychain_password" "$keychain" > /dev/null

identity="$(security find-identity -v -p codesigning "$keychain" | awk '/Developer ID Application/ { print $2; exit }')"
if [[ -z "$identity" ]]; then
  echo "macos-import-certificate: no Developer ID Application identity in the certificate" >&2
  exit 1
fi

echo "SIGNING_IDENTITY=$identity" >> "$GITHUB_ENV"
security find-identity -v -p codesigning "$keychain" | sed 's/^/  /'
