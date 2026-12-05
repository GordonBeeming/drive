#!/usr/bin/env bash
# Generates the Xcode project and builds Drive.app unsigned, so signing happens once, in one place
# (macos-sign-app.sh), after the CLI is embedded.
#
# Env: TEAM_ID (optional, written to macos/Local.xcconfig), VERSION and BUILD_NUMBER (optional),
#      ARCHS (default "arm64 x86_64"), DERIVED_DATA (default build/xcode).
# Prints the path of the built app on its last line and, under Actions, sets output app_path.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

[[ -f macos/project.yml ]] || { echo "macos-build-app: macos/project.yml not found" >&2; exit 66; }

ARCHS="${ARCHS:-arm64 x86_64}"
DERIVED_DATA="${DERIVED_DATA:-$root/build/xcode}"

# Local.xcconfig is where the macos project reads its team id from, as DRIVE_TEAM_ID: the signing team,
# the app group (<team>.dev.drivesync) and the extension's document group are all derived from it. Start
# from the committed example so any other keys keep their values; a later assignment wins in an xcconfig.
if [[ -f macos/Local.xcconfig.example && ! -f macos/Local.xcconfig ]]; then
  cp macos/Local.xcconfig.example macos/Local.xcconfig
fi
if [[ -n "${TEAM_ID:-}" ]]; then
  if [[ ! "$TEAM_ID" =~ ^[A-Z0-9]{10}$ ]]; then
    echo "macos-build-app: TEAM_ID is not a 10 character Apple team id" >&2
    exit 65
  fi
  printf '\nDRIVE_TEAM_ID = %s\n' "$TEAM_ID" >> macos/Local.xcconfig
fi

(cd macos && xcodegen generate --quiet)

# The group the app and the extension are signed with must belong to the signing team, or the sandboxed
# extension cannot reach the daemon's socket. Fail here, not on a user's Mac.
if [[ -n "${TEAM_ID:-}" ]]; then
  group="$(xcodebuild -project macos/Drive.xcodeproj -target Drive -configuration Release -showBuildSettings -json |
    jq -r '.[0].buildSettings.DRIVE_APP_GROUP // empty')"
  if [[ "$group" != "${TEAM_ID}.dev.drivesync" ]]; then
    echo "macos-build-app: DRIVE_APP_GROUP is '${group}', expected '${TEAM_ID}.dev.drivesync'" >&2
    exit 1
  fi
fi

extra=()
[[ -n "${VERSION:-}" ]] && extra+=("MARKETING_VERSION=$VERSION")
[[ -n "${BUILD_NUMBER:-}" ]] && extra+=("CURRENT_PROJECT_VERSION=$BUILD_NUMBER")

xcodebuild \
  -project macos/Drive.xcodeproj \
  -scheme "${XCODE_SCHEME:-Drive}" \
  -configuration Release \
  -derivedDataPath "$DERIVED_DATA" \
  ARCHS="$ARCHS" ONLY_ACTIVE_ARCH=NO \
  CODE_SIGNING_ALLOWED=NO \
  ${extra[@]+"${extra[@]}"} \
  build

app="$DERIVED_DATA/Build/Products/Release/Drive.app"
[[ -d "$app" ]] || { echo "macos-build-app: expected $app was not produced" >&2; exit 1; }

if [[ -n "${GITHUB_OUTPUT:-}" ]]; then
  echo "app_path=$app" >> "$GITHUB_OUTPUT"
fi
echo "$app"
