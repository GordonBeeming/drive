#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
# shellcheck source=../macos-verify-lib.sh
source "$here/../macos-verify-lib.sh"

if [[ "$(uname)" != Darwin ]]; then
  echo "skip: macOS only (uses codesign)"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

# The release scripts run under pipefail, so the helper has to hold up under it. A universal binary
# prints the longest codesign output, which is the case the old pipe into `grep -q` got wrong.
cp /usr/bin/lipo "$work/thin"
/usr/bin/lipo -create "$work/thin" "$work/thin" -output "$work/universal" 2> /dev/null || cp "$work/thin" "$work/universal"
cp "$work/universal" "$work/hardened"
cp "$work/universal" "$work/plain"
codesign --force --options runtime --timestamp=none --sign - "$work/hardened" 2> /dev/null
codesign --force --timestamp=none --sign - "$work/plain" 2> /dev/null

# The SIGPIPE is a race between grep leaving and codesign finishing, so one pass can get lucky; the old
# pipe failed most of 5 passes, so repeat enough that it cannot slip through.
detected=0
for _ in $(seq 1 20); do
  has_hardened_runtime "$work/hardened" && detected=$((detected + 1))
done
assert_eq "hardened runtime: detected on every one of 20 passes" 20 "$detected"
has_hardened_runtime "$work/plain"
assert_eq "no hardened runtime: not detected" 1 "$?"
has_hardened_runtime "$work/missing"
assert_eq "missing path: not detected" 1 "$?"

finish
