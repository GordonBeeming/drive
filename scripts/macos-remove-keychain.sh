#!/usr/bin/env bash
# Takes the throwaway signing keychain off the user search list and deletes it. Safe to run when the
# import never happened or only got part way.
set -euo pipefail

# shellcheck source=macos-keychain-lib.sh
# shellcheck source-path=SCRIPTDIR
source "$(dirname "${BASH_SOURCE[0]}")/macos-keychain-lib.sh"

if [[ -n "${SIGNING_KEYCHAIN:-}" ]]; then
  # Off the list first and explicitly: deleting the file is not relied on to edit the list, and the
  # entry has to go even when the file is already gone.
  keychain_list_remove "$SIGNING_KEYCHAIN"
  if [[ -e "$SIGNING_KEYCHAIN" ]]; then
    security delete-keychain "$SIGNING_KEYCHAIN"
  fi
fi
