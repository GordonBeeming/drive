#!/usr/bin/env bash
# Embeds the universal `drive` binary in Drive.app and signs everything inside-out with the
# Developer ID identity, hardened runtime and a secure timestamp.
#
# usage: macos-sign-app.sh <Drive.app> <drive-binary>
# Env:   SIGNING_IDENTITY, SIGNING_KEYCHAIN (from macos-import-certificate.sh)
#        APP_ENTITLEMENTS, EXTENSION_ENTITLEMENTS (optional overrides; default is what the Xcode
#        targets declare in CODE_SIGN_ENTITLEMENTS)
#        APP_TARGET (default Drive), EXTENSION_TARGET (default DriveFileProvider)
#
# The CLI goes in Contents/Helpers, not Contents/MacOS: MacOS holds the bundle's one main executable,
# and Helpers is where Apple expects extra executables. Either location is sealed by the app
# signature as long as the helper is signed first, which this script does.
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "usage: $0 <Drive.app> <drive-binary>" >&2
  exit 64
fi

app="$1"
cli="$2"
: "${SIGNING_IDENTITY:?SIGNING_IDENTITY is required}"
: "${SIGNING_KEYCHAIN:?SIGNING_KEYCHAIN is required}"
APP_TARGET="${APP_TARGET:-Drive}"
EXTENSION_TARGET="${EXTENSION_TARGET:-DriveFileProvider}"

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
[[ -d "$app" ]] || { echo "sign: $app is not a directory" >&2; exit 66; }
[[ -f "$cli" ]] || { echo "sign: $cli not found" >&2; exit 66; }

entitlements_for() {
  local target="$1" override="${2:-}" settings relative srcroot
  if [[ -n "$override" ]]; then
    printf '%s' "$override"
    return
  fi
  settings="$(xcodebuild -project "$root/macos/Drive.xcodeproj" -target "$target" \
    -configuration Release -showBuildSettings -json)"
  relative="$(jq -r '.[0].buildSettings.CODE_SIGN_ENTITLEMENTS // empty' <<< "$settings")"
  srcroot="$(jq -r '.[0].buildSettings.SRCROOT // empty' <<< "$settings")"
  if [[ -z "$relative" ]]; then
    echo "sign: target $target declares no CODE_SIGN_ENTITLEMENTS" >&2
    exit 1
  fi
  printf '%s/%s' "$srcroot" "$relative"
}

app_entitlements="$(entitlements_for "$APP_TARGET" "${APP_ENTITLEMENTS:-}")"
extension_entitlements="$(entitlements_for "$EXTENSION_TARGET" "${EXTENSION_ENTITLEMENTS:-}")"
for f in "$app_entitlements" "$extension_entitlements"; do
  [[ -f "$f" ]] || { echo "sign: entitlements file $f does not exist" >&2; exit 1; }
done

bundle_id="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$app/Contents/Info.plist")"

mkdir -p "$app/Contents/Helpers"
install -m 755 "$cli" "$app/Contents/Helpers/drive"

sign() {
  # Remaining arguments are extra codesign options, e.g. --entitlements <file>.
  local target="$1"
  shift
  echo "sign: $target"
  codesign --force --timestamp --options runtime \
    --keychain "$SIGNING_KEYCHAIN" --sign "$SIGNING_IDENTITY" "$@" "$target"
}

# The CLI is a bare executable, so nothing below finds it. A stable identifier keeps its designated
# requirement the same from release to release. Native AOT does not JIT, so it needs no entitlements.
sign "$app/Contents/Helpers/drive" --identifier "$bundle_id.cli"

# find -depth lists children before their parent, which is the inside-out order codesign needs.
while IFS= read -r -d '' item; do
  case "$item" in
    "$app") sign "$item" --entitlements "$app_entitlements" ;;
    *.appex) sign "$item" --entitlements "$extension_entitlements" ;;
    *) sign "$item" ;;
  esac
done < <(find "$app" -depth \( \
  \( -type d \( -name '*.framework' -o -name '*.xpc' -o -name '*.appex' -o -name '*.app' \) \) \
  -o \( -type f -name '*.dylib' \) \) -print0)

codesign --verify --deep --strict --verbose=2 "$app"
echo "sign: $app signed as $bundle_id"
