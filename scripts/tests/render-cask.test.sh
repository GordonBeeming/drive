#!/usr/bin/env bash
# Renders the cask with sample values and checks it with ruby, brew style, and (opt in) brew audit.
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
source "$here/lib.sh"
render="$here/../render-cask.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
sha="$(printf 'sample' | shasum -a 256 | awk '{print $1}')"

render_sample() {
  VERSION=1.2.3 SHA256="$sha" BUNDLE_ID=dev.drivesync.drive REPO=GordonBeeming/drive "$render" "$work/drive.rb"
}

render_sample
assert_eq "render: exit 0" 0 $?
cask="$(cat "$work/drive.rb")"
assert_contains "render: version" "$cask" 'version "1.2.3"'
assert_contains "render: sha" "$cask" "sha256 \"$sha\""
assert_contains "render: binary stanza" "$cask" 'binary "#{appdir}/Drive.app/Contents/Helpers/drive"'
assert_contains "render: launchctl label" "$cask" 'launchctl: "dev.drivesync.service"'
assert_contains "render: quit bundle id" "$cask" 'quit:      "dev.drivesync.drive"'
assert_not_contains "render: no placeholders" "$cask" "@@"

if command -v ruby > /dev/null; then
  ruby -c "$work/drive.rb" > /dev/null
  assert_eq "ruby -c" 0 $?
fi

VERSION="1.2.3; rm -rf /" SHA256="$sha" BUNDLE_ID=dev.drivesync.drive REPO=o/r "$render" "$work/bad.rb" 2> /dev/null
assert_eq "render: rejects a bad version" 65 $?
VERSION=1.2.3 SHA256="abc" BUNDLE_ID=dev.drivesync.drive REPO=o/r "$render" "$work/bad.rb" 2> /dev/null
assert_eq "render: rejects a short sha" 65 $?

if command -v brew > /dev/null; then
  # brew only checks casks it can load by name, so the file goes into a throwaway local tap that is
  # removed afterwards. Trust is recorded in a private config dir, not the user's own.
  export HOMEBREW_NO_AUTO_UPDATE=1 HOMEBREW_NO_INSTALL_FROM_API=1 HOMEBREW_NO_ANALYTICS=1
  export XDG_CONFIG_HOME="$work/xdg"
  tap="local/drive-test-$$"
  brew tap-new --no-git "$tap" > /dev/null 2>&1
  trap 'brew untap "$tap" > /dev/null 2>&1; rm -rf -- "$work"' EXIT
  tap_dir="$(brew --repository "$tap")"
  mkdir -p "$tap_dir/Casks"
  cp "$work/drive.rb" "$tap_dir/Casks/drive.rb"
  brew trust --tap "$tap" > /dev/null 2>&1

  # Cask/InstallSteps wants the new postflight_steps DSL, which cannot express the Gatekeeper scan
  # of "#{appdir}/Drive.app" and does not exist on older Homebrew. The other casks in the tap use
  # postflight too, so that one cop is excluded and everything else must pass.
  brew style --cask --except-cops Cask/InstallSteps "$tap/drive" > "$work/style.log" 2>&1
  style_code=$?
  [[ $style_code -eq 0 ]] || cat "$work/style.log" >&2
  assert_eq "brew style --cask" 0 $style_code

  brew audit --cask --strict --except=token_conflicts "$tap/drive" > "$work/audit.log" 2>&1
  audit_code=$?
  [[ $audit_code -eq 0 ]] || cat "$work/audit.log" >&2
  assert_eq "brew audit --cask --strict" 0 $audit_code
else
  echo "skip brew style and audit (brew not installed)"
fi

finish
