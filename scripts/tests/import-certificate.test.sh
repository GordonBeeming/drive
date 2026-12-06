#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
# shellcheck source=../macos-keychain-lib.sh
source "$here/../macos-keychain-lib.sh"

if [[ "$(uname)" != Darwin || ! -x /usr/bin/openssl ]]; then
  echo "skip: macOS only (uses the system security tool and LibreSSL)"
  exit 0
fi

# This test edits the user's keychain search list, so two runs at once would trample each other.
if [[ -z "${DRIVE_KEYCHAIN_TEST_LOCKED:-}" ]]; then
  exec env DRIVE_KEYCHAIN_TEST_LOCKED=1 lockf /tmp/drive-keychain-search-list.lock bash "$0" "$@"
fi

work="$(mktemp -d)"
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
cat > "$work/cert.cnf" << 'CNF'
[req]
distinguished_name = dn
x509_extensions = ext
prompt = no
[dn]
CN = Developer ID Application: Throwaway (TEST000000)
[ext]
keyUsage = critical, digitalSignature
extendedKeyUsage = critical, codeSigning
CNF
/usr/bin/openssl req -x509 -newkey rsa:2048 -nodes -keyout "$work/k.pem" -out "$work/c.pem" \
  -config "$work/cert.cnf" -days 1 2> /dev/null
PASSWORD="$password" /usr/bin/openssl pkcs12 -export -inkey "$work/k.pem" -in "$work/c.pem" \
  -out "$work/cert.p12" -passout env:PASSWORD
base64 < "$work/cert.p12" | tr -d '\n' > "$work/cert.b64"

# The user search list cannot be redirected to a private HOME (the preferences are written by a daemon),
# so the test edits the real one and puts it back on exit. It starts with a keychain whose path has a
# space, to prove the entries already there survive; the default keychain is only read, never changed.
# The snapshot is read before anything is installed or changed: a failed read must not leave an empty
# snapshot behind for the exit trap to write over the real list.
if ! snapshot="$(user_keychains)"; then
  echo "FAIL could not read the user keychain search list; nothing was changed" >&2
  exit 1
fi
original_list=()
while IFS= read -r entry; do [[ -z "$entry" ]] || original_list+=("$entry"); done <<< "$snapshot"
restore_list() { /usr/bin/security list-keychains -d user -s ${original_list[@]+"${original_list[@]}"}; }
trap 'restore_list; rm -rf -- "$work"' EXIT
existing="$work/dir with space/existing.keychain-db"
mkdir -p "$work/dir with space"
/usr/bin/security create-keychain -p existing "$existing"
keychain_list_add "$existing"
list_before="$(/usr/bin/security list-keychains -d user)"
default_before="$(/usr/bin/security default-keychain -d user 2>&1)"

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

# The throwaway certificate is untrusted, so the script found no valid identity; ask for it without -v.
identity="$(/usr/bin/security find-identity -p codesigning "$keychain" | awk '/Developer ID Application/ { print $2; exit }')"
list_during="$(/usr/bin/security list-keychains -d user)"
assert_contains "search list: the signing keychain is on it" "$list_during" "$keychain"
assert_contains "search list: the existing keychain (path with a space) is still on it" "$list_during" "$existing"
assert_eq "search list: the default keychain is unchanged" "$default_before" "$(/usr/bin/security default-keychain -d user 2>&1)"

# codesign reaches the identity only through the search list; --keychain narrows it, as the sign script does.
cp /usr/bin/true "$work/tool"
sign_out="$(/usr/bin/codesign --force --options runtime --timestamp=none --keychain "$keychain" --sign "$identity" "$work/tool" 2>&1)"
assert_eq "codesign: signs with the imported identity through --keychain" 0 "$?"
verify_out="$(/usr/bin/codesign --verify --strict --verbose=2 "$work/tool" 2>&1)"
assert_eq "codesign: the signature verifies" 0 "$?"
assert_contains "codesign: the signature is the imported certificate's" "$(/usr/bin/codesign -dvv "$work/tool" 2>&1)" "Authority=Developer ID Application: Throwaway"
: "$sign_out" "$verify_out"

env SIGNING_KEYCHAIN="$keychain" bash "$here/../macos-remove-keychain.sh"
assert_eq "remove: exits 0" 0 "$?"
assert_eq "remove: the search list is as it was" "$list_before" "$(/usr/bin/security list-keychains -d user)"
assert_eq "remove: the default keychain is unchanged" "$default_before" "$(/usr/bin/security default-keychain -d user 2>&1)"
assert_eq "remove: the keychain file is gone" "no" "$([[ -e "$keychain" ]] && echo yes || echo no)"
env SIGNING_KEYCHAIN="$keychain" bash "$here/../macos-remove-keychain.sh"
assert_eq "remove: running it again is harmless" 0 "$?"
cleanup

run "wrong-$password"
assert_eq "wrong password: exit 1" 1 "$code"
assert_contains "wrong password: says so" "$out" "could not read the .p12"
assert_not_contains "wrong password: nothing imported" "$argv" "security import"
assert_not_contains "wrong password: password not printed" "$out" "wrong-$password"
assert_eq "wrong password: the keychain is on the list for cleanup to remove" 1 "$(/usr/bin/security list-keychains -d user | grep -c drive-signing)"
env SIGNING_KEYCHAIN="$keychain" bash "$here/../macos-remove-keychain.sh"
assert_eq "wrong password: cleanup restores the search list" "$list_before" "$(/usr/bin/security list-keychains -d user)"
cleanup

# A failed read of the search list must stop everything before any write. The stand-in security fails
# `list-keychains -d user` and records any `-s` it is given, which would be the damaging write.
mkdir -p "$work/failbin"
cat > "$work/failbin/security" << STUB
#!/usr/bin/env bash
echo "security \$*" >> "$work/fail.log"
if [[ "\$1" == list-keychains && "\$*" != *" -s "* ]]; then exit 1; fi
exec /usr/bin/security "\$@"
STUB
chmod +x "$work/failbin/security"
fake_keychain="$work/fake.keychain-db"
list_snapshot="$(/usr/bin/security list-keychains -d user)"

: > "$work/fail.log"
# shellcheck disable=SC2016 # the script text is for the inner bash
add_out="$(env PATH="$work/failbin:$PATH" bash -c 'source "$1"; keychain_list_add "$2"' _ "$here/../macos-keychain-lib.sh" "$fake_keychain" 2>&1)"
assert_eq "unreadable list, add: fails" 1 "$?"
assert_contains "unreadable list, add: says why" "$add_out" "could not read the user keychain search list"
assert_not_contains "unreadable list, add: nothing written" "$(cat "$work/fail.log")" " -s "
assert_eq "unreadable list, add: the list is untouched" "$list_snapshot" "$(/usr/bin/security list-keychains -d user)"

: > "$work/fail.log"
# shellcheck disable=SC2016 # the script text is for the inner bash
remove_out="$(env PATH="$work/failbin:$PATH" bash -c 'source "$1"; keychain_list_remove "$2"' _ "$here/../macos-keychain-lib.sh" "$existing" 2>&1)"
assert_eq "unreadable list, remove: fails" 1 "$?"
assert_contains "unreadable list, remove: says why" "$remove_out" "could not read the user keychain search list"
assert_not_contains "unreadable list, remove: nothing written" "$(cat "$work/fail.log")" " -s "
assert_eq "unreadable list, remove: the list is untouched" "$list_snapshot" "$(/usr/bin/security list-keychains -d user)"

: > "$work/fail.log"
env PATH="$work/failbin:$PATH" RUNNER_TEMP="$work/runner" GITHUB_ENV="$work/github_env" \
  CERTIFICATE_BASE64="$(cat "$work/cert.b64")" CERTIFICATE_PASSWORD="$password" \
  bash "$here/../macos-import-certificate.sh" > /dev/null 2>&1
assert_eq "unreadable list, import script: fails" 1 "$?"
assert_not_contains "unreadable list, import script: nothing written" "$(cat "$work/fail.log")" " -s "
assert_eq "unreadable list, import script: the list is untouched" "$list_snapshot" "$(/usr/bin/security list-keychains -d user)"
cleanup

finish
