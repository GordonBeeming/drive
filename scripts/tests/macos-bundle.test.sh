#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"
sign_script="$here/../macos-sign-app.sh"
# shellcheck source=../macos-verify-lib.sh
source "$here/../macos-verify-lib.sh"

# --- The workflows carry the new steps -------------------------------------------------------------------
# shellcheck disable=SC2016 # the workflow text being matched contains literal ${{ }} and ${VAR}
{
  dir="$here/../../.github/workflows"
  ci="$(cat "$dir/ci.yml")"
  release="$(cat "$dir/release.yml")"
  step_of() { # text name
    awk -v name="$2" '
      /^      - / { inside = ($0 == "      - name: " name) }
      inside { print }' <<< "$1"
  }

  ci_check="$(step_of "$ci" "Check the shipped files can run the sync service")"
  assert_contains "ci: copies the shipped binary" "$ci_check" 'publish}/drive"'
  assert_contains "ci: copies the shipped library" "$ci_check" 'libe_sqlite3.dylib'
  assert_contains "ci: runs the check from the clean folder" "$ci_check" '"${shipped}/drive" service check'
  assert_contains "ci: runs it away from the publish folder" "$ci_check" 'cd "${RUNNER_TEMP}"'

  assert_contains "release: the cli job uploads the library" "$release" "publish/\${{ matrix.rid }}/libe_sqlite3.dylib"
  assert_contains "release: lipo covers the library" "$(step_of "$release" "Combine the CLI and its SQLite library into universal files")" "for file in drive libe_sqlite3.dylib"
  assert_contains "release: the signed app is checked before notarization" "$release" '"${APP_PATH}/Contents/Helpers/drive" service check'
  signed_at="$(grep -n 'name: Check the signed app can run the sync service' <<< "$release" | cut -d: -f1)"
  notarize_at="$(grep -n 'name: Notarize and staple the app' <<< "$release" | cut -d: -f1)"
  assert_eq "release: the check comes before notarization" "yes" "$([[ -n "$signed_at" && -n "$notarize_at" && "$signed_at" -lt "$notarize_at" ]] && echo yes || echo no)"
}


skip_bundles=0
if [[ "$(uname)" != Darwin ]] || ! command -v jq > /dev/null || ! command -v cc > /dev/null; then
  echo "skip: the bundle cases need macOS with jq and a C compiler (codesign, lipo, PlistBuddy)"
  skip_bundles=1
fi
if [[ $skip_bundles -eq 1 ]]; then
  finish
  exit
fi


work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

# The sign script reads build settings through xcodebuild; an entitlements override makes the answer irrelevant.
mkdir -p "$work/bin"
cat > "$work/bin/xcodebuild" <<'FAKE'
#!/usr/bin/env bash
echo '[{"buildSettings":{"SRCROOT":"/nowhere"}}]'
FAKE
chmod +x "$work/bin/xcodebuild"
cat > "$work/e.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict/></plist>
PLIST

echo 'int answer(void) { return 42; }' > "$work/lib.c"
cc -dynamiclib -arch arm64 -arch x86_64 -o "$work/universal.dylib" "$work/lib.c" 2> /dev/null
cc -dynamiclib -arch arm64 -o "$work/thin.dylib" "$work/lib.c" 2> /dev/null
cp /bin/echo "$work/drive-binary"

new_app() { # dir
  local app="$1/Drive.app"
  mkdir -p "$app/Contents/MacOS"
  cp /bin/echo "$app/Contents/MacOS/Drive"
  /usr/libexec/PlistBuddy -c "Add :CFBundleIdentifier string dev.drivesync.test" -c "Add :CFBundleExecutable string Drive" \
    -c "Add :CFBundlePackageType string APPL" "$app/Contents/Info.plist" > /dev/null
}

sign_app() { # app, cli
  out="$(env PATH="$work/bin:$PATH" SIGNING_IDENTITY=- SIGNING_KEYCHAIN=unused APP_ENTITLEMENTS="$work/e.plist" \
    EXTENSION_ENTITLEMENTS="$work/e.plist" bash "$sign_script" "$1" "$2" 2>&1)"
  code=$?
}

# --- Signing needs the library beside the CLI ------------------------------------------------------------
mkdir -p "$work/without"
cp "$work/drive-binary" "$work/without/drive"
new_app "$work/without"
sign_app "$work/without/Drive.app" "$work/without/drive"
assert_eq "sign: no library beside the CLI exits 66" 66 "$code"
assert_contains "sign: names the missing library" "$out" "libe_sqlite3.dylib not found"
assert_eq "sign: nothing is installed before it fails" "no" "$([[ -e "$work/without/Drive.app/Contents/Helpers" ]] && echo yes || echo no)"

mkdir -p "$work/with"
cp "$work/drive-binary" "$work/with/drive"
cp "$work/universal.dylib" "$work/with/libe_sqlite3.dylib"
new_app "$work/with"
sign_app "$work/with/Drive.app" "$work/with/drive"
assert_eq "sign: library beside the CLI exits 0" 0 "$code"
helpers="$work/with/Drive.app/Contents/Helpers"
assert_eq "sign: library is installed in Helpers" "yes" "$([[ -f "$helpers/libe_sqlite3.dylib" ]] && echo yes || echo no)"
assert_eq "sign: CLI is installed in Helpers" "yes" "$([[ -x "$helpers/drive" ]] && echo yes || echo no)"
assert_eq "sign: library signature verifies" 0 "$(codesign --verify --strict "$helpers/libe_sqlite3.dylib" 2> /dev/null; echo $?)"
assert_contains "sign: library carries its own identifier" "$(codesign -dv "$helpers/libe_sqlite3.dylib" 2>&1)" "Identifier=dev.drivesync.test.sqlite3"
assert_contains "sign: CLI keeps its identifier" "$(codesign -dv "$helpers/drive" 2>&1)" "Identifier=dev.drivesync.test.cli"
assert_eq "sign: library is signed once" 1 "$(grep -c "sign: .*libe_sqlite3.dylib" <<< "$out")"
assert_eq "sign: library has the hardened runtime" 0 "$(has_hardened_runtime "$helpers/libe_sqlite3.dylib"; echo $?)"

# --- Verifying the bundle ---------------------------------------------------------------------------------
verify_in() { # app
  out="$(verify_sqlite_library "$1" 2>&1)"
  code=$?
}

verify_in "$work/with/Drive.app"
assert_eq "verify: a signed universal library passes" 0 "$code"

mkdir -p "$work/missing"
new_app "$work/missing"
mkdir -p "$work/missing/Drive.app/Contents/Helpers"
verify_in "$work/missing/Drive.app"
assert_eq "verify: a missing library fails" 1 "$code"
assert_contains "verify: says which file is missing" "$out" "libe_sqlite3.dylib is missing"

mkdir -p "$work/thin"
new_app "$work/thin"
mkdir -p "$work/thin/Drive.app/Contents/Helpers"
cp "$work/thin.dylib" "$work/thin/Drive.app/Contents/Helpers/libe_sqlite3.dylib"
codesign --force --options runtime --timestamp=none --sign - "$work/thin/Drive.app/Contents/Helpers/libe_sqlite3.dylib" 2> /dev/null
verify_in "$work/thin/Drive.app"
assert_eq "verify: a library without x86_64 fails" 1 "$code"
assert_contains "verify: names the missing architecture" "$out" "missing x86_64"

mkdir -p "$work/unsigned"
new_app "$work/unsigned"
mkdir -p "$work/unsigned/Drive.app/Contents/Helpers"
cp "$work/universal.dylib" "$work/unsigned/Drive.app/Contents/Helpers/libe_sqlite3.dylib"
codesign --remove-signature "$work/unsigned/Drive.app/Contents/Helpers/libe_sqlite3.dylib" 2> /dev/null
verify_in "$work/unsigned/Drive.app"
assert_eq "verify: an unsigned library fails" 1 "$code"

mkdir -p "$work/plain"
new_app "$work/plain"
mkdir -p "$work/plain/Drive.app/Contents/Helpers"
cp "$work/universal.dylib" "$work/plain/Drive.app/Contents/Helpers/libe_sqlite3.dylib"
codesign --force --timestamp=none --sign - "$work/plain/Drive.app/Contents/Helpers/libe_sqlite3.dylib" 2> /dev/null
verify_in "$work/plain/Drive.app"
assert_eq "verify: a library without the hardened runtime fails" 1 "$code"
assert_contains "verify: says the runtime flag is missing" "$out" "hardened runtime"

# --- Staging the release image ---------------------------------------------------------------------------
cat > "$work/bin/hdiutil" <<'FAKE'
#!/bin/bash
set -eu
[[ $# -eq 9 && "$1 $2 $3 $4 $6 $7 $8" == 'create -volname Drive -srcfolder -ov -format UDZO' ]]
cp -pR "$5" "$9"
FAKE
chmod +x "$work/bin/hdiutil"
PATH="$work/bin:$PATH" "$here/../macos-make-dmg.sh" "$work/with/Drive.app" "$work/test.dmg"
assert_eq "dmg: staging passes" 0 "$?"
assert_eq "dmg: setup helper is beside the app" yes "$([[ -x "$work/test.dmg/drive-homebrew-setup.sh" ]] && echo yes || echo no)"
cmp -s "$here/../drive-homebrew-setup.sh" "$work/test.dmg/drive-homebrew-setup.sh"
assert_eq "dmg: ships the expected helper contents" 0 "$?"
assert_eq "dmg: app resources exclude the setup helper" no \
  "$([[ -e "$work/test.dmg/Drive.app/Contents/Helpers/drive-homebrew-setup.sh" ]] && echo yes || echo no)"
codesign --verify --strict "$work/test.dmg/Drive.app" 2>/dev/null
assert_eq "dmg: app signature still verifies" 0 "$?"

finish
