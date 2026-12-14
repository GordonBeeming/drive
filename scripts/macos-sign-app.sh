#!/usr/bin/env bash
# Embeds the universal `drive` binary and its SQLite library in Drive.app and signs everything inside-out with the
# Developer ID identity, hardened runtime and a secure timestamp.
#
# usage: macos-sign-app.sh <Drive.app> <drive-binary>
#        libe_sqlite3.dylib must sit beside <drive-binary>; the CLI cannot open its state database without it.
# Env:   SIGNING_IDENTITY, SIGNING_KEYCHAIN (from macos-import-certificate.sh)
#        APP_ENTITLEMENTS, EXTENSION_ENTITLEMENTS (optional overrides; default is what the Xcode
#        targets declare in CODE_SIGN_ENTITLEMENTS). Either way the file is rendered first.
#        APP_TARGET (default Drive), EXTENSION_TARGET (default DriveFileProvider)
#
# The CLI goes in Contents/Helpers, not Contents/MacOS: MacOS holds the bundle's one main executable,
# and Helpers is where Apple expects extra executables. Either location is sealed by the app
# signature as long as the helper is signed first, which this script does. The library goes beside it
# because the hardened runtime only lets dlopen find it there, next to the executable.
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
sqlite="$(dirname "$cli")/libe_sqlite3.dylib"
[[ -f "$sqlite" ]] || { echo "sign: $sqlite not found; the CLI needs it beside the binary to open its state database" >&2; exit 66; }

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

# The entitlements file in the source tree holds build settings such as $(DRIVE_APP_GROUP). Xcode expands
# them only when it signs, and the build runs unsigned, so they are expanded here from the target's own
# build settings. An unresolved setting stops the signing: the group in the signature must belong to the
# signing team or the sandboxed extension cannot reach the daemon.
render_entitlements() { # target, override file, output file
  local target="$1" override="$2" out="$3" settings source name value
  settings="$(xcodebuild -project "$root/macos/Drive.xcodeproj" -target "$target" \
    -configuration Release -showBuildSettings -json)"
  if [[ -n "$override" ]]; then
    source="$override"
  else
    source="$(jq -r '.[0].buildSettings.SRCROOT + "/" + (.[0].buildSettings.CODE_SIGN_ENTITLEMENTS // empty)' <<< "$settings")"
    [[ "$source" != */ ]] || { echo "sign: target $target declares no CODE_SIGN_ENTITLEMENTS" >&2; exit 1; }
  fi
  [[ -f "$source" ]] || { echo "sign: entitlements file $source does not exist" >&2; exit 1; }
  cp "$source" "$out"
  # shellcheck disable=SC2016 # literal $(NAME) references in the plist source
  for name in $(grep -o '\$([A-Za-z0-9_]*)' "$source" | sort -u | tr -d '$()'); do
    value="$(jq -r --arg n "$name" '.[0].buildSettings[$n] // empty' <<< "$settings")"
    [[ -n "$value" ]] || { echo "sign: build setting $name in $source has no value" >&2; exit 1; }
    sed -i '' "s|\$($name)|$value|g" "$out"
  done
  # shellcheck disable=SC2016
  if grep -q '\$(' "$out"; then
    echo "sign: unexpanded setting left in the entitlements for $target" >&2
    exit 1
  fi
  plutil -lint "$out" > /dev/null
}

app_entitlements="$work/app.entitlements"
extension_entitlements="$work/extension.entitlements"
render_entitlements "$APP_TARGET" "${APP_ENTITLEMENTS:-}" "$app_entitlements"
render_entitlements "$EXTENSION_TARGET" "${EXTENSION_ENTITLEMENTS:-}" "$extension_entitlements"

bundle_id="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$app/Contents/Info.plist")"

mkdir -p "$app/Contents/Helpers"
install -m 755 "$cli" "$app/Contents/Helpers/drive"
install -m 755 "$sqlite" "$app/Contents/Helpers/libe_sqlite3.dylib"

sign() {
  # Remaining arguments are extra codesign options, e.g. --entitlements <file>.
  local target="$1"
  shift
  echo "sign: $target"
  # Ad-hoc signing (identity "-") is for local proof only: no keychain and no network timestamp.
  if [[ "$SIGNING_IDENTITY" == "-" ]]; then
    codesign --force --timestamp=none --options runtime --sign - "$@" "$target"
  else
    codesign --force --timestamp --options runtime \
      --keychain "$SIGNING_KEYCHAIN" --sign "$SIGNING_IDENTITY" "$@" "$target"
  fi
}

# The library is signed before the CLI that loads it, with a stable identifier of its own. The loop below
# skips it so it is not signed a second time under a different one.
sign "$app/Contents/Helpers/libe_sqlite3.dylib" --identifier "$bundle_id.sqlite3"

# The CLI is a bare executable, so nothing below finds it. A stable identifier keeps its designated
# requirement the same from release to release. Native AOT does not JIT, so it needs no entitlements.
sign "$app/Contents/Helpers/drive" --identifier "$bundle_id.cli"

# find -depth lists children before their parent, which is the inside-out order codesign needs.
while IFS= read -r -d '' item; do
  case "$item" in
    "$app/Contents/Helpers/libe_sqlite3.dylib") ;;
    "$app") sign "$item" --entitlements "$app_entitlements" ;;
    *.appex) sign "$item" --entitlements "$extension_entitlements" ;;
    *) sign "$item" ;;
  esac
done < <(find "$app" -depth \( \
  \( -type d \( -name '*.framework' -o -name '*.xpc' -o -name '*.appex' -o -name '*.app' \) \) \
  -o \( -type f -name '*.dylib' \) \) -print0)

codesign --verify --deep --strict --verbose=2 "$app"
echo "sign: $app signed as $bundle_id"
