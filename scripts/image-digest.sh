#!/usr/bin/env bash
# Prints the sha256 digest a registry reference currently resolves to.
# Exit 0 with the digest, 3 when the reference does not exist, 1 for any other failure.
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <registry/name:tag>" >&2
  exit 64
fi

err="$(mktemp)"
trap 'rm -f -- "$err"' EXIT

if ! digest="$(docker buildx imagetools inspect "$1" --format '{{.Manifest.Digest}}' 2> "$err")"; then
  if grep -qiE 'not found|manifest unknown|name unknown' "$err"; then
    exit 3
  fi
  cat "$err" >&2
  exit 1
fi

if [[ ! "$digest" =~ ^sha256:[0-9a-f]{64}$ ]]; then
  echo "image-digest: unexpected digest '$digest' for $1" >&2
  exit 1
fi
printf '%s\n' "$digest"
