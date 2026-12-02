#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"

if [[ "$(uname)" != Darwin ]]; then
  echo "skip: macOS only (uses BSD script)"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"

# A stand-in notarytool that asks for the password on the terminal like the real one, and records
# its arguments so the test can prove the password never appeared in them.
cat > "$work/bin/xcrun" <<'STUB'
#!/usr/bin/env bash
echo "$*" >> "$STUB_ARGS"
if [[ "$2" == store-credentials ]]; then
  read -rs pw < /dev/tty
  printf '%s' "$pw" > "$STUB_READ"
fi
STUB
chmod +x "$work/bin/xcrun"

secret="s3cret-app-password-$$"
out="$(env PATH="$work/bin:$PATH" STUB_ARGS="$work/args.log" STUB_READ="$work/read.txt" \
  APPLE_ID=a@example.com APPLE_TEAM_ID=ABCDE12345 APPLE_APP_PASSWORD="$secret" SIGNING_KEYCHAIN="$work/kc" \
  bash "$here/../macos-store-notary-credentials.sh" 2>&1)"
assert_eq "store: exit 0" 0 $?
assert_eq "store: password reached the prompt" "$secret" "$(cat "$work/read.txt" 2> /dev/null)"
assert_not_contains "store: password not in any argument" "$(cat "$work/args.log")" "$secret"
assert_not_contains "store: password not printed" "$out" "$secret"
assert_contains "store: profile verified afterwards" "$(cat "$work/args.log")" "history --keychain-profile drive-notary"

finish
