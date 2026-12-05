#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

# Stand-ins for ls and cat that answer the way a process macOS refuses the mount to is answered.
cat > "$work/refused-ls" <<'SH'
#!/usr/bin/env bash
echo "ls: $1: Operation not permitted" >&2
exit 1
SH
cat > "$work/refused-cat" <<'SH'
#!/usr/bin/env bash
echo "cat: $1: Operation not permitted" >&2
exit 1
SH
cat > "$work/broken-cat" <<'SH'
#!/usr/bin/env bash
echo "cat: $1: Resource deadlock avoided" >&2
exit 1
SH
chmod +x "$work/refused-ls" "$work/refused-cat" "$work/broken-cat"
mkdir -p "$work/mount"
printf 'served bytes\n' > "$work/mount/hello.txt"

lib="$here/../macos-fileprovider-smoke-lib.sh"

# A refused listing stops with 77, says which setting grants access, and scores nothing.
out="$(SMOKE_LS="$work/refused-ls" bash -c "source '$lib'; smoke_require_access '$work/mount/'" 2>&1)"
rc=$?
assert_eq "a refused listing returns 77" 77 "$rc"
assert_contains "it says macOS denied access" "$out" "macOS denied this process access"
assert_contains "it names the setting that grants it" "$out" "Privacy & Security > Files & Folders"
assert_not_contains "it prints no PASS line" "$out" "PASS "
assert_not_contains "it prints no FAIL line" "$out" "FAIL "

# A listing that works lets the run go on.
SMOKE_LS="ls" bash -c "source '$lib'; smoke_require_access '$work/mount/'" > /dev/null 2>&1
assert_eq "a listing that works returns 0" 0 "$?"

# A read macOS refused is told apart from a read that failed and from one that worked.
out="$(SMOKE_CAT="$work/refused-cat" bash -c "source '$lib'; smoke_read 5 '$work/mount/hello.txt' '$work/out'; rc=\$?; echo \"rc=\$rc \$(smoke_read_outcome \$rc)\"")"
assert_eq "a refused read is reported as refused" "rc=77 refused by macOS (Operation not permitted)" "$out"

out="$(SMOKE_CAT="$work/broken-cat" bash -c "source '$lib'; smoke_read 5 '$work/mount/hello.txt' '$work/out'; rc=\$?; echo \"rc=\$rc \$(smoke_read_outcome \$rc)\"")"
assert_eq "another failed read keeps its own status" "rc=1 failed with status 1" "$out"

out="$(SMOKE_CAT="cat" bash -c "source '$lib'; smoke_read 5 '$work/mount/hello.txt' '$work/out'; echo \"rc=\$?\"")"
assert_eq "a read that works returns 0" "rc=0" "$out"
assert_eq "and leaves the bytes it read" "served bytes" "$(cat "$work/out")"

finish
