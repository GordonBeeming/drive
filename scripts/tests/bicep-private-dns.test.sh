#!/usr/bin/env bash
# shellcheck source=lib.sh
# shellcheck source-path=SCRIPTDIR
set -uo pipefail

# Compiles main.bicep and checks that every private endpoint receives the private DNS zone of its own
# service. A position-based output (the zones looped over an object come back sorted by key) once handed
# SQL the Blob zone, Blob the Key Vault zone and Key Vault the SQL zone, and nothing failed to compile.
# The caller holds the heavy-run lock; this runs one az bicep build.

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$here/lib.sh"

if ! command -v az > /dev/null || ! command -v jq > /dev/null; then
  echo "skip: az and jq are required to compile the template"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
template="${MAIN_TEMPLATE:-$here/../../infra/main.bicep}"
if ! az bicep build --file "$template" --outfile "$work/main.json" > "$work/build.log" 2>&1; then
  cat "$work/build.log" >&2
  fail "main.bicep compiles"
  finish
  exit
fi
pass "main.bicep compiles"

dns_outputs() { jq -r --arg o "$1" '.resources[] | select(.name == "private-dns") | .properties.template.outputs[$o].value' "$work/main.json"; }
zone_name() { jq -r --arg k "$1" '.resources[] | select(.name == "private-dns") | .properties.template.variables.zones[$k]' "$work/main.json"; }
consumer_param() { # module, parameter
  jq -r --arg m "$1" --arg p "$2" '.resources[] | select(.name == $m) | .properties.parameters[$p].value' "$work/main.json"
}

check() { # key, output, consumer module, consumer parameter, expected zone-name fragment
  local key="$1" output="$2" module="$3" param="$4" fragment="$5" expr name wired
  expr="$(dns_outputs "$output")"
  # The output must name its zone by key, never by position.
  if [[ "$expr" == *"variables('zones').${key}"* || "$expr" == *"variables('zones')['${key}']"* ]]; then
    pass "$output is the zone named '$key'"
  else
    fail "$output is not tied to the zone named '$key' ($expr)"
  fi
  name="$(zone_name "$key")"
  assert_contains "the '$key' zone is the $fragment zone" "$name" "$fragment"
  wired="$(consumer_param "$module" "$param")"
  assert_contains "$module gets $output" "$wired" "outputs.${output}.value"
}

check sql sqlZoneId sql sqlDnsZoneId "sqlServerHostname"
check blob blobZoneId storage-data blobDnsZoneId "privatelink.blob."
check keyVault keyVaultZoneId key-vault keyVaultDnsZoneId "privatelink.vaultcore.azure.net"

finish
