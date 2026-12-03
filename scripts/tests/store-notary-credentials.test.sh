#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"

if [[ "$(uname)" != Darwin ]]; then
  echo "skip: macOS only (uses the BSD pseudo-terminal behaviour)"
  exit 0
fi
if ! command -v expect > /dev/null; then
  echo "skip: expect is not installed"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"

# A stand-in notarytool that behaves like the real prompt in the ways that matter:
#   STUB_DELAY    seconds before it prompts; anything typed earlier is discarded, as a terminal may do
#   STUB_MODE     prompt (default), silent (never prompts), early-exit (ends before prompting), fail (exits 1 after the password)
# It records its arguments, so the test can prove the password never appeared in them.
cat > "$work/bin/xcrun" << 'STUB'
#!/usr/bin/env bash
echo "$*" >> "$STUB_ARGS"
[[ "$2" == store-credentials ]] || exit 0
case "${STUB_MODE:-prompt}" in
  silent) sleep 30; exit 0 ;;
  early-exit) echo "Error: network unreachable"; exit 1 ;;
esac
sleep "${STUB_DELAY:-0}"
# Discard whatever arrived before the prompt, like a terminal that flushes input when it is reconfigured.
while IFS= read -r -t 0.2 _ < /dev/tty; do :; done
printf 'Password for %s: ' "$APPLE_ID" > /dev/tty
read -rs pw < /dev/tty
printf '%s' "$pw" > "$STUB_READ"
[[ "${STUB_MODE:-prompt}" == fail ]] && { echo "Error: invalid credentials ($pw)"; exit 1; }
exit 0
STUB
chmod +x "$work/bin/xcrun"

secret="s3cret-app-password-$$"
store() { # env assignments...
  : > "$work/args.log"
  rm -f "$work/read.txt"
  out="$(env PATH="$work/bin:$PATH" STUB_ARGS="$work/args.log" STUB_READ="$work/read.txt" \
    APPLE_ID=a@example.com APPLE_TEAM_ID=ABCDE12345 APPLE_APP_PASSWORD="$secret" SIGNING_KEYCHAIN="$work/kc" \
    NOTARY_PROMPT_TIMEOUT=4 NOTARY_STORE_TIMEOUT=10 "$@" \
    bash "$here/../macos-store-notary-credentials.sh" 2>&1)"
  code=$?
  args="$(cat "$work/args.log")"
}

store
assert_eq "store: exit 0" 0 "$code"
assert_eq "store: password reached the prompt" "$secret" "$(cat "$work/read.txt" 2> /dev/null)"
assert_not_contains "store: password not in any argument" "$args" "$secret"
assert_not_contains "store: password not printed" "$out" "$secret"
assert_contains "store: profile verified afterwards" "$args" "history --keychain-profile drive-notary"

# A prompt that appears after a delay still gets the password: it is written when the prompt shows, not on a timer.
store STUB_DELAY=2
assert_eq "late prompt: exit 0" 0 "$code"
assert_eq "late prompt: password reached the prompt" "$secret" "$(cat "$work/read.txt" 2> /dev/null)"

store STUB_MODE=silent
assert_eq "no prompt: exit 3" 3 "$code"
assert_contains "no prompt: says so" "$out" "no password prompt"
assert_not_contains "no prompt: no history check ran" "$args" "history"

store STUB_MODE=early-exit
assert_eq "exit before the prompt: exit 4" 4 "$code"
assert_contains "exit before the prompt: shows the output" "$out" "network unreachable"

store STUB_MODE=fail
assert_eq "notarytool fails after the password: exit 6" 6 "$code"
assert_not_contains "notarytool fails after the password: password masked" "$out" "$secret"
assert_contains "notarytool fails after the password: output shown" "$out" "invalid credentials"
assert_not_contains "notarytool fails after the password: no history check ran" "$args" "history"

finish
