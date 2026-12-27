#!/usr/bin/env bash
set -uo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
source "$here/lib.sh"

if [[ "$(uname)" != Darwin ]]; then
  echo "skip: the setup helper needs macOS plutil and BSD stat"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
helper=drive-homebrew-setup.sh
bundle=dev.drivesync.Drive
provider="$bundle.FileProvider"
service=dev.drivesync.service
domain="gui/$(id -u)"
fake="$work/fake"
mkdir "$fake"

# Substitute tools only in a disposable script. The shipped helper never accepts tool overrides.
sed -e "s|/usr/bin/gktool|$fake/gktool|g" \
  -e "s|/usr/bin/codesign|$fake/codesign|g" \
  -e "s|/usr/bin/pluginkit|$fake/pluginkit|g" \
  -e "s|/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister|$fake/lsregister|g" \
  -e "s|/bin/launchctl|$fake/launchctl|g" \
  -e "s|/bin/ps|$fake/ps|g" \
  -e 's/SECONDS + 30/SECONDS + 3/' "$here/../$helper" > "$fake/$helper"
chmod +x "$fake/$helper"

cat > "$fake/tool" <<'FAKE'
#!/bin/bash
set -euo pipefail
tool="${0##*/}"
printf '%s' "$tool" >> "$TEST_ROOT/calls"
printf '|%s' "$@" >> "$TEST_ROOT/calls"
printf '\n' >> "$TEST_ROOT/calls"
case "$tool" in
  gktool)
    if [[ -e "$TEST_ROOT/timeout-scan" ]]; then exit 142; fi
    [[ ! -e "$TEST_ROOT/fail-scan" ]]
    ;;
  codesign)
    target="${!#}"
    [[ -f "$target/hash" ]] || exit 1
    if [[ "$1" == -d ]]; then printf 'CDHash=%s\n' "$(< "$target/hash")" >&2; fi
    ;;
  lsregister) [[ "$1" == -f && -d "$2" ]] ;;
  pluginkit)
    case "$1" in
      -m)
        case "$*" in
          "-m -A -D -vv -i dev.drivesync.Drive.FileProvider")
            for entry in "$TEST_ROOT/stale" "$TEST_ROOT/registered"; do
              if [[ -f "$entry" ]]; then printf '    Path = %s\n' "$(< "$entry")"; fi
            done
            ;;
          "-m -vv -i dev.drivesync.Drive.FileProvider")
            if [[ -f "$TEST_ROOT/revoke-handoff" ]]; then
              rm -f "$HOME/Library/Application Support/drive/.homebrew-handoff"
            fi
            entry="$TEST_ROOT/registered"
            election=+
            if [[ -f "$TEST_ROOT/provider-disabled" ]]; then election=-; fi
            if [[ -f "$TEST_ROOT/active-elsewhere" ]]; then entry="$TEST_ROOT/active-elsewhere"; fi
            if [[ -f "$entry" ]]; then
              printf '%s    dev.drivesync.Drive.FileProvider(1.0)\n    Path = %s\n' "$election" "$(< "$entry")"
            fi
            ;;
          *) exit 1 ;;
        esac
        ;;
      -r)
        [[ "$2" == "$(< "$TEST_ROOT/stale")" ]]
        if [[ -f "$TEST_ROOT/fail-remove" ]]; then exit 1; fi
        rm "$TEST_ROOT/stale"
        ;;
      -a)
        if [[ "$2" == "$TEST_ROOT/Applications & tools/"* ]]; then
          [[ ! -e "$TEST_ROOT/fail-register" && -d "$2" ]] || exit 1
          printf '%s\n' "$2" > "$TEST_ROOT/registered"
        else
          printf '%s\n' "$2" > "$TEST_ROOT/stale"
        fi
        ;;
      -e) [[ "$*" == "-e use -i dev.drivesync.Drive.FileProvider" ]] ;;
      *) exit 1 ;;
    esac
    ;;
  launchctl)
    case "$1" in
      bootstrap)
        [[ "$2" == "gui/$(id -u)" ]]
        plist="$3"
        program=()
        i=0
        while arg=$(/usr/bin/plutil -extract "ProgramArguments.$i" raw -expect string -- "$plist" 2>/dev/null); do
          program+=("$arg")
          i=$((i + 1))
        done
        [[ "$(/usr/bin/plutil -extract RunAtLoad raw -- "$plist")" == true ]]
        ! /usr/bin/plutil -type KeepAlive -- "$plist" 2>/dev/null
        "${program[@]}" > "$TEST_ROOT/job.log" 2>&1 &
        ;;
      print)
        [[ "$2" == "gui/$(id -u)/dev.drivesync.service" && -f "$TEST_ROOT/loaded" ]] || exit 113
        printf 'gui/service = {\n\tpath = %s\n\tstate = running\n}\n' "$(< "$TEST_ROOT/loaded")"
        ;;
      bootout)
        case "$2" in
          "gui/$(id -u)/dev.drivesync.service") rm -f "$TEST_ROOT/loaded" ;;
          "gui/$(id -u)/dev.drivesync.homebrew."*) : ;;
          *) exit 1 ;;
        esac
        ;;
      *) exit 1 ;;
    esac
    ;;
  ps)
    case "${!#}" in
      command=)
        [[ -f "$TEST_ROOT/brew-reinstall" ]] || exit 1
        printf '/path/to/ruby %s/Homebrew/brew.rb reinstall --cask drive\n' "$HOMEBREW_LIBRARY"
        ;;
      lstart=) cat "$TEST_ROOT/brew-reinstall" ;;
      uid=) id -u ;;
      *) exit 1 ;;
    esac
    ;;
esac
FAKE
chmod +x "$fake/tool"
for tool in codesign gktool launchctl lsregister pluginkit ps; do ln -s tool "$fake/$tool"; done
export HOMEBREW_LIBRARY="$fake"

cat > "$fake/drive" <<'FAKE'
#!/bin/bash
set -euo pipefail
[[ $# -eq 4 && "$1 $2 $3" == 'service install --binary' && "$4" == "$0" ]]
record="$HOME/Library/Application Support/drive/.homebrew-handoff"
[[ -z "${DRIVE_SERVICE_LABEL+x}" && -n "${DRIVE_HOMEBREW_HANDOFF:-}" &&
   "$(sed -n '3p' "$record")" == "$DRIVE_HOMEBREW_HANDOFF" ]]
printf 'drive|%s|%s|%s|%s\n' "$1" "$2" "$3" "$4" >> "$TEST_ROOT/calls"
if [[ -e "$TEST_ROOT/fail-service" ]]; then exit 1; fi
printf '%s\n' "${DRIVE_STATE_DIR:-}" > "$TEST_ROOT/override"
printf '%s\n' "$HOME/Library/LaunchAgents/dev.drivesync.service.plist" > "$TEST_ROOT/loaded"
rm "$record"
FAKE
chmod +x "$fake/drive"

scenario() {
  TEST_ROOT="$work/$1"
  HOME="$TEST_ROOT/home"
  export TEST_ROOT HOME
  appdir="$TEST_ROOT/Applications & tools"
  app="$appdir/Drive.app"
  staged="$TEST_ROOT/Caskroom/1.2.4"
  previous="$TEST_ROOT/Caskroom/1.2.3"
  agents="$HOME/Library/LaunchAgents"
  plist="$agents/$service.plist"
  state="$HOME/Library/Application Support/drive"
  mkdir -p "$agents" "$state/logs" "$appdir"
  fixture_bundle "$staged"
  : > "$TEST_ROOT/calls"
}

fixture_bundle() {
  local where="$1" root="$1/Drive.app" extension="$1/Drive.app/Contents/PlugIns/DriveFileProvider.appex"
  mkdir -p "$root/Contents/Helpers" "$extension/Contents"
  cp "$fake/$helper" "$where/$helper"
  cp "$fake/drive" "$root/Contents/Helpers/drive"
  printf '%040d\n' 1 > "$root/hash"
  for component in "$root" "$extension"; do
    id="$bundle"
    if [[ "$component" == "$extension" ]]; then id="$provider"; fi
    /usr/bin/plutil -create xml1 "$component/Contents/Info.plist"
    /usr/bin/plutil -insert CFBundleIdentifier -string "$id" "$component/Contents/Info.plist"
  done
}

fixture_plist() {
  local binary="$1" override="$2"
  /usr/bin/plutil -create xml1 "$plist"
  /usr/bin/plutil -insert Label -string "$service" "$plist"
  /usr/bin/plutil -insert ProgramArguments -array "$plist"
  /usr/bin/plutil -insert ProgramArguments.0 -string "$binary" "$plist"
  /usr/bin/plutil -insert ProgramArguments.1 -string service "$plist"
  /usr/bin/plutil -insert ProgramArguments.2 -string run "$plist"
  if [[ -n "$override" ]]; then
    /usr/bin/plutil -insert EnvironmentVariables -dictionary "$plist"
    /usr/bin/plutil -insert EnvironmentVariables.DRIVE_STATE_DIR -string "$override" "$plist"
  fi
}

prepare() { "$staged/$helper" prepare "$staged" "$appdir" "$bundle"; }
place() { mv "$staged/Drive.app" "$app"; }
postflight() { "$staged/$helper" finish "$staged"; }
remove_old() { "$previous/$helper" remove "$previous" "$appdir"; }
calls() { cat "$TEST_ROOT/calls"; }

scenario fresh
stale="$TEST_ROOT/old app/Contents/PlugIns/DriveFileProvider.appex"
printf '%s\n' "$stale" > "$TEST_ROOT/stale"
export DRIVE_STATE_DIR=/unused
export DRIVE_SERVICE_LABEL=unrelated
assert_eq "fresh: installer runs" 0 "$(prepare >/dev/null; echo $?)"
assert_eq "fresh: records present service intent before setup" present "$(sed -n '4p' "$state/.homebrew-handoff")"
assert_not_contains "fresh: placement handshake precedes provider registration" "$(calls)" "pluginkit"
place
assert_eq "fresh: setup succeeds" 0 "$(postflight >/dev/null; echo $?)"
unset DRIVE_STATE_DIR
unset DRIVE_SERVICE_LABEL
assert_contains "fresh: scans the staged bundle" "$(calls)" "gktool|scan|$staged/Drive.app"
assert_contains "fresh: registers the installed bundle" "$(calls)" "lsregister|-f|$app"
assert_contains "fresh: removes the stale provider registration" "$(calls)" "pluginkit|-r|$stale"
assert_contains "fresh: enables the expected provider" "$(calls)" "pluginkit|-e|use|-i|$provider"
assert_contains "fresh: installs the installed CLI" "$(calls)" "drive|service|install|--binary|$app/Contents/Helpers/drive"
assert_eq "fresh: inherited state override is excluded" "" "$(cat "$TEST_ROOT/override")"
assert_eq "fresh: job plist removed" "" "$(find "$agents" -name 'dev.drivesync.homebrew.*')"

scenario upgrade
fixture_bundle "$previous"
custom="$TEST_ROOT/state & mounts"
mkdir "$TEST_ROOT/bin"
ln -s "$app/Contents/Helpers/drive" "$TEST_ROOT/bin/drive"
fixture_plist "$TEST_ROOT/bin/drive" "$custom"
printf '%s\n' "$plist" > "$TEST_ROOT/loaded"
assert_eq "upgrade: old bundle can be missing" 0 "$(remove_old >/dev/null; echo $?)"
assert_contains "upgrade: unloads only the exact per-user service" "$(calls)" "launchctl|bootout|$domain/$service"
assert_eq "upgrade: service plist removed" no "$([[ -e "$plist" ]] && echo yes || echo no)"
mv "$previous" "$previous.upgrading"
prepare >/dev/null
assert_not_contains "upgrade: no override in staged marker" "$(cat "$staged/.drive-service-intent")" "$custom"
place
assert_eq "upgrade: setup succeeds" 0 "$(postflight >/dev/null; echo $?)"
assert_eq "upgrade: preserves the override verbatim" "$custom" "$(cat "$TEST_ROOT/override")"
assert_eq "upgrade: consumes the handoff" no "$([[ -e "$state/.homebrew-handoff" ]] && echo yes || echo no)"

scenario opt-out
fixture_bundle "$previous"
touch "$state/logs/service.log"
remove_old >/dev/null
mv "$previous" "$previous.upgrading"
prepare >/dev/null
place
assert_eq "opt-out: succeeds despite an old service log" 0 "$(postflight >/dev/null; echo $?)"
assert_not_contains "opt-out: skips pluginkit" "$(calls)" pluginkit
assert_not_contains "opt-out: skips all launchd bootstrap" "$(calls)" 'launchctl|bootstrap'

scenario legacy
mkdir "$previous.upgrading"
touch "$state/logs/service.log"
prepare >/dev/null
place
assert_eq "legacy: installer log restores a prior service" 0 "$(postflight >/dev/null; echo $?)"
assert_contains "legacy: uses the installed CLI" "$(calls)" "drive|service|install|--binary|$app/Contents/Helpers/drive"

scenario rollback
fixture_bundle "$previous"
fixture_plist "$app/Contents/Helpers/drive" "$TEST_ROOT/custom state"
remove_old >/dev/null
staged="$previous"
mkdir -m 700 "$staged/.drive-homebrew-attempt"
(umask 077; printf 'old result\n' > "$staged/.drive-homebrew-attempt/result")
prepare >/dev/null
place
assert_eq "rollback: reinstates from its own marker" 0 "$(postflight >/dev/null; echo $?)"
assert_eq "rollback: preserves the saved override" "$TEST_ROOT/custom state" "$(cat "$TEST_ROOT/override")"

scenario reinstall
fixture_bundle "$previous"
fixture_plist "$app/Contents/Helpers/drive" "$TEST_ROOT/custom state"
printf 'fresh process identity\n' > "$TEST_ROOT/brew-reinstall"
remove_old >/dev/null
rm -r "$previous"
prepare >/dev/null
place
assert_eq "reinstall: preserves the custom state override without a staged predecessor" 0 "$(postflight >/dev/null; echo $?)"
assert_eq "reinstall: passes the saved override to the service" "$TEST_ROOT/custom state" "$(cat "$TEST_ROOT/override")"

scenario reinstall-opt-out
fixture_bundle "$previous"
printf 'fresh process identity\n' > "$TEST_ROOT/brew-reinstall"
remove_old >/dev/null
rm -r "$previous"
prepare >/dev/null
place
assert_eq "reinstall opt-out: succeeds" 0 "$(postflight >/dev/null; echo $?)"
assert_not_contains "reinstall opt-out: does not install a service" "$(calls)" 'launchctl|bootstrap'

scenario reinstall-separate
fixture_bundle "$previous"
printf 'old process identity\n' > "$TEST_ROOT/brew-reinstall"
remove_old >/dev/null
rm -r "$previous"
printf 'different process identity\n' > "$TEST_ROOT/brew-reinstall"
prepare >/dev/null
place
assert_eq "separate install: ignores an orphaned opt-out" 0 "$(postflight >/dev/null; echo $?)"
assert_contains "separate install: installs the service afresh" "$(calls)" 'drive|service|install'

scenario corrupt
fixture_bundle "$previous"
fixture_plist "$app/Contents/Helpers/drive" "$TEST_ROOT/custom state"
remove_old >/dev/null
mv "$previous" "$previous.upgrading"
printf 'bad\n' > "$state/.homebrew-handoff"
prepare >/dev/null
place
assert_eq "corrupt: previous intent stays unknown" 1 "$(postflight 2>/dev/null; echo $?)"
assert_not_contains "corrupt: does not register or install" "$(calls)" pluginkit

scenario different-signature
prepare >/dev/null
place
printf '%040d\n' 2 > "$app/hash"
assert_eq "different signature: setup fails" 1 "$(postflight 2>/dev/null; echo $?)"
assert_not_contains "different signature: no registration attempted" "$(calls)" lsregister

scenario bad-scan
touch "$TEST_ROOT/fail-scan"
assert_eq "failed scan: fails the cask installer" 1 "$(prepare 2>/dev/null; echo $?)"
assert_not_contains "failed scan: no launchd job" "$(calls)" 'launchctl|bootstrap'

scenario timeout-scan
touch "$TEST_ROOT/timeout-scan"
assert_contains "scan timeout: distinct message asks for retry" "$(prepare 2>&1)" "did not finish scanning"
assert_not_contains "scan timeout: no launchd job" "$(calls)" 'launchctl|bootstrap'

scenario stale-removal
printf '%s\n' "$TEST_ROOT/deleted build/DriveFileProvider.appex" > "$TEST_ROOT/stale"
touch "$TEST_ROOT/fail-remove"
prepare >/dev/null
place
assert_eq "failed stale removal: setup still succeeds" 0 "$(postflight >/dev/null; echo $?)"
assert_contains "failed stale removal: installs the current extension" "$(calls)" "pluginkit|-a|$app/Contents/PlugIns/DriveFileProvider.appex"
assert_contains "failed stale removal: enables the current extension" "$(calls)" "pluginkit|-e|use|-i|$provider"

scenario disabled-provider
touch "$TEST_ROOT/provider-disabled"
stale="$TEST_ROOT/old app/Contents/PlugIns/DriveFileProvider.appex"
printf '%s\n' "$stale" > "$TEST_ROOT/stale"
prepare >/dev/null
place
assert_eq "disabled provider: presence alone does not pass verification" 1 "$(postflight 2>/dev/null; echo $?)"
assert_contains "disabled provider: service starts despite provider failure" "$(calls)" 'drive|service|install'
assert_eq "disabled provider: restores the removed registration" "$stale" "$(cat "$TEST_ROOT/stale")"

scenario active-elsewhere
printf '%s\n' "$TEST_ROOT/other build/DriveFileProvider.appex" > "$TEST_ROOT/active-elsewhere"
prepare >/dev/null
place
assert_eq "wrong active path: provider verification fails" 1 "$(postflight 2>/dev/null; echo $?)"
assert_contains "wrong active path: service still starts" "$(calls)" 'drive|service|install'

scenario revoked-during-registration
touch "$TEST_ROOT/revoke-handoff"
prepare >/dev/null
place
assert_contains "revoked handoff: service startup is cancelled" "$(postflight 2>&1)" "settings were removed or changed"
assert_not_contains "revoked handoff: no service install invoked" "$(calls)" 'drive|service|install'

scenario failed-setup
fixture_bundle "$previous"
fixture_plist "$app/Contents/Helpers/drive" "$TEST_ROOT/custom state"
remove_old >/dev/null
mv "$previous" "$previous.upgrading"
touch "$TEST_ROOT/fail-register"
printf '%s\n' "$TEST_ROOT/old build/DriveFileProvider.appex" > "$TEST_ROOT/stale"
prepare >/dev/null
place
assert_eq "failed registration: setup reports failure" 1 "$(postflight 2>/dev/null; echo $?)"
assert_contains "failed registration: still starts the service" "$(calls)" "drive|service|install"
assert_not_contains "failed registration: keeps the previous registration" "$(calls)" 'pluginkit|-r'
assert_eq "failed registration: restored service retains the override" "$TEST_ROOT/custom state" "$(cat "$TEST_ROOT/override")"
assert_eq "failed registration: clears the restored service handoff" no "$([[ -f "$staged/.drive-service-intent" ]] && echo yes || echo no)"

scenario failed-service
fixture_bundle "$previous"
fixture_plist "$app/Contents/Helpers/drive" "$TEST_ROOT/old state"
remove_old >/dev/null
mv "$previous" "$previous.upgrading"
touch "$TEST_ROOT/fail-service"
prepare >/dev/null
place
assert_eq "failed service start: setup reports failure" 1 "$(postflight 2>/dev/null; echo $?)"
assert_eq "failed service start: preserves the handoff for a future upgrade" yes "$([[ -f "$staged/.drive-service-intent" ]] && echo yes || echo no)"

# After manual recovery the on-disk service plist supersedes that handoff.
rm "$TEST_ROOT/fail-service"
rm -r "$previous.upgrading"
previous="$staged"
staged="$TEST_ROOT/Caskroom/1.2.5"
fixture_bundle "$staged"
fixture_plist "$app/Contents/Helpers/drive" "$TEST_ROOT/manual state"
remove_old >/dev/null
mv "$previous" "$previous.upgrading"
rm -r "$app"
prepare >/dev/null
place
assert_eq "manual service install: next upgrade succeeds" 0 "$(postflight >/dev/null; echo $?)"
assert_eq "manual service install: current override wins over the failed handoff" "$TEST_ROOT/manual state" "$(cat "$TEST_ROOT/override")"

scenario explicit-uninstall
fixture_bundle "$previous"
fixture_plist "$app/Contents/Helpers/drive" "$TEST_ROOT/custom state"
remove_old >/dev/null
# The CLI removes the private handoff after a successful explicit uninstall.
rm "$state/.homebrew-handoff"
remove_old >/dev/null
mv "$previous" "$previous.upgrading"
prepare >/dev/null
place
assert_eq "explicit uninstall: clears a saved present handoff" 0 "$(postflight >/dev/null; echo $?)"
assert_not_contains "explicit uninstall: no service is restored" "$(calls)" 'launchctl|bootstrap'

scenario timeout
prepare >/dev/null
for wait_step in 1 2 3 4 5 6; do
  if [[ -f "$staged/.drive-homebrew-attempt/result" ]]; then break; fi
  if (( wait_step < 6 )); then sleep 1; fi
done
assert_contains "timeout: a missing placement handshake aborts setup" "$(cat "$staged/.drive-homebrew-attempt/result")" "did not confirm"
assert_not_contains "timeout: no extension registration" "$(calls)" pluginkit
assert_contains "timeout: unloads the temporary job" "$(calls)" "launchctl|bootout|$domain/dev.drivesync.homebrew."

scenario unsafe
fixture_bundle "$previous"
printf 'private\n' > "$TEST_ROOT/other"
ln -s "$TEST_ROOT/other" "$plist"
assert_eq "unsafe plist: uninstall continues" 0 "$(remove_old 2>/dev/null; echo $?)"
assert_eq "unsafe plist: unrelated file remains" private "$(cat "$TEST_ROOT/other")"
assert_not_contains "unsafe plist: no service stopped" "$(calls)" "launchctl|bootout"
finish
