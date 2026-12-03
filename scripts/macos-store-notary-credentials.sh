#!/usr/bin/env bash
# Saves the notarization credentials into the throwaway signing keychain as a notarytool profile, so
# the Apple app password is never an argument of a later command.
#
# `notarytool store-credentials` takes the password from a secure prompt when --password is left out.
# That prompt reads the terminal, so expect runs it on a pseudo-terminal, waits for the prompt to
# appear and only then types the password. A password written before the prompt can be discarded by
# the terminal, which is why this does not pipe it in on a timer. The password reaches expect through
# the environment, never a command line, and is masked in anything this prints.
#
# Fails closed: no prompt within NOTARY_PROMPT_TIMEOUT seconds, an exit before the prompt, a non-zero
# exit from notarytool, or a profile that cannot be used afterwards all stop the job.
#
# Env: APPLE_ID, APPLE_TEAM_ID, APPLE_APP_PASSWORD, SIGNING_KEYCHAIN, NOTARY_PROFILE (default drive-notary),
#      NOTARY_PROMPT_TIMEOUT (default 60), NOTARY_STORE_TIMEOUT (default 300)
set -euo pipefail

: "${APPLE_ID:?APPLE_ID is not set for this environment}"
: "${APPLE_TEAM_ID:?APPLE_TEAM_ID is not set for this environment}"
: "${APPLE_APP_PASSWORD:?APPLE_APP_PASSWORD is not set for this environment}"
: "${SIGNING_KEYCHAIN:?SIGNING_KEYCHAIN is required (run macos-import-certificate.sh first)}"
export NOTARY_PROFILE="${NOTARY_PROFILE:-drive-notary}"
export NOTARY_PROMPT_TIMEOUT="${NOTARY_PROMPT_TIMEOUT:-60}"
export NOTARY_STORE_TIMEOUT="${NOTARY_STORE_TIMEOUT:-300}"

expect -f - << 'EXPECT'
log_user 0
set profile $env(NOTARY_PROFILE)
set password $env(APPLE_APP_PASSWORD)

# What expect has read so far, with the password masked. The variable does not exist before the first byte.
proc seen {} {
  global password expect_out
  if {![info exists expect_out(buffer)]} {
    return ""
  }
  return [string map [list $password "***"] $expect_out(buffer)]
}

set timeout $env(NOTARY_PROMPT_TIMEOUT)
spawn xcrun notarytool store-credentials $profile \
  --apple-id $env(APPLE_ID) --team-id $env(APPLE_TEAM_ID) --keychain $env(SIGNING_KEYCHAIN)

expect {
  -nocase -re {password[^\r\n]*:[ ]*$} {
    send -- "$password\r"
  }
  timeout {
    puts stderr "notary: no password prompt within $env(NOTARY_PROMPT_TIMEOUT)s. Output so far:\n[seen]"
    exit 3
  }
  eof {
    puts stderr "notary: notarytool ended before asking for a password. Output:\n[seen]"
    catch {wait}
    exit 4
  }
}

set timeout $env(NOTARY_STORE_TIMEOUT)
expect {
  timeout {
    puts stderr "notary: notarytool did not finish within $env(NOTARY_STORE_TIMEOUT)s. Output:\n[seen]"
    exit 5
  }
  eof
}
set output [seen]
lassign [wait] pid spawn_id os_error status
if {$os_error != 0 || $status != 0} {
  puts stderr "notary: notarytool store-credentials failed (status $status). Output:\n$output"
  exit 6
}
EXPECT

# Confirm the profile can be used, whatever the prompt run reported.
xcrun notarytool history --keychain-profile "$NOTARY_PROFILE" --keychain "$SIGNING_KEYCHAIN" --output-format json > /dev/null
echo "notary credentials stored as profile ${NOTARY_PROFILE}"
