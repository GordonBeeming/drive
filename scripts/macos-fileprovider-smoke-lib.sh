#!/usr/bin/env bash
# Helpers for macos-fileprovider-smoke.sh that do not need the real extension, so scripts/tests can exercise them.
#
# macOS asks the user before a process may read a File Provider domain's folder, and a refusal reaches the process as
# "Operation not permitted" (EPERM) on every list and read. That is a setting of this Mac, not a fault of the
# extension, and a read that was refused must never be scored as content that was wrong.

# The commands that list a folder and read a file; the tests put stand-ins here.
SMOKE_LS="${SMOKE_LS:-ls}"
SMOKE_CAT="${SMOKE_CAT:-cat}"

# Exit status for "this run tested nothing": the convention for a skipped test.
SMOKE_ACCESS_DENIED=77

# run_t <seconds> <command...>: a command that is stopped if it takes longer.
run_t() { local s="$1"; shift; perl -e 'alarm shift; exec @ARGV' "$s" "$@"; }

smoke_is_refusal() { [[ "$1" == *"Operation not permitted"* ]]; }

smoke_access_denied_message() { # <path>
  echo "macOS denied this process access to the File Provider mount at $1 (Operation not permitted), so nothing was tested. Allow the app running this script under System Settings > Privacy & Security > Files & Folders (or give it Full Disk Access) and run it again."
}

# smoke_require_access <dir>: lists the mount once. Returns SMOKE_ACCESS_DENIED, after saying why on stderr, when macOS
# refuses this process the folder; 0 when it can be listed; 1 for any other failure, with the error on stderr.
smoke_require_access() {
  local err rc
  err="$("$SMOKE_LS" "$1" 2>&1 >/dev/null)"
  rc=$?
  if smoke_is_refusal "$err"; then
    smoke_access_denied_message "$1" >&2
    return "$SMOKE_ACCESS_DENIED"
  fi

  if (( rc != 0 )); then
    echo "could not list the mount at $1: $err" >&2
    return 1
  fi

  return 0
}

# smoke_read <timeout> <path> <out>: reads a file into <out>. Sets SMOKE_READ_ERR to what the read printed on stderr.
# Returns 0 when the read succeeded, SMOKE_ACCESS_DENIED when macOS refused it, and the read's own status otherwise.
smoke_read() {
  local errfile rc
  errfile="$(mktemp)"
  run_t "$1" "$SMOKE_CAT" "$2" > "$3" 2> "$errfile"
  rc=$?
  SMOKE_READ_ERR="$(cat "$errfile")"
  rm -f "$errfile"
  if (( rc != 0 )) && smoke_is_refusal "$SMOKE_READ_ERR"; then
    return "$SMOKE_ACCESS_DENIED"
  fi

  return "$rc"
}

# smoke_read_outcome <status>: the words a check uses for a read's status, so a refusal never reads as wrong content.
smoke_read_outcome() {
  case "$1" in
    0) echo "read" ;;
    "$SMOKE_ACCESS_DENIED") echo "refused by macOS (Operation not permitted)" ;;
    *) echo "failed with status $1" ;;
  esac
}
