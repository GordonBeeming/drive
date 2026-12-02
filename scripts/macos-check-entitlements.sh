#!/usr/bin/env bash
# Reads the entitlements back out of a signed Drive.app and its extension and fails unless both carry
# the same application group, equal to <team>.dev.drivesync, with nothing left unexpanded.
#
# usage: macos-check-entitlements.sh <Drive.app> [team-id]
# The team id defaults to the app's signing team; pass it for ad-hoc builds, which have none.
set -euo pipefail

if [[ $# -lt 1 || $# -gt 2 ]]; then
  echo "usage: $0 <Drive.app> [team-id]" >&2
  exit 64
fi
app="$1"
team="${2:-$(codesign -dv "$app" 2>&1 | sed -n 's/^TeamIdentifier=//p')}"
if [[ ! "$team" =~ ^[A-Z0-9]{10}$ ]]; then
  echo "check-entitlements: no team id (got '${team}'); pass one for an ad-hoc build" >&2
  exit 1
fi
expected="${team}.dev.drivesync"

groups_of() { # bundle path
  local xml
  xml="$(codesign -d --entitlements :- "$1" 2> /dev/null)"
  [[ -n "$xml" ]] || { echo "check-entitlements: $1 carries no entitlements" >&2; exit 1; }
  # shellcheck disable=SC2016 # a literal $( is what is being looked for
  if grep -q '\$(' <<< "$xml"; then
    echo "check-entitlements: $1 has an unexpanded build setting in its entitlements" >&2
    exit 1
  fi
  plutil -convert json -o - - <<< "$xml" | jq -r '.["com.apple.security.application-groups"] // [] | .[]' | sort
}

shopt -s nullglob
appex=("$app"/Contents/PlugIns/*.appex)
[[ ${#appex[@]} -eq 1 ]] || { echo "check-entitlements: expected one extension in $app/Contents/PlugIns" >&2; exit 1; }

app_groups="$(groups_of "$app")"
ext_groups="$(groups_of "${appex[0]}")"

if [[ "$app_groups" != "$expected" ]]; then
  echo "check-entitlements: app group is '${app_groups//$'\n'/, }', expected '$expected'" >&2
  exit 1
fi
if [[ "$ext_groups" != "$app_groups" ]]; then
  echo "check-entitlements: extension group '${ext_groups//$'\n'/, }' differs from the app's '$app_groups'" >&2
  exit 1
fi

# The groups the bundles read at run time must say the same thing.
for bundle in "$app" "${appex[0]}"; do
  plist_group="$(/usr/libexec/PlistBuddy -c 'Print :DriveAppGroup' "$bundle/Contents/Info.plist")"
  [[ "$plist_group" == "$expected" ]] || { echo "check-entitlements: $bundle Info.plist DriveAppGroup is '$plist_group', expected '$expected'" >&2; exit 1; }
done
echo "check-entitlements: app and extension both carry $expected"
