#!/bin/bash
# The vendor installer and launchd job can reach the user's macOS services.
# The sandboxed Homebrew postflight can only signal successful artifact placement.
set -uo pipefail
export PATH=/usr/bin:/bin:/usr/sbin:/sbin LC_ALL=C
umask 077
exec </dev/null

service_label=dev.drivesync.service
provider_id=dev.drivesync.Drive.FileProvider
lsregister=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister
helper=drive-homebrew-setup.sh
marker_name=.drive-service-intent
attempt_name=.drive-homebrew-attempt
version_pattern='^[0-9]+\.[0-9]+\.[0-9]+$'
uuid_pattern='^[A-F0-9]{8}-[A-F0-9]{4}-[A-F0-9]{4}-[A-F0-9]{4}-[A-F0-9]{12}$'
uid=$(/usr/bin/id -u)
domain="gui/$uid"

exists() { [[ -e "$1" || -L "$1" ]]; }
absolute_path() { [[ "$1" == /* && "$1" != *[[:cntrl:]]* ]]; }
owned() { [[ ! -L "$1" && "$(/usr/bin/stat -f %u "$1" 2>/dev/null)" == "$uid" ]]; }
safe_dir() {
  local mode
  [[ -d "$1" ]] && owned "$1" && mode=$(/usr/bin/stat -f %Lp "$1") &&
    [[ "$mode" =~ ^[0-7]{3,4}$ ]] && (( (8#$mode & 0022) == 0 ))
}
private_file() {
  [[ -f "$1" ]] && owned "$1" && [[ "$(/usr/bin/stat -f '%Lp:%l' "$1")" == 600:1 ]]
}
private_dir() {
  safe_dir "$1" && [[ "$(/usr/bin/stat -f %Lp "$1")" == 700 ]]
}
public_file() {
  local mode
  [[ -f "$1" ]] && owned "$1" && mode=$(/usr/bin/stat -f %Lp "$1") &&
    [[ "$mode" =~ ^[0-7]{3,4}$ ]] && (( (8#$mode & 0022) == 0 ))
}

repair() {
  printf 'Drive automatic setup: %s. To retry service setup, run drive service install with your existing DRIVE_STATE_DIR override if you use one. Check File Providers in System Settings if Drive is unavailable in Finder.\n' "$1" >&2
}

# A stalled external tool must not keep a RunAtLoad job alive indefinitely.
bounded() {
  local seconds="$1" remaining
  shift
  if [[ -n "${setup_deadline:-}" ]]; then
    remaining=$((setup_deadline - SECONDS))
    if (( remaining <= 0 )); then return 1; fi
    if (( remaining < seconds )); then seconds=$remaining; fi
  fi
  /usr/bin/perl -e 'alarm shift; exec @ARGV or die "exec: $!\n";' "$seconds" "$@"
}
plist_string() { /usr/bin/plutil -extract "$1" raw -expect string -n -- "$2" 2>/dev/null; }

user_paths() {
  absolute_path "$HOME" && safe_dir "$HOME" || return 1
  agents="$HOME/Library/LaunchAgents"
  state="$HOME/Library/Application Support/drive"
  record="$state/.homebrew-handoff"
  service_plist="$agents/$service_label.plist"
  service_target="$domain/$service_label"
  local directory
  for directory in "$HOME/Library" "$HOME/Library/Application Support" "$state" "$agents"; do
    if exists "$directory"; then safe_dir "$directory" || return 1; fi
  done
}

names_installed_cli() {
  local binary="$1" expected="$app/Contents/Helpers/drive"
  absolute_path "$binary" || return 1
  if [[ "$binary" == "$expected" ]]; then return 0; fi
  [[ -L "$binary" ]] &&
    { [[ "$(/usr/bin/readlink "$binary")" == "$expected" ]] ||
      [[ "$(/usr/bin/readlink -f "$binary" 2>/dev/null)" == "$expected" ]]; }
}

# Read only the known Drive launch agent. Ignore unrelated environment values.
service_intent() {
  intent=absent
  override=
  if ! exists "$service_plist"; then return 0; fi
  local binary
  public_file "$service_plist" &&
    [[ "$(plist_string Label "$service_plist")" == "$service_label" ]] &&
    binary=$(plist_string ProgramArguments.0 "$service_plist") && names_installed_cli "$binary" &&
    [[ "$(plist_string ProgramArguments.1 "$service_plist")" == service ]] &&
    [[ "$(plist_string ProgramArguments.2 "$service_plist")" == run ]] &&
    [[ "$(/usr/bin/plutil -extract ProgramArguments raw -expect array -- "$service_plist" 2>/dev/null)" == 3 ]] ||
    return 1
  local type
  if type=$(/usr/bin/plutil -type EnvironmentVariables.DRIVE_STATE_DIR -- "$service_plist" 2>/dev/null); then
    [[ "$type" == string ]] && override=$(plist_string EnvironmentVariables.DRIVE_STATE_DIR "$service_plist") &&
      absolute_path "$override" || return 1
  fi
  intent=present
}

# Pair an opaque staged marker with a private record. A reinstall may
# recreate the staged marker only while the original brew process is alive.
read_marker() {
  local from="$1" marker_uid marker_version staged_version trailing=
  marker_version=${from##*/}
  marker_version=${marker_version%.upgrading}
  private_file "$from/$marker_name" || return 1
  {
    IFS= read -r marker_uid && IFS= read -r staged_version &&
      IFS= read -r record_version && IFS= read -r token &&
      ! IFS= read -r trailing && [[ -z "$trailing" ]]
  } < "$from/$marker_name" &&
    [[ "$marker_uid" == "$uid" && "$staged_version" == "$marker_version" &&
       "$record_version" =~ $version_pattern && "$token" =~ $uuid_pattern ]]
}

load_record() {
  local record_uid trailing=
  private_file "$record" || return 1
  {
    IFS= read -r record_uid && IFS= read -r saved_version &&
      IFS= read -r saved_token && IFS= read -r intent && IFS= read -r override &&
      IFS= read -r saved_receipt &&
      ! IFS= read -r trailing && [[ -z "$trailing" ]]
  } < "$record" &&
    [[ "$record_uid" == "$uid" && "$saved_version" =~ $version_pattern && "$saved_token" =~ $uuid_pattern ]] &&
    { [[ -z "$saved_receipt" ]] || [[ "$saved_receipt" =~ ^[a-f0-9]{64}$ ]]; } ||
    return 1
  case "$intent" in
    present) [[ -z "$override" ]] || absolute_path "$override" ;;
    absent) [[ -z "$override" ]] ;;
    *) return 1 ;;
  esac
}

read_record() {
  load_record && [[ "$saved_version" == "$record_version" && "$saved_token" == "$token" ]]
}

reinstall_receipt() {
  # Homebrew's installer and uninstall script are direct children of the
  # same Ruby process during reinstall. A later brew invocation has a
  # different PID or start time, even when run from the same terminal.
  local command started parent_uid
  [[ -n "${HOMEBREW_LIBRARY:-}" ]] && absolute_path "$HOMEBREW_LIBRARY" || return 1
  command=$(/bin/ps -ww -p "$PPID" -o command=) || return 1
  [[ "$command " == *" $HOMEBREW_LIBRARY/Homebrew/brew.rb reinstall "* ]] || return 1
  parent_uid=$(/bin/ps -p "$PPID" -o uid= | /usr/bin/tr -d ' ') || return 1
  [[ "$parent_uid" == "$uid" ]] || return 1
  started=$(/bin/ps -p "$PPID" -o lstart=) && [[ -n "$started" ]] || return 1
  printf '%s\n' "$PPID" "$started" "$app" "${stage%/*}" |
    /usr/bin/shasum -a 256 | /usr/bin/awk '{print $1}'
}

write_marker() {
  local temp
  temp=$(/usr/bin/mktemp "$stage/.drive-intent.XXXXXXXX") || return 1
  if ! printf '%s\n' "$uid" "$version" "$record_version" "$token" > "$temp" ||
     ! /bin/mv -f "$temp" "$stage/$marker_name"; then
    /bin/rm -f "$temp"
    return 1
  fi
}

capture_intent() {
  local existing_intent="$intent" existing_override="$override" temp receipt=
  if receipt=$(reinstall_receipt); then :; fi
  if exists "$stage/$marker_name"; then
    read_marker "$stage" || return 1
    # Explicit service uninstall clears the private record. A remaining
    # marker then carries no service intent and the plist is authoritative.
    if exists "$record"; then
      private_file "$record" || return 1
      if [[ "$existing_intent" == absent ]]; then
        read_record || return 1
        existing_intent=$intent
        existing_override=$override
      fi
    fi
  fi
  if exists "$record"; then private_file "$record" || return 1; fi
  /bin/mkdir -p "$state" && safe_dir "$state" || return 1
  token=$(/usr/bin/uuidgen) && [[ "$token" =~ $uuid_pattern ]] || return 1
  temp=$(/usr/bin/mktemp "$state/.homebrew-handoff.XXXXXXXX") || return 1
  if ! printf '%s\n' "$uid" "$version" "$token" "$existing_intent" "$existing_override" "$receipt" > "$temp" ||
     ! /bin/mv -f "$temp" "$record"; then
    /bin/rm -f "$temp"
    return 1
  fi
  record_version=$version
  write_marker
}

remove_service() {
  local status loaded=0
  if exists "$attempt" && ! retire_attempt; then
    repair "could not retire the previous background setup attempt"
  fi
  if ! user_paths || ! service_intent; then
    repair "the per-user service plist is unsafe or unreadable"
    return 0
  fi
  status=$(bounded 5 /bin/launchctl print "$service_target" 2>/dev/null)
  case "$?" in
    0)
      if ! /usr/bin/grep -Fxq $'\tpath = '"$service_plist" <<< "$status"; then
        repair "the loaded job does not use Drive's per-user service plist"
        return 0
      fi
      loaded=1
      ;;
    113) ;;
    *)
      repair "could not determine whether the per-user service was running"
      return 0
      ;;
  esac
  # If handoff fails, still remove a verified service. A new predecessor
  # without its marker will then skip automatic setup instead of guessing.
  if [[ "$loaded" == 1 && "$intent" == absent ]] || ! capture_intent; then
    repair "could not save the service settings for an upgrade"
  fi
  if [[ "$loaded" == 1 ]]; then
    if ! bounded 5 /bin/launchctl bootout "$service_target"; then
      repair "could not stop the per-user service"
      return 0
    fi
  fi
  if exists "$service_plist" && { ! service_intent || ! /bin/rm -f "$service_plist"; }; then
    repair "could not remove the per-user service plist"
  fi
}

choose_intent() {
  local predecessor candidate receipt
  handoff_stage=
  if exists "$stage/$marker_name"; then
    handoff_stage=$stage
  else
    for candidate in "${stage%/*}"/*.upgrading; do
      exists "$candidate" || continue
      [[ -z "${predecessor:-}" ]] && safe_dir "$candidate" || return 1
      predecessor=$candidate
    done
    if [[ -n "${predecessor:-}" ]]; then
      if exists "$predecessor/$marker_name"; then
        handoff_stage=$predecessor
      elif exists "$predecessor/$helper"; then
        return 1
      else
        service_intent || return 1
        if [[ "$intent" == absent ]] && safe_dir "$state/logs" && public_file "$state/logs/service.log"; then
          intent=present
        fi
        return 0
      fi
    fi
  fi
  if [[ -n "$handoff_stage" ]]; then
    read_marker "$handoff_stage" && read_record
    return
  fi
  if receipt=$(reinstall_receipt) && exists "$record"; then
    load_record || return 1
    if [[ "$saved_receipt" == "$receipt" ]]; then
      record_version=$saved_version
      token=$saved_token
      write_marker || return 1
      handoff_stage=$stage
      return 0
    fi
  fi
  service_intent && intent=present
}

app_hash() {
  local bundle="$1" hash
  [[ -d "$bundle" && ! -L "$bundle" ]] &&
    [[ "$(plist_string CFBundleIdentifier "$bundle/Contents/Info.plist")" == "$bundle_id" ]] &&
    bounded 12 /usr/bin/codesign --verify --deep --strict "$bundle" || return 1
  hash=$(bounded 8 /usr/bin/codesign -d --verbose=4 "$bundle" 2>&1 |
    /usr/bin/awk -F= '$1 == "CDHash" {print $2}') || return 1
  [[ "$hash" =~ ^[a-fA-F0-9]{40}$ ]] && printf '%s\n' "$hash"
}

xml_string() {
  printf '%s' "$1" | /usr/bin/sed -e 's/\&/\&amp;/g' -e 's/</\&lt;/g' -e 's/>/\&gt;/g'
}

render_job() {
  local argument
  printf '%s\n' '<?xml version="1.0" encoding="UTF-8"?>' \
    '<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">' \
    '<plist version="1.0"><dict>'
  printf '<key>Label</key><string>%s</string><key>RunAtLoad</key><true/>\n' "$job_label"
  printf '<key>ProgramArguments</key><array>\n'
  for argument in "$@"; do
    printf '<string>%s</string>\n' "$(xml_string "$argument")"
  done
  printf '</array>\n</dict></plist>\n'
}

current_attempt() {
  private_dir "$attempt" && private_file "$attempt/identity" &&
    [[ "$(< "$attempt/identity")" == "$job_uuid" ]]
}

retire_attempt() {
  private_dir "$attempt" || return 1
  # Removing the identity first prevents any old worker from accepting a
  # signal or publishing its result into the replacement attempt.
  if exists "$attempt/identity"; then
    private_file "$attempt/identity" && /bin/rm -f "$attempt/identity" || return 1
  fi
  local name path
  for name in handoff placed result result.tmp; do
    path="$attempt/$name"
    if exists "$path"; then
      private_file "$path" && /bin/rm -f "$path" || return 1
    fi
  done
  /bin/rmdir "$attempt"
}

write_result() {
  current_attempt || return 1
  (set -C; printf '%s\n' "$1" > "$attempt/result.tmp") &&
    current_attempt &&
    /bin/mv -f "$attempt/result.tmp" "$attempt/result"
}

prepare() {
  local hash job_uuid job_label job_plist scan_status
  public_file "$stage/$helper" || return 1
  hash=$(app_hash "$stage/Drive.app") || return 1
  bounded 120 /usr/bin/gktool scan "$stage/Drive.app"
  scan_status=$?
  if [[ "$scan_status" != 0 ]]; then
    if [[ "$scan_status" == 142 ]]; then
      printf 'Drive: Gatekeeper did not finish scanning the staged app within two minutes. Retry Homebrew when the Mac is ready.\n' >&2
    fi
    return 1
  fi
  job_uuid=$(/usr/bin/uuidgen)
  if [[ ! "$job_uuid" =~ $uuid_pattern ]] ||
     { exists "$attempt" && ! retire_attempt; } ||
     ! /bin/mkdir "$attempt" ||
     ! (set -C; printf '%s\n' "$job_uuid" > "$attempt/identity"); then
    repair "could not start a new background setup attempt"
    return 0
  fi
  if ! user_paths || ! choose_intent; then
    write_result "could not determine the previous service settings"
    return 0
  fi
  if [[ "$intent" == absent ]]; then
    # Keep the predecessor's marker available if moving the app fails
    # and Homebrew has to replay the outgoing cask.
    write_result ok
    return 0
  fi
  # A nonfatal setup failure still lets Homebrew discard the backup. Carry
  # its marker forward so the next upgrade can retry with the same override.
  if [[ -n "$handoff_stage" && "$handoff_stage" != "$stage" ]]; then
    if ! write_marker; then
      write_result "could not preserve the previous service settings"
      return 0
    fi
  elif [[ -z "$handoff_stage" ]] && ! capture_intent; then
    write_result "could not save the service settings"
    return 0
  fi
  if ! (set -C; printf '%s\n' "$token" > "$attempt/handoff"); then
    write_result "could not bind background setup to the saved service settings"
    return 0
  fi
  if ! /bin/mkdir -p "$agents" || ! safe_dir "$agents"; then
    write_result "could not access the user's LaunchAgents folder"
    return 0
  fi
  job_label="dev.drivesync.homebrew.$job_uuid"
  job_plist="$agents/$job_label.plist"
  if ! (set -C; render_job /bin/bash "$stage/$helper" run "$stage" "$appdir" "$bundle_id" "$hash" "$job_uuid" > "$job_plist"); then
    write_result "could not create the setup launch agent"
    return 0
  fi
  if ! (
    trap '/bin/rm -f "$job_plist"' EXIT
    trap 'exit 1' HUP INT TERM
    /usr/bin/plutil -lint "$job_plist" >/dev/null &&
      bounded 8 /bin/launchctl bootstrap "$domain" "$job_plist"
  ); then
    write_result "could not start setup in the user's macOS session"
  fi
  # Once loaded, launchd keeps the job in memory. A subsequent login must not reload it.
  if exists "$job_plist"; then repair "could not remove the temporary launch agent"; fi
  return 0
}

matches_handoff() {
  read_marker "$stage" && [[ "$token" == "$1" ]] && read_record && [[ "$intent" == present ]]
}

register_provider() {
  local extension="$app/Contents/PlugIns/DriveFileProvider.appex" paths path
  local removed=()
  local cleanup_deadline
  [[ -d "$extension" && ! -L "$extension" ]] &&
    [[ "$(plist_string CFBundleIdentifier "$extension/Contents/Info.plist")" == "$provider_id" ]] || return 1
  bounded 5 "$lsregister" -f "$app" || printf 'Drive automatic setup: could not refresh Launch Services.\n' >&2
  # Keep the existing registrations until PlugInKit has accepted the replacement.
  bounded 5 /usr/bin/pluginkit -a "$extension" &&
    bounded 5 /usr/bin/pluginkit -e use -i "$provider_id" || return 1
  cleanup_deadline=$((SECONDS + 5))
  paths=$(setup_deadline="$cleanup_deadline" provider_paths) || paths=
  while IFS= read -r path; do
    [[ -n "$path" && "$path" != "$extension" ]] || continue
    absolute_path "$path" && [[ "$path" == */DriveFileProvider.appex ]] || continue
    if (( SECONDS >= cleanup_deadline )); then break; fi
    if setup_deadline="$cleanup_deadline" bounded 3 /usr/bin/pluginkit -r "$path"; then
      removed+=("$path")
    else
      printf 'Drive automatic setup: could not remove a stale File Provider registration.\n' >&2
    fi
  done <<< "$paths"
  local retry
  for retry in 1 2 3; do
    if active_provider "$extension"; then return 0; fi
    if (( retry < 3 )); then /bin/sleep 1; fi
  done
  # Verification can fail after stale paths were removed. Restore whatever
  # we removed, using a separate bounded window even if verification timed out.
  local rollback_deadline=$((SECONDS + 8))
  for path in ${removed[@]+"${removed[@]}"}; do
    if ! setup_deadline="$rollback_deadline" bounded 3 /usr/bin/pluginkit -a "$path"; then
      printf 'Drive automatic setup: could not restore a previous File Provider registration.\n' >&2
    fi
  done
  return 1
}

provider_paths() {
  bounded 5 /usr/bin/pluginkit -m -A -D -vv -i "$provider_id" |
    /usr/bin/sed -n 's/^[[:space:]]*Path = //p'
}

active_provider() {
  # Without -A or -D, PlugInKit returns its selected match. Pair the
  # enabled election on the summary line with that same entry's path.
  local extension="$1" paths
  paths=$(bounded 5 /usr/bin/pluginkit -m -vv -i "$provider_id" |
    /usr/bin/awk -v id="$provider_id" '
      $1 ~ /^[+=?!-]$/ { enabled = ($1 == "+" && index($2, id "(") == 1) }
      /^[[:space:]]*Path = / {
        sub(/^[[:space:]]*Path = /, "")
        if (enabled) print
        enabled = 0
      }') || return 1
  [[ "$paths" == "$extension" ]]
}

job_cleanup() {
  if private_file "$1"; then /bin/rm -f "$1"; fi
  setup_deadline='' bounded 5 /bin/launchctl bootout "$domain/$2" >/dev/null 2>&1 ||
    printf 'Drive automatic setup: could not unload the completed temporary job.\n' >&2
}

service_running() {
  local retry status
  for retry in 1 2 3 4; do
    if status=$(bounded 5 /bin/launchctl print "$service_target" 2>/dev/null) &&
       /usr/bin/grep -Fxq $'\tpath = '"$service_plist" <<< "$status" &&
       /usr/bin/grep -Fxq $'\tstate = running' <<< "$status"; then
      return 0
    fi
    if (( retry < 4 )); then /bin/sleep 1; fi
  done
  return 1
}

run_job() (
  local expected_hash="$1" job_uuid="$2" expected_token job_label job_plist existing_override binary setup_deadline
  local registration_failed=0
  [[ "$job_uuid" =~ $uuid_pattern && "$expected_hash" =~ ^[a-fA-F0-9]{40}$ ]] || return 1
  job_label="dev.drivesync.homebrew.$job_uuid"
  job_plist="$HOME/Library/LaunchAgents/$job_label.plist"
  trap 'job_cleanup "$job_plist" "$job_label"' EXIT
  trap 'exit 1' HUP INT TERM
  if ! current_attempt || ! private_file "$attempt/handoff" ||
     ! IFS= read -r expected_token < "$attempt/handoff" || [[ ! "$expected_token" =~ $uuid_pattern ]] ||
     ! user_paths || ! matches_handoff "$expected_token"; then
    write_result service-cancelled
    return 1
  fi
  existing_override=$override
  local wait_until=$((SECONDS + 30))
  until private_file "$attempt/placed" && [[ "$(< "$attempt/placed")" == "$job_uuid" ]]; do
    current_attempt || return 1
    if (( SECONDS >= wait_until )); then
      write_result "Homebrew did not confirm app and CLI placement"
      return 1
    fi
    /bin/sleep 1
  done
  setup_deadline=$((SECONDS + 20))
  if [[ "$(app_hash "$app")" != "$expected_hash" ]]; then
    write_result "the installed app did not match the scanned package"
    return 1
  fi
  if ! service_intent || [[ "$intent" == present && "$override" != "$existing_override" ]]; then
    write_result "the service settings changed while Homebrew was installing"
    return 1
  fi
  current_attempt || return 1
  setup_deadline=$((SECONDS + 25))
  register_provider || registration_failed=1
  current_attempt || return 1
  # A failure registering the extension must not leave a prior service
  # uninstalled. Give the CLI its own budget after extension work.
  setup_deadline=$((SECONDS + 25))
  binary="$app/Contents/Helpers/drive"
  if [[ ! -x "$binary" || -L "$binary" ]]; then
    write_result "the installed CLI is missing or unsafe"
    return 1
  fi
  if ! service_intent || [[ "$intent" == present && "$override" != "$existing_override" ]] ||
     ! matches_handoff "$expected_token" || [[ "$override" != "$existing_override" ]]; then
    write_result service-cancelled
    return 1
  fi
  unset DRIVE_STATE_DIR DRIVE_HOST_APP DRIVE_SERVICE_LABEL DRIVE_HOMEBREW_HANDOFF
  if [[ -n "$existing_override" ]]; then export DRIVE_STATE_DIR="$existing_override"; fi
  if ! DRIVE_HOMEBREW_HANDOFF="$expected_token" bounded 15 "$binary" service install --binary "$binary"; then
    if ! matches_handoff "$expected_token"; then
      write_result service-cancelled
    elif [[ "$registration_failed" == 1 ]]; then
      write_result provider-and-service-failed
    else
      write_result "could not start the per-user service"
    fi
    return 1
  fi
  if ! service_running; then
    if [[ "$registration_failed" == 1 ]]; then
      write_result provider-and-service-failed
    else
      write_result "could not start the per-user service"
    fi
    return 1
  fi
  current_attempt || return 1
  # The CLI consumes the private record under the service lifecycle lock.
  if read_marker "$stage" && [[ "$token" == "$expected_token" ]]; then
    if ! /bin/rm -f "$stage/$marker_name"; then
      repair "the service started but the staged marker could not be cleared"
    fi
  fi
  if [[ "$registration_failed" == 1 ]]; then
    write_result provider-failed
    return 1
  fi
  write_result ok
)

finish_setup() {
  local result job_uuid wait_until=$((SECONDS + 85))
  if ! private_dir "$attempt" || ! private_file "$attempt/identity" ||
     ! IFS= read -r job_uuid < "$attempt/identity" || [[ ! "$job_uuid" =~ $uuid_pattern ]] ||
     ! (set -C; printf '%s\n' "$job_uuid" > "$attempt/placed"); then
    repair "could not confirm app and CLI placement"
    return 1
  fi
  until private_file "$attempt/result"; do
    if (( SECONDS >= wait_until )); then
      repair "background setup did not finish in time"
      return 1
    fi
    /bin/sleep 1
  done
  IFS= read -r result < "$attempt/result" || return 1
  if ! retire_attempt; then
    repair "could not clear the completed setup attempt"
  fi
  case "$result" in
    ok) return 0 ;;
    service-cancelled)
      printf 'Drive did not start the service because the saved service settings were removed or changed.\n' >&2
      ;;
    provider-failed)
      printf 'Drive started the service but could not activate the installed File Provider. Enable Drive under File Providers in System Settings. If Finder still cannot see Drive, run brew reinstall --cask gordonbeeming/tap/drive to retry registration.\n' >&2
      ;;
    provider-and-service-failed)
      repair "could not activate the installed File Provider or start the per-user service"
      printf 'Run brew reinstall --cask gordonbeeming/tap/drive to retry File Provider registration.\n' >&2
      ;;
    *) repair "$result" ;;
  esac
  return 1
}

main() {
  [[ $# -ge 2 && "$uid" != 0 ]] || return 64
  local action="$1" stage="$2" version appdir app bundle_id attempt
  shift 2
  absolute_path "$stage" || return 64
  version=${stage##*/}
  [[ "$version" =~ $version_pattern ]] && safe_dir "$stage" || return 64
  attempt="$stage/$attempt_name"
  if [[ "$action" == finish && $# -eq 0 ]]; then finish_setup; return; fi
  [[ $# -ge 1 ]] && absolute_path "$1" || return 64
  appdir="$1"
  shift
  app="$appdir/Drive.app"
  if [[ "$action" == remove && $# -eq 0 ]]; then remove_service; return; fi
  [[ $# -ge 1 && "$1" =~ ^[A-Za-z0-9.-]+$ ]] || return 64
  bundle_id="$1"
  shift
  case "$action:$#" in
    prepare:0) prepare ;;
    run:2) run_job "$@" ;;
    *) return 64 ;;
  esac
}

main "$@"
