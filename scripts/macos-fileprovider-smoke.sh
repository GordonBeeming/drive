#!/usr/bin/env bash
# End-to-end check of the macOS File Provider adapter on a real Mac, with no API: it builds Drive.app, registers its
# extension, runs the sync daemon with the File Provider adapter against the engine's in-memory fake server (plus a
# second "other machine" device on the same mount), adds a domain, and drives it with ordinary shell commands the way
# an app would. Each check prints PASS or FAIL with what was measured; the exit status is non-zero if any failed.
#
# usage: macos-fileprovider-smoke.sh [--skip-build]
# Env:   SMOKE_MOUNT     mount and domain name (default DriveTest). The first time any app reads a new File Provider
#                        domain macOS asks the user for consent and the read waits for the answer, so unattended runs
#                        need a name that has been approved before.
#        SMOKE_WAIT      seconds a check waits for the extension to report a change (default 300; a new file can take
#                        the system minutes to notice)
#        SMOKE_KEEP=1    leave the work directory and log in place
#
# Needs macos/Local.xcconfig (git-ignored, see Local.xcconfig.example) and the Drive extension enabled once under
# System Settings > General > Login Items & Extensions > File Providers. The script registers the extension with
# pluginkit and never removes the registration or touches that toggle.
set -uo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

# Opening a placeholder from a shell that was started by some automation tools fails with EDEADLK, because they turn
# dataless-file materialisation off for the process tree. Everything below runs with it switched back on.
if [[ -z "${DRIVE_SMOKE_MATERIALIZE:-}" ]]; then
  DRIVE_SMOKE_MATERIALIZE=1 exec python3 -I "$root/scripts/macos-materialize-exec.py" bash "${BASH_SOURCE[0]}" "$@"
fi

skip_build=0
[[ "${1:-}" == "--skip-build" ]] && skip_build=1

mount_name="${SMOKE_MOUNT:-DriveTest}"
wait_secs="${SMOKE_WAIT:-300}"
app="$root/macos/build/Build/Products/Debug/Drive.app"
drive_bin="$app/Contents/MacOS/Drive"
host_dll_dir="$root/tests/Drive.Sync.FileProvider.Host/bin/Debug/net11.0"
work="$(mktemp -d /tmp/drive-smoke.XXXXXX)"
link="$work/link"
ctl_sock="$work/ctl.sock"
host_out="$work/host.out"
export DRIVE_TEST_LOG="$work/daemon.log"

pass=0
fail=0
latencies=()

# ---------------------------------------------------------------------------------------------------------------
# helpers

now_ms() { perl -MTime::HiRes=time -e 'printf "%d\n", time*1000'; }

# run_t <seconds> <command...>: a command that is stopped if it takes longer.
run_t() { local s="$1"; shift; perl -e 'alarm shift; exec @ARGV' "$s" "$@"; }

ctl() { printf '%s\n' "$*" | nc -U "$ctl_sock"; }

check() { # check <id> <ok 0|1> <message>
  if [[ "$2" == 0 ]]; then
    echo "PASS $1: $3"
    pass=$((pass + 1))
  else
    echo "FAIL $1: $3"
    fail=$((fail + 1))
  fi
}

dataless() { ls -lO "$1" 2>/dev/null | grep -q dataless; }

sha() { shasum -a 256 "$1" | cut -c1-16; }

# server_commit_ms <path> <version>: when the fake server recorded that version (from the host's own log), or empty.
server_commit_ms() { grep -E "^SERVER [0-9]+ $1 version=$2 " "$host_out" | tail -1 | awk '{print $2}'; }

# wait_commit <path> <version> <t0_ms> <timeout>: waits for the version and prints the seconds since t0, or nothing.
wait_commit() {
  local end=$(( $(date +%s) + $4 )) at
  while (( $(date +%s) < end )); do
    at="$(server_commit_ms "$1" "$2")"
    if [[ -n "$at" ]]; then
      awk -v a="$at" -v b="$3" 'BEGIN { printf "%.1f", (a - b) / 1000 }'
      return 0
    fi
    sleep 0.1
  done
  return 1
}

wait_until() { # wait_until <timeout> <command...>
  local end=$(( $(date +%s) + $1 )); shift
  while (( $(date +%s) < end )); do
    if "$@"; then return 0; fi
    sleep 0.25
  done
  return 1
}

server_sha() { ctl "server-file $1" | sed -n 's/.* sha=\([0-9a-f]*\).*/\1/p'; }
server_absent() { ctl "server-file $1" | grep -q " absent"; }
server_has_path() { ctl server-paths | tr ' ' '\n' | grep -qx "$1"; }

cleanup() {
  local rc=$?
  echo "-- cleaning up"
  if [[ -S "$ctl_sock" ]]; then ctl quit >/dev/null 2>&1 || true; fi
  [[ -n "${host_pid:-}" ]] && { kill "$host_pid" 2>/dev/null; wait "$host_pid" 2>/dev/null; }
  pkill -f "MacOS/Drive helper --socket" 2>/dev/null
  run_t 90 "$drive_bin" remove-domain "$mount_name" >/dev/null 2>&1
  rm -f "$link"
  if [[ "${SMOKE_KEEP:-}" == 1 ]]; then echo "work directory kept: $work"; else rm -rf "$work"; fi
  echo "-- done (plugin registration and the File Providers toggle were left alone)"
  exit $rc
}
trap cleanup EXIT

# ---------------------------------------------------------------------------------------------------------------
# build and register

if [[ ! -f macos/Local.xcconfig ]]; then
  echo "macos/Local.xcconfig is missing; copy macos/Local.xcconfig.example and fill in the team id." >&2
  exit 66
fi

if (( skip_build == 0 )); then
  echo "== building Drive.app (Debug, signed with the development identity from Local.xcconfig)"
  (cd macos && xcodegen generate --quiet && xcodebuild -project Drive.xcodeproj -scheme Drive -configuration Debug \
    -derivedDataPath build build 2>&1 | grep -E "error:|BUILD (SUCCEEDED|FAILED)") || exit 1
  echo "== building the test host"
  dotnet build tests/Drive.Sync.FileProvider.Host -c Debug --nologo -v q 2>&1 | grep -E "error|Warn|Elapsed" || true
fi
[[ -x "$drive_bin" ]] || { echo "$drive_bin was not built" >&2; exit 1; }
pluginkit -a "$app/Contents/PlugIns/DriveFileProvider.appex"

echo "== removing a leftover domain named $mount_name, if any"
run_t 90 "$drive_bin" remove-domain "$mount_name" 2>&1 | sed 's/^/   /'

echo "== starting the daemon (File Provider adapter, fake server, second device)"
"$host_dll_dir/Drive.Sync.FileProvider.Host" --work "$work" --link "$link" --mount "$mount_name" --host-app "$app" > "$host_out" 2>&1 &
host_pid=$!
if ! wait_until 90 grep -q READY "$host_out"; then
  echo "the daemon did not become ready; its output:" >&2
  cat "$host_out" >&2
  exit 1
fi
echo "   ready; $mount_name is linked at $link"

# ---------------------------------------------------------------------------------------------------------------
# checks

echo "== 1. placeholders list"
t0="$(now_ms)"
ctl "seed hello.txt 5000 1" > /dev/null
ctl "seed docs/guide.md 1200 2" > /dev/null
listed() { [[ "$(stat -f %z "$link/hello.txt" 2>/dev/null)" == 5000 && -e "$link/docs/guide.md" ]]; }
if wait_until 90 listed; then
  ls -lO "$link/" "$link/docs/" | sed 's/^/   /'
  dataless "$link/hello.txt" && dataless "$link/docs/guide.md"
  check placeholders $? "hello.txt (5000 bytes) and docs/guide.md are dataless placeholders $(( $(now_ms) - t0 )) ms after the server got them"
else
  ls -lO "$link/" | sed 's/^/   /'
  check placeholders 1 "hello.txt did not show up as a 5000 byte placeholder with docs/guide.md within 90 s"
fi

echo "== 2. opening a placeholder hydrates it"
t0="$(now_ms)"
got="$(run_t 120 cat "$link/hello.txt" | shasum -a 256 | cut -c1-16)"
t1="$(now_ms)"
want="$(server_sha hello.txt)"
[[ "$got" == "$want" ]] && ! dataless "$link/hello.txt"
check open-hydrates $? "cat returned sha $got (server $want) in $(( t1 - t0 )) ms; file no longer dataless"

echo "== 3. a second device taking a file evicts it here"
ctl "seed take.txt 4000 3" > /dev/null
wait_until 60 test -e "$link/take.txt"
run_t 120 cat "$link/take.txt" > /dev/null
t0="$(now_ms)"
ctl "b-pull take.txt" > /dev/null
if wait_until 120 dataless "$link/take.txt"; then
  check taken-evicts 0 "take.txt went back to a placeholder $(( ($(now_ms) - t0) )) ms after the other device took it"
else
  check taken-evicts 1 "take.txt stayed on disk 120 s after the other device took it"
fi

echo "== 4. an edit here uploads"
ctl "seed edit.txt 3000 4" > /dev/null
wait_until 60 test -e "$link/edit.txt"
run_t 120 cat "$link/edit.txt" > /dev/null
sleep 3

t0="$(now_ms)"; echo "appended by a shell" >> "$link/edit.txt"
if s="$(wait_commit edit.txt 2 "$t0" "$wait_secs")"; then
  [[ "$(server_sha edit.txt)" == "$(sha "$link/edit.txt")" ]]
  check edit-append $? "shell append reached the server as version 2 after $s s"; latencies+=("shell append -> upload: $s s")
else
  check edit-append 1 "shell append did not reach the server within $wait_secs s"
fi

t0="$(now_ms)"; printf 'saved the way an editor does\n' > "$link/.edit.txt.tmp" && mv "$link/.edit.txt.tmp" "$link/edit.txt"
if s="$(wait_commit edit.txt 3 "$t0" "$wait_secs")"; then
  [[ "$(server_sha edit.txt)" == "$(sha "$link/edit.txt")" ]]
  check edit-atomic-save $? "write-temp-then-rename save reached the server as version 3 after $s s"; latencies+=("atomic save -> upload: $s s")
else
  check edit-atomic-save 1 "atomic save did not reach the server within $wait_secs s"
fi

printf 'replacement content for cp\n' > "$work/cp-source.txt"
t0="$(now_ms)"; cp "$work/cp-source.txt" "$link/edit.txt"
if s="$(wait_commit edit.txt 4 "$t0" "$wait_secs")"; then
  [[ "$(server_sha edit.txt)" == "$(sha "$link/edit.txt")" ]]
  check edit-cp $? "cp over the file reached the server as version 4 after $s s"; latencies+=("cp over -> upload: $s s")
else
  check edit-cp 1 "cp over the file did not reach the server within $wait_secs s"
fi

echo "   waiting 30 s for the system's own report of those edits (it must not upload them again)"
sleep 30
v="$(ctl "server-file edit.txt" | sed -n 's/.*version=\([0-9]*\).*/\1/p')"
[[ "$v" == 4 ]]
check edit-no-double-upload $? "after the system reported the same edits the server is still at version $v"

echo "== 5. a new file uploads"
t0="$(now_ms)"; printf 'a brand new file\n' > "$link/newfile.txt"
if s="$(wait_commit newfile.txt 1 "$t0" "$wait_secs")"; then
  [[ "$(server_sha newfile.txt)" == "$(sha "$link/newfile.txt")" ]]
  check new-file $? "newfile.txt reached the server after $s s"; latencies+=("new file -> upload: $s s")
else
  check new-file 1 "newfile.txt did not reach the server within $wait_secs s"
fi

echo "== 6. delete and rename propagate"
printf 'to be renamed\n' > "$link/rename-me.txt"
wait_commit rename-me.txt 1 "$(now_ms)" "$wait_secs" > /dev/null
t0="$(now_ms)"; mv "$link/rename-me.txt" "$link/renamed.txt"
if wait_until "$wait_secs" server_has_path renamed.txt && wait_until 30 server_absent rename-me.txt; then
  s="$(awk -v a="$(now_ms)" -v b="$t0" 'BEGIN { printf "%.1f", (a - b) / 1000 }')"
  check rename $? "rename reached the server within $s s"; latencies+=("rename -> server: <= $s s")
else
  check rename 1 "rename did not reach the server within $wait_secs s"
fi
t0="$(now_ms)"; rm "$link/newfile.txt"
if wait_until "$wait_secs" server_absent newfile.txt; then
  s="$(awk -v a="$(now_ms)" -v b="$t0" 'BEGIN { printf "%.1f", (a - b) / 1000 }')"
  check delete $? "delete reached the server within $s s"; latencies+=("delete -> server: <= $s s")
else
  check delete 1 "delete did not reach the server within $wait_secs s"
fi

echo "== 7. opening one file in a tree with a .git marker hydrates the tree"
ctl "seed tree/.git/HEAD 40 5" > /dev/null
for f in a b c d; do ctl "seed tree/src/$f.txt 2000 6" > /dev/null; done
ctl "seed tree/README.md 900 7" > /dev/null
wait_until 60 test -e "$link/tree/src/d.txt"
run_t 120 cat "$link/tree/src/a.txt" > /dev/null
all_hydrated() { for p in .git/HEAD src/b.txt src/c.txt src/d.txt README.md; do dataless "$link/tree/$p" && return 1; done; return 0; }
t0="$(now_ms)"
if wait_until 120 all_hydrated; then
  check tree-hydrates 0 "after opening tree/src/a.txt the other 5 files were on disk $(( $(now_ms) - t0 )) ms later"
else
  check tree-hydrates 1 "the rest of the tree is still dataless: $(ls -lO "$link/tree/src" "$link/tree" | grep -c dataless) entries"
fi

echo "== 8. evict returns a file to a placeholder"
ctl "seed evict.txt 2500 8" > /dev/null
wait_until 60 test -e "$link/evict.txt"
run_t 120 cat "$link/evict.txt" > /dev/null
sleep 2
t0="$(now_ms)"
ctl "a-evict evict.txt" | sed 's/^/   /'
if wait_until 60 dataless "$link/evict.txt"; then
  check evict 0 "evict.txt is a placeholder again $(( $(now_ms) - t0 )) ms after the request; size still $(stat -f %z "$link/evict.txt")"
else
  check evict 1 "evict.txt is still on disk after the evict request"
fi

echo "== 9. a file with an upload pending on another device fails to open"
ctl "seed busy.bin 3145728 9" > /dev/null
wait_until 60 test -e "$link/busy.bin"
ctl "b-pull busy.bin" > /dev/null
ctl "block-b-uploads" > /dev/null
ctl "b-write busy.bin 3145728 10" > /dev/null
sleep 5
err="$(run_t 60 cat "$link/busy.bin" 2>&1 >/dev/null)"
rc=$?
echo "   cat exit status $rc: $err"
[[ $rc != 0 ]] && dataless "$link/busy.bin"
check pending-upload $? "cat failed (status $rc) and busy.bin stayed a placeholder: ${err:-no message}"
grep -E "pending_upload|PendingUpload" "$DRIVE_TEST_LOG" | tail -1 | cut -c1-160 | sed 's/^/   daemon log: /'
ctl "release-b-uploads" > /dev/null
if wait_commit busy.bin 2 "$(now_ms)" 120 > /dev/null; then
  got="$(run_t 120 cat "$link/busy.bin" 2>/dev/null | shasum -a 256 | cut -c1-16)"
  [[ "$got" == "$(server_sha busy.bin)" ]]
  check pending-upload-retry $? "after the other device's upload committed the file opens (sha $got)"
else
  check pending-upload-retry 1 "the other device's upload never committed"
fi

echo "== 10. detach removes the domain and the link, and a later attach lists the server again"
ctl "a-detach force" | sed 's/^/   /'
domains="$("$drive_bin" list-domains 2>&1)"
[[ ! -e "$link" && ! -L "$link" ]] && ! grep -q "^$mount_name" <<< "$domains"
check detach $? "link gone: $([[ ! -e "$link" && ! -L "$link" ]] && echo yes || echo no); domain listed: $(grep -c "^$mount_name" <<< "$domains")"
commits_before="$(grep -c '^SERVER' "$host_out")"
ctl "a-attach" | sed 's/^/   /'
if wait_until 90 test -e "$link/hello.txt"; then
  [[ "$(grep -c '^SERVER' "$host_out")" == "$commits_before" ]] && dataless "$link/hello.txt"
  check reattach $? "hello.txt is a placeholder again and nothing was uploaded by re-attaching"
else
  check reattach 1 "hello.txt did not show up after re-attaching"
fi

# ---------------------------------------------------------------------------------------------------------------
echo
echo "== latencies measured on this run"
for l in "${latencies[@]}"; do echo "   $l"; done
echo "== $pass passed, $fail failed"
(( fail == 0 ))
