#!/usr/bin/env bash
# Helpers for the user keychain search list, sourced by the macos-*.sh scripts.
#
# codesign and notarytool resolve a signing identity through the search list; `--keychain` only narrows
# it. The throwaway signing keychain therefore has to be on the list while it is used, and off it again
# afterwards, without disturbing the keychains already there or the default keychain.
#
# The list is only ever written back from a snapshot that was read completely: if the read fails, the
# functions stop before touching anything, because writing a partial list would drop the user's own
# keychains from it.

# Prints the user search list, one path per line, and fails (printing nothing) when it cannot be read.
# `security list-keychains` quotes each path and indents it, and a path may contain spaces, so the quotes
# are stripped line by line rather than word split. An empty list is valid.
user_keychains() {
  local raw line
  if ! raw="$(security list-keychains -d user)"; then
    echo "keychain: could not read the user keychain search list; leaving it unchanged" >&2
    return 1
  fi
  while IFS= read -r line; do
    line="${line#"${line%%[![:space:]]*}"}"
    line="${line%"${line##*[![:space:]]}"}"
    line="${line#\"}"
    line="${line%\"}"
    [[ -z "$line" ]] || printf '%s\n' "$line"
  done <<< "$raw"
}

# usage: set_user_keychains <keychain>...   Replaces the user search list; with no arguments, empties it.
set_user_keychains() {
  security list-keychains -d user -s "$@"
}

# usage: keychain_list_add <keychain>   Appends to the search list, keeping every existing entry in order.
keychain_list_add() {
  local keychain="$1" snapshot entry
  local -a current=()
  snapshot="$(user_keychains)" || return 1
  while IFS= read -r entry; do
    [[ -n "$entry" ]] || continue
    [[ "$entry" == "$keychain" ]] && return 0
    current+=("$entry")
  done <<< "$snapshot"
  set_user_keychains ${current[@]+"${current[@]}"} "$keychain"
}

# usage: keychain_list_remove <keychain>   Drops one entry, keeping the rest in order. No-op when absent.
keychain_list_remove() {
  local keychain="$1" snapshot entry found=0
  local -a keep=()
  snapshot="$(user_keychains)" || return 1
  while IFS= read -r entry; do
    [[ -n "$entry" ]] || continue
    if [[ "$entry" == "$keychain" ]]; then
      found=1
    else
      keep+=("$entry")
    fi
  done <<< "$snapshot"
  [[ $found -eq 1 ]] || return 0
  set_user_keychains ${keep[@]+"${keep[@]}"}
}
