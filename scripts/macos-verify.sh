#!/usr/bin/env bash
# Verifies a release DMG the way a user's Mac will treat it: mounted, copied out, quarantined, assessed.
# usage: macos-verify.sh <Drive.dmg>
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <Drive.dmg>" >&2
  exit 64
fi
dmg="$1"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# shellcheck source=macos-verify-lib.sh
# shellcheck source-path=SCRIPTDIR
source "$here/macos-verify-lib.sh"

work="$(mktemp -d)"
mount_point="$work/mount"
mkdir -p "$mount_point"
cleanup() {
  hdiutil detach "$mount_point" -force > /dev/null 2>&1 || true
  rm -rf -- "$work"
}
trap cleanup EXIT

codesign --verify --strict --verbose=2 "$dmg"
xcrun stapler validate "$dmg"
spctl --assess --type open --context context:primary-signature --verbose=2 "$dmg"

hdiutil attach "$dmg" -nobrowse -noautoopen -mountpoint "$mount_point" > /dev/null
setup="$mount_point/drive-homebrew-setup.sh"
if [[ ! -f "$setup" || -L "$setup" || ! -x "$setup" ]] ||
   ! cmp -s "$here/drive-homebrew-setup.sh" "$setup" || ! /bin/bash -n "$setup"; then
  echo "verify: the DMG is missing the expected executable Homebrew setup helper" >&2
  exit 1
fi
ditto "$mount_point/Drive.app" "$work/Drive.app"
app="$work/Drive.app"

# Quarantine is what makes Gatekeeper evaluate the app as a download.
xattr -r -w com.apple.quarantine "0081;$(printf '%x' "$(date +%s)");;$(uuidgen)" "$app"

codesign --verify --deep --strict --verbose=2 "$app"
xcrun stapler validate "$app"
spctl --assess --type execute --verbose=2 "$app"

"$here/macos-check-entitlements.sh" "$app"

cli="$app/Contents/Helpers/drive"
archs="$(lipo -archs "$cli")"
for want in arm64 x86_64; do
  [[ " $archs " == *" $want "* ]] || { echo "verify: $cli is missing $want (has: $archs)" >&2; exit 1; }
done
has_hardened_runtime "$cli" || { echo "verify: $cli lacks the hardened runtime flag" >&2; exit 1; }

# The CLI loads its SQLite library at start, so a bundle without it installs fine and then cannot run the sync service.
verify_sqlite_library "$app"

# Runs the packaged files from the quarantined copy, so a library the loader refuses fails here.
"$cli" service check
for extension in "$app/Contents/PlugIns/"*.appex; do
  has_hardened_runtime "$extension" || { echo "verify: $extension lacks the hardened runtime flag" >&2; exit 1; }
done

echo "verify: $dmg ok ($archs)"
