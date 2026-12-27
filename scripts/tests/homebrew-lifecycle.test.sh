#!/usr/bin/env bash
# Exercise Homebrew's actual staging, upgrade and removal order on a disposable hosted Mac.
# The fixture uses a separate cask, app directory, CLI name and service label. Nothing here
# installs a release, signs in, or attaches a mount.
set -euo pipefail
if [[ ${DRIVE_HOMEBREW_CI:-} != 1 || ${GITHUB_ACTIONS:-} != true || ${RUNNER_ENVIRONMENT:-} != github-hosted || ${RUNNER_OS:-} != macOS ]]; then
  echo "skip Homebrew lifecycle (hosted macOS job only)"
  exit 0
fi
exec </dev/null
export HOMEBREW_NO_SUDO=1 HOMEBREW_NO_AUTO_UPDATE=1 HOMEBREW_NO_INSTALL_CLEANUP=1
export HOMEBREW_NO_AUTOREMOVE=1 HOMEBREW_NO_ANALYTICS=1
here="$(cd "$(dirname "$0")" && pwd)"
work="$(mktemp -d)"
export XDG_CONFIG_HOME="$work/config"
token="drive-ci-$$"
tap="local/$token"
ref="$tap/$token"
apps="$work/Apps with spaces"
bundle_id="local.$token"
label="$bundle_id.service"
plist="$HOME/Library/LaunchAgents/$label.plist"
app="$apps/Drive.app"
log="$work/events"
mkdir -p "$apps" "$work/bin" "$HOME/Library/LaunchAgents"
[[ ! -e "$plist" && ! -L "$plist" ]]
cleanup() {
  if [[ -d "$(brew --caskroom)/$token" ]]; then
    brew uninstall --cask "$ref" || true
  fi
  brew untap "$tap" || true
  /bin/launchctl bootout "gui/$(id -u)/$label" >/dev/null 2>&1 || true
  [[ ! -e "$plist" ]] || mv "$plist" "$work/leftover.plist"
}
brew tap-new --no-git "$tap"
trap cleanup EXIT
brew trust --tap "$tap"
tap_dir="$(brew --repository "$tap")"
mkdir -p "$tap_dir/Casks"
cask="$tap_dir/Casks/$token.rb"
cat >"$work/bin/deny-sudo" <<EOF_SUDO
#!/bin/bash
touch "$work/elevated"
exit 1
EOF_SUDO
chmod +x "$work/bin/deny-sudo"
export SUDO_ASKPASS="$work/bin/deny-sudo"
touch "$log"

# Only the platform-specific identity and extension tools are stood in for. Homebrew and the
# one-shot job use the real macOS bootstrap namespace. No OS extension is registered by this test.
cat >"$work/bin/gktool" <<EOF_GK
#!/bin/bash
if [[ -f "$work/reject" && \$2 == */1.0.3/Drive.app ]]; then
  touch "$work/scan-rejected"
  exit 1
fi
exit 0
EOF_GK
cat >"$work/bin/lsregister" <<EOF_LS
#!/bin/bash
test -d "$app" || exit 1
echo register >>"$log"
EOF_LS
cat >"$work/bin/pluginkit" <<EOF_PK
#!/bin/bash
if [[ \$1 == -m ]]; then
  printf '+    %s(1.0)\\n' '$bundle_id.FileProvider'
  printf '    Path = %s\\n' '$app/Contents/PlugIns/DriveFileProvider.appex'
fi
echo "plugin \$1" >>"$log"
EOF_PK
chmod +x "$work/bin/"*
make_release() {
  local version=$1 image="$work/Drive-$1.zip" tree="$work/files-$1" contents
  contents="$tree/Drive.app/Contents"
  mkdir -p "$contents/Helpers" "$contents/MacOS" "$contents/PlugIns/DriveFileProvider.appex/Contents"
  cp /usr/bin/true "$contents/MacOS/Drive"
  cat >"$contents/Info.plist" <<EOF_INFO
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>$bundle_id</string>
<key>CFBundleExecutable</key><string>Drive</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>$version</string>
<key>CFBundleVersion</key><string>$version</string>
</dict></plist>
EOF_INFO
  /usr/bin/plutil -create xml1 "$contents/PlugIns/DriveFileProvider.appex/Contents/Info.plist"
  /usr/bin/plutil -insert CFBundleIdentifier -string "$bundle_id.FileProvider" "$contents/PlugIns/DriveFileProvider.appex/Contents/Info.plist"
  cat >"$contents/Helpers/drive" <<EOF_CLI
#!/bin/bash
set -eu
case "\$*" in
  "service install"*)
    handoff="$HOME/Library/Application Support/$bundle_id/.homebrew-handoff"
    [[ -n "\${DRIVE_HOMEBREW_HANDOFF:-}" && "\$(sed -n '3p' "\$handoff")" == "\$DRIVE_HOMEBREW_HANDOFF" ]]
    echo 'installed $version' >>"$log"
    /usr/bin/plutil -create xml1 "$plist"
    /usr/bin/plutil -insert Label -string "$label" "$plist"
    /usr/bin/plutil -insert RunAtLoad -bool true "$plist"
    /usr/bin/plutil -insert ProgramArguments -json '["$app/Contents/Helpers/drive","service","run"]' "$plist"
    if [[ -n "\${DRIVE_STATE_DIR:-}" ]]; then
      /usr/bin/plutil -insert EnvironmentVariables -dictionary "$plist"
      /usr/bin/plutil -insert EnvironmentVariables.DRIVE_STATE_DIR -string "\$DRIVE_STATE_DIR" "$plist"
    fi
    /usr/bin/plutil -convert xml1 "$plist"
    /bin/launchctl bootstrap "gui/\$(id -u)" "$plist"
    mv "\$handoff" "$work/consumed-$version"
    ;;
  "service run") exec /bin/sleep 300 ;;
  "service status"*) echo 'Installed: yes'; echo 'State:     running (pid 123)' ;;
  "service uninstall"*) [[ ! -f "$plist" ]] || mv "$plist" "$work/removed-$version" ;;
  "status"*) echo 'Service:  running' ;;
  "--version") echo "$version" ;;
  *) exit 1 ;;
esac
EOF_CLI
  chmod +x "$contents/Helpers/drive"
  # Run the real setup script with isolated external tools and identifiers on the hosted runner.
  python3 - "$here/../drive-homebrew-setup.sh" "$tree/drive-homebrew-setup.sh" "$work" "$bundle_id" <<'PY'
from pathlib import Path
import sys
source, target, work, bundle = sys.argv[1:]
script = Path(source).read_text()
for original, standin in [
    ("/usr/bin/gktool", "gktool"),
    ("/usr/bin/pluginkit", "pluginkit"),
    ("/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister", "lsregister"),
    ("/usr/bin/codesign", "codesign"),
]:
    script = script.replace(original, work + "/bin/" + standin)
script = script.replace("dev.drivesync.service", bundle + ".service")
script = script.replace("dev.drivesync.Drive", bundle)
script = script.replace("dev.drivesync.homebrew", bundle + ".setup")
script = script.replace("Library/Application Support/drive", "Library/Application Support/" + bundle)
Path(target).write_text(script)
PY
  chmod +x "$tree/drive-homebrew-setup.sh"
  (cd "$tree" && /usr/bin/zip -qr "$image" Drive.app drive-homebrew-setup.sh)
  VERSION="$version" SHA256="$(shasum -a 256 "$image" | awk '{print $1}')" BUNDLE_ID="$bundle_id" REPO="local/$token" \
    "$here/../render-cask.sh" "$cask"
  python3 - "$cask" "$image" "$token" <<'PY'
from pathlib import Path
import sys
file, archive, token = sys.argv[1:]
path = Path(file)
s = path.read_text().replace('cask "drive"', 'cask "' + token + '"')
lines = []
for line in s.splitlines():
    if line.startswith("  url "):
        line = '  url "' + Path(archive).as_uri() + '"'
    if line.startswith("  binary "):
        line += ', target: "' + token + '"'
    lines.append(line)
path.write_text("\n".join(lines) + "\n")
PY
}

cat >"$work/bin/codesign" <<'EOF_SIGN'
#!/bin/bash
# The fixture's identity changes on each update and survives Homebrew's app move.
app=${!#}
if [[ -f "$app/Contents/Info.plist" ]]; then
  echo "CDHash=$(shasum -a 256 "$app/Contents/Info.plist" | cut -c1-40)" >&2
else
  exit 1
fi
EOF_SIGN
chmod +x "$work/bin/codesign"

make_release 1.0.0
brew install --cask --appdir="$apps" "$ref"
[[ -d "$app" && -f "$plist" ]]
grep -Fxq 'installed 1.0.0' "$log"

# Set a custom folder on the service to make a lost handoff observable.
custom="$work/custom state"
mkdir -p "$custom"
/usr/bin/plutil -insert EnvironmentVariables -dictionary "$plist"
/usr/bin/plutil -insert EnvironmentVariables.DRIVE_STATE_DIR -string "$custom" "$plist"
check_service() {
  [[ "$(/usr/bin/plutil -extract EnvironmentVariables.DRIVE_STATE_DIR raw "$plist")" == "$custom" ]]
  /bin/launchctl print "gui/$(id -u)/$label" | grep 'state = running'
}

make_release 1.0.1
brew upgrade --cask "$ref"
[[ -f "$plist" ]]
grep -Fxq 'installed 1.0.1' "$log"
check_service
brew reinstall --cask --appdir="$apps" "$ref"
check_service

# A missing LaunchAgent before an upgrade must not opt the user back in.
/bin/launchctl bootout "gui/$(id -u)/$label"
mv "$plist" "$work/opted-out.plist"
make_release 1.0.2
brew upgrade --cask "$ref"
[[ ! -e "$plist" ]]
brew reinstall --cask --appdir="$apps" "$ref"
[[ ! -e "$plist" ]]
[[ "$(grep -c '^installed ' "$log")" == 3 ]]

make_release 1.0.3
touch "$work/reject"
# Homebrew emits GitHub Actions error annotations. Print its output only for an unexpected
# failure, and require evidence that it reached the rejected scan and restored the old version.
if brew upgrade --cask "$ref" >"$work/rejection.log" 2>&1 || [[ ! -f "$work/scan-rejected" ]]; then
  cat "$work/rejection.log" >&2
  echo "Expected the rejected bundle to fail its upgrade at the scan." >&2
  exit 1
fi
[[ ! -e "$plist" && -d "$app" ]]
[[ "$("$app/Contents/Helpers/drive" --version)" == 1.0.2 ]]
brew uninstall --cask "$ref"
[[ ! -e "$app" && ! -e "$plist" && ! -e "$work/elevated" ]]
echo "Homebrew install, upgrade, reinstall, opt-out, rollback and removal passed."
