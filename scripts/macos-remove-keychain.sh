#!/usr/bin/env bash
# Deletes the throwaway signing keychain. Safe to run when the import never happened.
set -euo pipefail

if [[ -n "${SIGNING_KEYCHAIN:-}" && -e "$SIGNING_KEYCHAIN" ]]; then
  security delete-keychain "$SIGNING_KEYCHAIN"
fi
