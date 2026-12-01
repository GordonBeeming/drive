#!/usr/bin/env bash
# Runs every *.test.sh in this directory.
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
status=0
for t in "$here"/*.test.sh; do
  echo "== $(basename "$t")"
  bash "$t" || status=1
done
exit $status
