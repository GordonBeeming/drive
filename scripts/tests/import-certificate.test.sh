#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"

if [[ "$(uname)" != Darwin || ! -x /usr/bin/openssl ]]; then
  echo "skip: macOS only (uses the system security tool and LibreSSL)"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/runner"

# Records every command line of security and openssl, then runs the real tool.
for tool in security openssl; do
  real="$(command -v -p "$tool" || true)"
  [[ "$tool" == openssl ]] && real=/usr/bin/openssl
  cat > "$work/bin/$tool" << STUB
#!/usr/bin/env bash
echo "$tool \$*" >> "$work/argv.log"
exec "$real" "\$@"
STUB
  chmod +x "$work/bin/$tool"
done

# A throwaway self-signed certificate, so a real PKCS#12 goes through the real tools.
password="p12-pass-$$-x"
/usr/bin/openssl req -x509 -newkey rsa:2048 -nodes -keyout "$work/k.pem" -out "$work/c.pem" \
  -subj "/CN=Developer ID Application: Throwaway (TEST000000)" -days 1 2> /dev/null
PASSWORD="$password" /usr/bin/openssl pkcs12 -export -inkey "$work/k.pem" -in "$work/c.pem" \
  -out "$work/cert.p12" -passout env:PASSWORD
base64 < "$work/cert.p12" | tr -d '\n' > "$work/cert.b64"

run() { # password
  : > "$work/argv.log"
  : > "$work/github_env"
  out="$(env PATH="$work/bin:$PATH" OPENSSL="$work/bin/openssl" RUNNER_TEMP="$work/runner" GITHUB_ENV="$work/github_env" \
    CERTIFICATE_BASE64="$(cat "$work/cert.b64")" CERTIFICATE_PASSWORD="$1" \
    bash "$here/../macos-import-certificate.sh" 2>&1)"
  code=$?
  argv="$(cat "$work/argv.log")"
  keychain="$work/runner/drive-signing.keychain-db"
}
cleanup() { [[ -e "$keychain" ]] && /usr/bin/security delete-keychain "$keychain" > /dev/null 2>&1; true; }

run "$password"
# The throwaway certificate is not trusted, so the script's last check (a valid Developer ID identity) fails;
# what matters here is that the key and certificate went in and no secret was on a command line.
assert_contains "import: key and certificate imported" "$out" "1 key imported"
assert_contains "import: the keychain is recorded for cleanup" "$(cat "$work/github_env")" "SIGNING_KEYCHAIN=$keychain"
assert_contains "import: the identity is in the keychain" "$(/usr/bin/security find-identity -p basic "$keychain" 2>&1)" "Developer ID Application: Throwaway"
assert_not_contains "import: password not in any command line" "$argv" "$password"
assert_not_contains "import: password not printed" "$out" "$password"
assert_contains "import: openssl reads the password from the environment" "$argv" "-passin env:CERTIFICATE_PASSWORD"
assert_not_contains "import: security is not given a passphrase" "$argv" " -P "
assert_eq "import: the key file is gone afterwards" "" "$(ls "$work/runner"/*.pem "$work/runner"/*.p12 2> /dev/null)"
cleanup

run "wrong-$password"
assert_eq "wrong password: exit 1" 1 "$code"
assert_contains "wrong password: says so" "$out" "could not read the .p12"
assert_not_contains "wrong password: nothing imported" "$argv" "security import"
assert_not_contains "wrong password: password not printed" "$out" "wrong-$password"
cleanup

finish
