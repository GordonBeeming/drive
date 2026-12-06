#!/usr/bin/env bash
# Helpers for the user keychain search list, sourced by the macos-*.sh scripts.
#
# codesign and notarytool resolve a signing identity through the search list; `--keychain` only narrows
# it. The throwaway signing keychain therefore has to be on the list while it is used, and off it again
# afterwards, without disturbing the keychains already there or the default keychain.

# Prints the user search list, one path per line. `security list-keychains` quotes each path and indents
# it, and a path may contain spaces, so the quotes are stripped line by line rather than word split.
user_keychains() {
  local line
  security list-keychains -d user | while IFS= read -r line; do
    line="${line#"${line%%[![:space:]]*}"}"
    line="${line%"${line##*[![:space:]]}"}"
    line="${line#\"}"
    line="${line%\"}"
    [[ -z "$line" ]] || printf '%s\n' "$line"
  done
}

# usage: set_user_keychains <keychain>...   Replaces the user search list; with no arguments, empties it.
set_user_keychains() {
  security list-keychains -d user -s "$@"
}

# usage: keychain_list_add <keychain>   Appends to the search list, keeping every existing entry in order.
keychain_list_add() {
  local keychain="$1" entry
  local -a current=()
  while IFS= read -r entry; do
    [[ "$entry" == "$keychain" ]] && return 0
    current+=("$entry")
  done < <(user_keychains)
  set_user_keychains ${current[@]+"${current[@]}"} "$keychain"
}

# usage: keychain_list_remove <keychain>   Drops one entry, keeping the rest in order. No-op when absent.
keychain_list_remove() {
  local keychain="$1" entry found=0
  local -a keep=()
  while IFS= read -r entry; do
    if [[ "$entry" == "$keychain" ]]; then
      found=1
    else
      keep+=("$entry")
    fi
  done < <(user_keychains)
  [[ $found -eq 1 ]] || return 0
  set_user_keychains ${keep[@]+"${keep[@]}"}
}
