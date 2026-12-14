#!/usr/bin/env bash
# Helpers for macos-verify.sh, kept apart so a test can run them without a notarized DMG.

# usage: has_hardened_runtime <signed path>
# The output is captured before it is searched: `codesign -dv | grep -q` lets grep leave at the first
# match, codesign then dies of SIGPIPE writing the rest, and under pipefail that reads as a failure
# for exactly the signatures that print the most (a universal binary).
has_hardened_runtime() {
  local details
  details="$(codesign -dv "$1" 2>&1)" || return 1
  [[ "$details" =~ flags=[^[:space:]]*\(([a-z,]*,)?runtime(,[a-z,]*)?\) ]]
}

# usage: verify_sqlite_library <Drive.app>
# The CLI's SQLite library has to be in the bundle, universal, signed and hardened like the CLI beside it.
verify_sqlite_library() {
  local sqlite="$1/Contents/Helpers/libe_sqlite3.dylib" archs want
  [[ -f "$sqlite" ]] || { echo "verify: $sqlite is missing" >&2; return 1; }
  archs="$(lipo -archs "$sqlite")" || { echo "verify: lipo could not read $sqlite" >&2; return 1; }
  for want in arm64 x86_64; do
    [[ " $archs " == *" $want "* ]] || { echo "verify: $sqlite is missing $want (has: $archs)" >&2; return 1; }
  done
  codesign --verify --strict --verbose=2 "$sqlite" || { echo "verify: $sqlite is not validly signed" >&2; return 1; }
  has_hardened_runtime "$sqlite" || { echo "verify: $sqlite lacks the hardened runtime flag" >&2; return 1; }
}
