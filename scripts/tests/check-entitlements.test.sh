#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
script="$here/../macos-check-entitlements.sh"

if [[ "$(uname)" != Darwin ]]; then
  echo "skip: macOS only (codesign)"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

entitlements() { # group, output
  cat > "$2" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict><key>com.apple.security.application-groups</key><array><string>$1</string></array></dict></plist>
PLIST
}

# Builds a minimal ad-hoc signed Drive.app with one extension, each carrying the given group.
bundle() { # output dir, app group, extension group, Info.plist group
  local out="$1" app_dir="$1/Drive.app"
  local ext="$app_dir/Contents/PlugIns/DriveFileProvider.appex"
  mkdir -p "$app_dir/Contents/MacOS" "$ext/Contents/MacOS"
  cp /bin/echo "$app_dir/Contents/MacOS/Drive"
  cp /bin/echo "$ext/Contents/MacOS/DriveFileProvider"
  for pair in "$app_dir:Drive:APPL" "$ext:DriveFileProvider:XPC!"; do
    IFS=: read -r dir exe type <<< "$pair"
    /usr/libexec/PlistBuddy -c "Add :CFBundleIdentifier string dev.drivesync.$exe" -c "Add :CFBundleExecutable string $exe" \
      -c "Add :CFBundlePackageType string $type" -c "Add :DriveAppGroup string $4" "$dir/Contents/Info.plist" > /dev/null
  done
  entitlements "$3" "$out/ext.entitlements"
  entitlements "$2" "$out/app.entitlements"
  codesign --force --timestamp=none --sign - --entitlements "$out/ext.entitlements" "$ext" 2> /dev/null
  codesign --force --timestamp=none --sign - --entitlements "$out/app.entitlements" "$app_dir" 2> /dev/null
}

run() { # dir, team
  out="$(bash "$script" "$1/Drive.app" "$2" 2>&1)"
  code=$?
}

good="ABCDE12345.dev.drivesync"

bundle "$work/good" "$good" "$good" "$good"
run "$work/good" ABCDE12345
assert_eq "matching groups: exit 0" 0 "$code"
run "$work/good" ZZZZZ99999
assert_eq "wrong team: exit 1" 1 "$code"
assert_contains "wrong team: says which group" "$out" "expected 'ZZZZZ99999.dev.drivesync'"

bundle "$work/placeholder" "XXXXXXXXXX.dev.drivesync" "XXXXXXXXXX.dev.drivesync" "XXXXXXXXXX.dev.drivesync"
run "$work/placeholder" ABCDE12345
assert_eq "placeholder team in the group: exit 1" 1 "$code"

bundle "$work/differ" "$good" "ABCDE12345.other" "$good"
run "$work/differ" ABCDE12345
assert_eq "extension group differs: exit 1" 1 "$code"
assert_contains "extension group differs: says so" "$out" "differs from the app's"

# shellcheck disable=SC2016 # the literal unexpanded setting is the point
bundle "$work/unexpanded" '$(DRIVE_APP_GROUP)' "$good" "$good"
run "$work/unexpanded" ABCDE12345
assert_eq "unexpanded setting: exit 1" 1 "$code"
assert_contains "unexpanded setting: says so" "$out" "unexpanded build setting"

bundle "$work/plist" "$good" "$good" "XXXXXXXXXX.dev.drivesync"
run "$work/plist" ABCDE12345
assert_eq "Info.plist group differs: exit 1" 1 "$code"

finish
