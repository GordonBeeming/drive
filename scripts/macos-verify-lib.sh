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
