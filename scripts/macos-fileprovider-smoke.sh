#!/usr/bin/env bash
# End-to-end check of the macOS File Provider adapter on a real Mac, with no API: it builds Drive.app, registers its
# extension, runs the sync daemon with the File Provider adapter against the engine's in-memory fake server (plus a
# second "other machine" device on the same mount), adds a domain, and drives it with ordinary shell commands the way
# an app would. Each check prints PASS or FAIL with what was measured; the exit status is non-zero if any failed, and
# 77 (nothing was tested) when macOS refuses this process access to the mount's folder.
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
cd "$root" || exit 66
# shellcheck source-path=SCRIPTDIR source=macos-fileprovider-smoke-lib.sh
source "$root/scripts/macos-fileprovider-smoke-lib.sh"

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

dataless() { [[ "$(stat -f %Sf "$1" 2>/dev/null)" == *dataless* ]]; }

count_dataless() { local n=0 f; for f in "$@"; do dataless "$f" && n=$((n + 1)); done; echo "$n"; }

sha() { shasum -a 256 "$1" | cut -c1-16; }

# hydrate <path>: opens a file the way an app would, to bring its content down. A read that fails says so, and a refusal
# by macOS is named as one, so the checks that follow are not read as the extension's fault.
hydrate() {
  smoke_read 120 "$1" /dev/null
  local rc=$?
  (( rc == 0 )) || echo "   reading $1 $(smoke_read_outcome "$rc"): ${SMOKE_READ_ERR:-no message}"
  return "$rc"
}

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
server_has_path() { ctl server-paths | sed 's/^OK //' | tr '|' '\n' | grep -qxF "$1"; }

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
# Domains are named after the mount here (the product names them after the mount id) so the consent macOS already
# recorded for this mount name still applies and nothing waits for an answer.
DRIVE_FILEPROVIDER_DOMAIN_IDS=name "$host_dll_dir/Drive.Sync.FileProvider.Host" --work "$work" --link "$link" --mount "$mount_name" --host-app "$app" > "$host_out" 2>&1 &
host_pid=$!
if ! wait_until 90 grep -q READY "$host_out"; then
  echo "the daemon did not become ready; its output:" >&2
  cat "$host_out" >&2
  exit 1
fi
echo "   ready; $mount_name is linked at $link"

# One look at the mount before anything is scored: when macOS refuses this process the folder every list and read fails
# the same way, and none of that says anything about the extension.
smoke_require_access "$link/"
access=$?
if (( access == SMOKE_ACCESS_DENIED )); then
  exit "$SMOKE_ACCESS_DENIED"
elif (( access != 0 )); then
  exit 1
fi

# SMOKE_ONLY=access prints which time values move when ordinary programs read a materialised file, then stops.
if [[ "${SMOKE_ONLY:-}" == access ]]; then
  real="$(cd -P "$link" && pwd -P)"
  probe="$real/probe.txt"
  cat > "$work/times.swift" <<'SWIFT'
import Foundation
let url = URL(fileURLWithPath: CommandLine.arguments[1])
let keys: Set<URLResourceKey> = [.contentAccessDateKey, .contentModificationDateKey, .attributeModificationDateKey]
guard let v = try? url.resourceValues(forKeys: keys) else { print("resourceValues failed"); exit(1) }
func e(_ d: Date?) -> String { d.map { String(Int($0.timeIntervalSince1970)) } ?? "nil" }
print("contentAccess=\(e(v.contentAccessDate)) contentMod=\(e(v.contentModificationDate))")
SWIFT
  swiftc -O -o "$work/times" "$work/times.swift" 2>&1 | head -3
  times() {
    echo "   $1: atime=$(stat -f %a "$probe") mtime=$(stat -f %m "$probe") $("$work/times" "$probe") lastused=$(mdls -raw -name kMDItemLastUsedDate "$probe" 2>&1 | head -1) now=$(date +%s)"
  }
  ctl "seed probe.txt 3000 11" > /dev/null
  wait_until 90 test "$(stat -f %z "$probe" 2>/dev/null)" = 3000
  times "placeholder"
  run_t 120 cat "$probe" > /dev/null; times "after first cat (hydrated)"
  sleep 20; times "20 s later, untouched"
  run_t 60 cat "$probe" > /dev/null; times "right after a second cat"
  sleep 20; run_t 60 cp "$probe" "$work/probe.copy"; times "right after cp"
  sleep 20; run_t 60 head -c 10 "$probe" > /dev/null; times "right after head"
  sleep 30; times "30 s later"
  if [[ "${SMOKE_PROBE_APP:-}" == 1 ]]; then
    # The first open also downloads the file; the later ones open a file that is already on disk.
    for n in 1 2 3; do
      sleep 20; open -g -a TextEdit "$probe"; sleep 10; times "TextEdit open $n"
      osascript -e 'tell application "TextEdit" to quit' 2>/dev/null
    done
    sleep 20; times "20 s after the last quit"
  fi
  echo "   requests the extension sent while the file was read and opened:"
  grep -E "Request [0-9]+ (modify|fetch)" "$DRIVE_TEST_LOG" | sed 's/^/     /' | cut -c1-200
  exit 0
fi

# ---------------------------------------------------------------------------------------------------------------
# checks

echo "== 1. placeholders list"
t0="$(now_ms)"
ctl "seed hello.txt 5000 1" > /dev/null
ctl "seed docs/guide.md 1200 2" > /dev/null
listed() { [[ "$(stat -f %z "$link/hello.txt" 2>/dev/null)" == 5000 && -e "$link/docs/guide.md" ]]; }
if wait_until 90 listed; then
  # shellcheck disable=SC2012 # a human-readable listing with the file flags, which find cannot print
  ls -lO "$link/" "$link/docs/" | sed 's/^/   /'
  rc=1; dataless "$link/hello.txt" && dataless "$link/docs/guide.md" && rc=0
  check placeholders "$rc" "hello.txt (5000 bytes) and docs/guide.md are dataless placeholders $(( $(now_ms) - t0 )) ms after the server got them"
else
  # shellcheck disable=SC2012 # same: a listing to read, not to parse
  ls -lO "$link/" | sed 's/^/   /'
  check placeholders 1 "hello.txt did not show up as a 5000 byte placeholder with docs/guide.md within 90 s"
fi

echo "== 2. opening a placeholder hydrates it"
t0="$(now_ms)"
smoke_read 120 "$link/hello.txt" "$work/hello.read"; read_rc=$?
t1="$(now_ms)"
want="$(server_sha hello.txt)"
if (( read_rc == 0 )); then
  got="$(sha "$work/hello.read")"
  rc=1; [[ "$got" == "$want" ]] && ! dataless "$link/hello.txt" && rc=0
  check open-hydrates "$rc" "cat returned sha $got (server $want) in $(( t1 - t0 )) ms; file no longer dataless"
else
  check open-hydrates 1 "the read was $(smoke_read_outcome "$read_rc"), so no content was compared: ${SMOKE_READ_ERR:-no message}"
fi

echo "== 2b. an empty file lists, opens and stays empty"
ctl "seed empty.txt 0 9" > /dev/null
rc=1
if wait_until 90 test -e "$link/empty.txt"; then
  # A read that fails also prints nothing, which would match the hash of an empty file, so the command's own status is required.
  empty_bytes="$work/empty.read"
  smoke_read 120 "$link/empty.txt" "$empty_bytes"; empty_read=$?
  empty_sha="$(shasum -a 256 < "$empty_bytes" | cut -c1-16)"
  empty_size="$(stat -f %z "$link/empty.txt" 2>/dev/null)"
  [[ "$empty_read" == 0 && "$empty_sha" == "$(printf '' | shasum -a 256 | cut -c1-16)" && "$empty_size" == 0 ]] && rc=0
fi
check empty-file-opens "$rc" "empty.txt listed, the read was $(smoke_read_outcome "${empty_read:-1}") with no bytes, size ${empty_size:-unknown}"

echo "== 3. a second device taking a file evicts it here"
ctl "seed take.txt 4000 3" > /dev/null
wait_until 60 test -e "$link/take.txt"
hydrate "$link/take.txt"
t0="$(now_ms)"
ctl "b-pull take.txt" > /dev/null
if wait_until 120 dataless "$link/take.txt"; then
  check taken-evicts 0 "take.txt went back to a placeholder $(( $(now_ms) - t0 )) ms after the other device took it"
else
  check taken-evicts 1 "take.txt stayed on disk 120 s after the other device took it"
fi

echo "== 4. an edit here uploads"
ctl "seed edit.txt 3000 4" > /dev/null
wait_until 60 test -e "$link/edit.txt"
hydrate "$link/edit.txt"
sleep 3

t0="$(now_ms)"; echo "appended by a shell" >> "$link/edit.txt"
if s="$(wait_commit edit.txt 2 "$t0" "$wait_secs")"; then
  rc=1; [[ "$(server_sha edit.txt)" == "$(sha "$link/edit.txt")" ]] && rc=0
  check edit-append "$rc" "shell append reached the server as version 2 after $s s"; latencies+=("shell append -> upload: $s s")
else
  check edit-append 1 "shell append did not reach the server within $wait_secs s"
fi

t0="$(now_ms)"; printf 'saved the way an editor does\n' > "$link/.edit.txt.tmp" && mv "$link/.edit.txt.tmp" "$link/edit.txt"
if s="$(wait_commit edit.txt 3 "$t0" "$wait_secs")"; then
  rc=1; [[ "$(server_sha edit.txt)" == "$(sha "$link/edit.txt")" ]] && rc=0
  check edit-atomic-save "$rc" "write-temp-then-rename save reached the server as version 3 after $s s"; latencies+=("atomic save -> upload: $s s")
else
  check edit-atomic-save 1 "atomic save did not reach the server within $wait_secs s"
fi

printf 'replacement content for cp\n' > "$work/cp-source.txt"
t0="$(now_ms)"; cp "$work/cp-source.txt" "$link/edit.txt"
if s="$(wait_commit edit.txt 4 "$t0" "$wait_secs")"; then
  rc=1; [[ "$(server_sha edit.txt)" == "$(sha "$link/edit.txt")" ]] && rc=0
  check edit-cp "$rc" "cp over the file reached the server as version 4 after $s s"; latencies+=("cp over -> upload: $s s")
else
  check edit-cp 1 "cp over the file did not reach the server within $wait_secs s"
fi

echo "   waiting 30 s for the system's own report of those edits (it must not upload them again)"
sleep 30
v="$(ctl "server-file edit.txt" | sed -n 's/.*version=\([0-9]*\).*/\1/p')"
rc=1; [[ "$v" == 4 ]] && rc=0
check edit-no-double-upload "$rc" "after the system reported the same edits the server is still at version $v"

echo "== 5. a new file uploads"
t0="$(now_ms)"; printf 'a brand new file\n' > "$link/newfile.txt"
if s="$(wait_commit newfile.txt 1 "$t0" "$wait_secs")"; then
  rc=1; [[ "$(server_sha newfile.txt)" == "$(sha "$link/newfile.txt")" ]] && rc=0
  check new-file "$rc" "newfile.txt reached the server after $s s"; latencies+=("new file -> upload: $s s")
else
  check new-file 1 "newfile.txt did not reach the server within $wait_secs s"
fi

echo "== 6. delete and rename propagate"
printf 'to be renamed\n' > "$link/rename-me.txt"
wait_commit rename-me.txt 1 "$(now_ms)" "$wait_secs" > /dev/null
t0="$(now_ms)"; mv "$link/rename-me.txt" "$link/renamed.txt"
if wait_until "$wait_secs" server_has_path renamed.txt && wait_until 30 server_absent rename-me.txt; then
  rc=1; s="$(awk -v a="$(now_ms)" -v b="$t0" 'BEGIN { printf "%.1f", (a - b) / 1000 }')" && rc=0
  check rename "$rc" "rename reached the server within $s s"; latencies+=("rename -> server: <= $s s")
else
  check rename 1 "rename did not reach the server within $wait_secs s"
fi
t0="$(now_ms)"; rm "$link/newfile.txt"
if wait_until "$wait_secs" server_absent newfile.txt; then
  rc=1; s="$(awk -v a="$(now_ms)" -v b="$t0" 'BEGIN { printf "%.1f", (a - b) / 1000 }')" && rc=0
  check delete "$rc" "delete reached the server within $s s"; latencies+=("delete -> server: <= $s s")
else
  check delete 1 "delete did not reach the server within $wait_secs s"
fi

echo "== 6b. deleting a folder does not take a child the system has not listed yet"
ctl "seed keepdir/old.txt 500 21" > /dev/null
wait_until 90 test -e "$link/keepdir/old.txt"
# The new child is added after the folder was listed and removed straight away, in one command, so the system has no
# chance to list it first. If it did list it the folder is not empty from its side and the check does not apply.
ctl "seed keepdir/late.txt 700 22" > /dev/null
if rm "$link/keepdir/old.txt" 2>/dev/null && rmdir "$link/keepdir" 2>/dev/null; then
  # Watches for 30 s for a delete that wrongly reached the server; reaching the timeout is the pass.
  rc=0; wait_until 30 server_absent keepdir/late.txt && rc=1
  if [[ "$rc" == 0 ]]; then
    check delete-keeps-unlisted-child 0 "keepdir/late.txt is still on the server 30 s after its parent folder was deleted here"
  else
    check delete-keeps-unlisted-child 1 "keepdir/late.txt, which the system had not been shown, was deleted from the server with its parent folder"
  fi
else
  echo "SKIP delete-keeps-unlisted-child: the system listed late.txt before the folder was removed, so the folder was not empty"
fi

echo "== 7. opening one file in a tree with a .git marker hydrates the tree"
ctl "seed tree/.git/HEAD 40 5" > /dev/null
for f in a b c d; do ctl "seed tree/src/$f.txt 2000 6" > /dev/null; done
ctl "seed tree/README.md 900 7" > /dev/null
wait_until 60 test -e "$link/tree/src/d.txt"
hydrate "$link/tree/src/a.txt"
all_hydrated() { for p in .git/HEAD src/b.txt src/c.txt src/d.txt README.md; do dataless "$link/tree/$p" && return 1; done; return 0; }
t0="$(now_ms)"
if wait_until 120 all_hydrated; then
  check tree-hydrates 0 "after opening tree/src/a.txt the other 5 files were on disk $(( $(now_ms) - t0 )) ms later"
else
  check tree-hydrates 1 "the rest of the tree is still dataless: $(count_dataless "$link/tree"/* "$link/tree/src"/*) entries"
fi

echo "== 8. evict returns a file to a placeholder"
ctl "seed evict.txt 2500 8" > /dev/null
wait_until 60 test -e "$link/evict.txt"
hydrate "$link/evict.txt"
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
smoke_read 60 "$link/busy.bin" /dev/null; cat_rc=$?
err="$SMOKE_READ_ERR"
echo "   the read was $(smoke_read_outcome "$cat_rc"): $err"
# The open must fail because the file is pending elsewhere; a refusal by macOS fails it too and proves nothing.
rc=1; [[ $cat_rc != 0 && $cat_rc != "$SMOKE_ACCESS_DENIED" ]] && dataless "$link/busy.bin" && rc=0
check pending-upload "$rc" "the read was $(smoke_read_outcome "$cat_rc") and busy.bin stayed a placeholder: ${err:-no message}"
grep -E "pending_upload|PendingUpload" "$DRIVE_TEST_LOG" | tail -1 | cut -c1-160 | sed 's/^/   daemon log: /'
ctl "release-b-uploads" > /dev/null
if wait_commit busy.bin 2 "$(now_ms)" 120 > /dev/null; then
  smoke_read 120 "$link/busy.bin" "$work/busy.read"; read_rc=$?
  if (( read_rc == 0 )); then
    got="$(sha "$work/busy.read")"
    rc=1; [[ "$got" == "$(server_sha busy.bin)" ]] && rc=0
    check pending-upload-retry "$rc" "after the other device's upload committed the file opens (sha $got)"
  else
    check pending-upload-retry 1 "after the other device's upload committed the read was $(smoke_read_outcome "$read_rc"): ${SMOKE_READ_ERR:-no message}"
  fi
else
  check pending-upload-retry 1 "the other device's upload never committed"
fi

echo "== 10. the other device takes a file while this one has an edit not uploaded yet"
ctl "seed conflict.txt 3000 40" > /dev/null
wait_until 60 test -e "$link/conflict.txt"
hydrate "$link/conflict.txt"
sleep 1
printf 'my unsynced edit\n' >> "$link/conflict.txt"
ctl "b-pull conflict.txt" > /dev/null
conflict_copy() { local f; for f in "$link"/conflict\ \(conflict*; do [[ -e "$f" ]] && { echo "$f"; return 0; }; done; return 1; }
if wait_until 90 conflict_copy; then
  copy="$(conflict_copy)"
  rc=1; grep -q "my unsynced edit" "$copy" && ! dataless "$copy" && dataless "$link/conflict.txt" && rc=0
  check conflict-copy "$rc" "the edit survives in '$(basename "$copy")' on disk and conflict.txt is a placeholder again"
  rc=1; wait_until 60 server_has_path "$(basename "$copy")" && [[ "$(server_sha "$(basename "$copy")")" == "$(sha "$copy")" ]] && rc=0
  check conflict-uploaded "$rc" "the conflict copy reached the server as a new file with the edited bytes"
else
  check conflict-copy 1 "no conflict copy appeared"
fi

echo "== 11. evicting a file saved a moment ago (what the system does when asked)"
ctl "seed evictexp.txt 2000 41" > /dev/null
wait_until 60 test -e "$link/evictexp.txt"
hydrate "$link/evictexp.txt"
sleep 6
printf 'saved just before evict\n' >> "$link/evictexp.txt"
evict_out="$(run_t 60 "$drive_bin" evict "$link/evictexp.txt" 2>&1)"
echo "   Drive evict said: ${evict_out:-nothing}"
rc=1; wait_until 30 grep -q "saved just before evict" "$link/evictexp.txt" && rc=0
check evict-keeps-unsynced-save "$rc" "the save is still readable after the system was asked to evict (evict said: ${evict_out:-nothing})"

# The save above must be on the server before the domain goes: macOS keeps the folder of a domain that is removed while it
# holds a change it has not seen uploaded, under a dated name in ~/Library/CloudStorage, and nothing removes it after.
if s="$(wait_commit evictexp.txt 2 "$(now_ms)" "$wait_secs")" || [[ "$(ctl "server-file evictexp.txt" | sed -n 's/.*version=\([0-9]*\).*/\1/p')" -ge 2 ]]; then
  check evict-save-uploads 0 "the saved line reached the server, so detaching has nothing unsynced to keep"
else
  check evict-save-uploads 1 "the saved line did not reach the server within $wait_secs s"
fi

echo "== 12. detach removes the domain and the link, and a later attach lists the server again"
ctl "a-detach force" | sed 's/^/   /'
domains="$("$drive_bin" list-domains 2>&1)"
rc=1; [[ ! -e "$link" && ! -L "$link" ]] && ! grep -q "^$mount_name" <<< "$domains" && rc=0
check detach "$rc" "link gone: $([[ ! -e "$link" && ! -L "$link" ]] && echo yes || echo no); domain listed: $(grep -c "^$mount_name" <<< "$domains")"
commits_before="$(grep -c '^SERVER' "$host_out")"
ctl "a-attach" | sed 's/^/   /'
if wait_until 90 test -e "$link/hello.txt"; then
  rc=1; [[ "$(grep -c '^SERVER' "$host_out")" == "$commits_before" ]] && dataless "$link/hello.txt" && rc=0
  check reattach "$rc" "hello.txt is a placeholder again and nothing was uploaded by re-attaching"
else
  check reattach 1 "hello.txt did not show up after re-attaching"
fi

# ---------------------------------------------------------------------------------------------------------------
echo
echo "== latencies measured on this run"
for l in "${latencies[@]}"; do echo "   $l"; done
echo "== $pass passed, $fail failed"
(( fail == 0 ))
