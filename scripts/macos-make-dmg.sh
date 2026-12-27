#!/usr/bin/env bash
# usage: macos-make-dmg.sh <Drive.app> <output.dmg>
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "usage: $0 <Drive.app> <output.dmg>" >&2
  exit 64
fi
app="$1"
out="$2"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

stage="$(mktemp -d)"
trap 'rm -rf -- "$stage"' EXIT

# ditto keeps the extended attributes and the stapled ticket that a plain cp can drop.
ditto "$app" "$stage/Drive.app"
/usr/bin/install -m 755 "$here/drive-homebrew-setup.sh" "$stage/drive-homebrew-setup.sh"
ln -s /Applications "$stage/Applications"

mkdir -p "$(dirname "$out")"
hdiutil create -volname "Drive" -srcfolder "$stage" -ov -format UDZO "$out"
