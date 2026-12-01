#!/usr/bin/env bash
# Installs a pinned xcodegen release, checked against a pinned SHA-256, instead of whatever Homebrew
# resolves today. The release job holds the signing certificate, so tools it runs are pinned.
# On GitHub Actions the binary is added to PATH for later steps.
set -euo pipefail

XCODEGEN_VERSION="2.49.0"
# To bump: download the new xcodegen.zip, inspect it, and update both lines together.
XCODEGEN_SHA256="ae5598b33a19ad1e23e775d6648f97375c3529c970905f489358a21055b65e53"

dest="${RUNNER_TEMP:-${TMPDIR:-/tmp}}/xcodegen-${XCODEGEN_VERSION}"
mkdir -p "$dest"
zip="$dest/xcodegen.zip"

curl -fsSL -o "$zip" "https://github.com/yonaskolb/XcodeGen/releases/download/${XCODEGEN_VERSION}/xcodegen.zip"
echo "${XCODEGEN_SHA256}  ${zip}" | shasum -a 256 --check --status || {
  echo "install-xcodegen: checksum mismatch for xcodegen ${XCODEGEN_VERSION}" >&2
  exit 1
}
unzip -q -o "$zip" -d "$dest"

bin="$dest/xcodegen/bin"
"$bin/xcodegen" --version
if [[ -n "${GITHUB_PATH:-}" ]]; then
  echo "$bin" >> "$GITHUB_PATH"
fi
